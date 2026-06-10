using Axon.Core;
using Axon.Perception;

namespace Axon;

/// <summary>
/// Bridges the phone companion's streaming <see cref="ISttProvider"/> contract onto the FREE, offline
/// <see cref="LocalSttService"/> (Parakeet) so a phone voice turn is decoded ON-DEVICE — no AssemblyAI key
/// needed when the user selected <c>SttProvider=local</c>. The phone's hold-to-talk streams 16 kHz mono PCM16
/// binary frames; this adapter BUFFERS them per utterance and decodes the whole buffer on
/// <see cref="FinalizeAsync"/> (key-up) via the SHARED recognizer's <see cref="LocalSttService.DecodeAsync"/>.
///
/// <para><b>RAM / concurrency.</b> The adapter holds only its OWN small PCM byte buffer (≤30 s) and reuses the
/// ONE ~1 GB <see cref="LocalSttService"/> recognizer instance the desk path already loaded — it never
/// constructs a second recognizer. Because the audio is passed to <c>DecodeAsync</c> as a parameter (not a
/// shared service buffer), a phone utterance and a concurrent desk utterance can never interleave. v1 has no
/// interim results (decode-on-release), matching the desk local-STT path — the phone keeps its caption on the
/// final text.</para>
/// </summary>
public sealed class LocalSttPhoneAdapter : ISttProvider
{
    // 30 s of 16 kHz mono PCM16 — the same hard cap as LocalSttService's own buffer.
    private const int MaxBufferBytes = 16_000 * 2 * 30;

    private readonly LocalSttService _stt;
    private readonly object _lock = new();
    private byte[] _buffer = new byte[MaxBufferBytes];
    private int _count;
    private bool _capWarned;

    public LocalSttPhoneAdapter(LocalSttService stt) => _stt = stt;

    // v1 decode-on-release: no interim partials (same as the desk local path). The interface requires the event,
    // but local STT never emits partials — empty add/remove accessors satisfy ISttProvider without an unused
    // backing field (so no subscriber waits forever, and no CS0414). FinalTranscriptReceived carries the decoded
    // text (or "" for silence); ReceiveLoopEnded fires after each decode so the session settles.
    public event Action<string>? InterimTranscriptReceived { add { } remove { } }
    public event Action<string>? FinalTranscriptReceived;
    public event Action? ReceiveLoopEnded;

    /// <summary>Begins a new utterance: resets the per-utterance PCM buffer. (No socket — purely local.)</summary>
    public Task ConnectAsync(CancellationToken ct = default)
    {
        lock (_lock) { _count = 0; _capWarned = false; }
        Logger.Log("[STT-local] phone utterance started -- buffering PCM16");
        return Task.CompletedTask;
    }

    /// <summary>Appends a streamed PCM16 frame from the phone. Never blocks; truncates past the 30 s cap.</summary>
    public Task SendAudioAsync(byte[] pcm16)
    {
        if (pcm16 is { Length: > 0 })
        {
            lock (_lock)
            {
                int space = MaxBufferBytes - _count;
                if (space <= 0)
                {
                    if (!_capWarned) { Logger.Log("[STT-local] phone 30s buffer cap reached -- truncating"); _capWarned = true; }
                }
                else
                {
                    int take = Math.Min(pcm16.Length, space);
                    Buffer.BlockCopy(pcm16, 0, _buffer, _count, take);
                    _count += take;
                }
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Key-up: decode the buffered utterance on the shared recognizer and fire FinalTranscriptReceived.</summary>
    public async Task FinalizeAsync(CancellationToken ct = default)
    {
        byte[] audio;
        int count;
        lock (_lock)
        {
            audio = _buffer;
            count = _count;
            // Swap in a fresh buffer so a follow-up utterance on the same adapter doesn't see stale audio.
            _buffer = new byte[MaxBufferBytes];
            _count = 0;
            _capWarned = false;
        }

        string transcript = "";
        try
        {
            LocalSttResult result = await _stt.DecodeAsync(audio, count, ct).ConfigureAwait(false);
            transcript = result.Transcript;
        }
        catch (OperationCanceledException) { throw; }
        catch (ModelNotInstalledException ex)
        {
            // Should not happen (App only wires this adapter when the model is installed), but never throw into
            // the session loop — surface empty so the phone shows "heard nothing" rather than erroring out.
            Logger.Error($"[STT-local] phone decode: model not installed: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Error($"[STT-local] phone decode failed: {ex.Message}");
        }

        FinalTranscriptReceived?.Invoke(transcript);
        ReceiveLoopEnded?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        // The shared LocalSttService recognizer is owned by App (desk path) — do NOT unload it here.
        FinalTranscriptReceived = null;
        ReceiveLoopEnded = null;
        return ValueTask.CompletedTask;
    }
}
