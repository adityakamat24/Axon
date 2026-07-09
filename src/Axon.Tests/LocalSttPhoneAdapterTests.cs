using Axon;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Tests <see cref="LocalSttPhoneAdapter"/> — the bridge that lets a phone voice turn be decoded by the FREE,
/// offline Parakeet recognizer (no AssemblyAI key). The buffering + event flow runs WITHOUT a model by keeping
/// the audio under the 200ms decode floor (so DecodeAsync short-circuits to empty before loading the recognizer).
/// </summary>
[Collection(LocalSttSerialCollection.Name)] // shared static LocalSttService.ModelRootOverride — serialize
public sealed class LocalSttPhoneAdapterTests
{
    private static string UseEmptyModelRoot()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-stt-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        LocalSttService.ModelRootOverride = dir;
        return dir;
    }

    [Fact]
    public void Adapter_IsAnISttProvider()
        => Assert.IsAssignableFrom<ISttProvider>(new LocalSttPhoneAdapter(new LocalSttService()));

    [Fact]
    public async Task SubFloorAudio_FinalizesWithEmptyTranscript_WithoutModel()
    {
        UseEmptyModelRoot();
        try
        {
            var shared = new LocalSttService();
            var adapter = new LocalSttPhoneAdapter(shared);

            string? final = null;
            bool loopEnded = false;
            adapter.FinalTranscriptReceived += t => final = t;
            adapter.ReceiveLoopEnded += () => loopEnded = true;

            await adapter.ConnectAsync();
            // ~100ms of 16kHz mono PCM16 (3200 bytes) — under the 200ms floor → empty without loading the model.
            await adapter.SendAudioAsync(new byte[3200]);
            await adapter.FinalizeAsync();

            Assert.Equal("", final);   // fired, with empty text
            Assert.True(loopEnded);    // settle signal raised
            await adapter.DisposeAsync();
            shared.Dispose();
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public async Task NoAudio_FinalizesEmpty()
    {
        UseEmptyModelRoot();
        try
        {
            var adapter = new LocalSttPhoneAdapter(new LocalSttService());
            string? final = "unset";
            adapter.FinalTranscriptReceived += t => final = t;

            await adapter.ConnectAsync();
            await adapter.FinalizeAsync(); // never sent any audio

            Assert.Equal("", final);
            await adapter.DisposeAsync();
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public async Task SendAudio_BeforeConnect_DoesNotThrow_AndStillFinalizesEmpty()
    {
        UseEmptyModelRoot();
        try
        {
            var adapter = new LocalSttPhoneAdapter(new LocalSttService());
            string? final = null;
            adapter.FinalTranscriptReceived += t => final = t;

            // Frames arriving before ConnectAsync (a slightly-out-of-order phone) must not throw.
            await adapter.SendAudioAsync(new byte[1600]);
            await adapter.ConnectAsync();     // resets the buffer
            await adapter.FinalizeAsync();
            Assert.Equal("", final);
            await adapter.DisposeAsync();
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public async Task SubscribingInterim_DoesNothing_ButIsAllowed()
    {
        // The interface requires the interim event; local STT never fires it (decode-on-release). Subscribing
        // and unsubscribing must be harmless.
        var adapter = new LocalSttPhoneAdapter(new LocalSttService());
        Action<string> h = _ => Assert.Fail("interim should never fire on the local path");
        adapter.InterimTranscriptReceived += h;
        adapter.InterimTranscriptReceived -= h;
        await adapter.DisposeAsync();
    }
}
