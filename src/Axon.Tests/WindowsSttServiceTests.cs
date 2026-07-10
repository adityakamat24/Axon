using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Headless coverage for <see cref="WindowsSttService"/> — the WinRT boundary is mocked behind
/// <c>IWindowsSpeechEngine</c> so the pure event mapping (hypothesis→interim, result→final, completion/failure→
/// receive-loop end), the no-op audio push, connect error mapping, and the pure HRESULT/status classification are
/// all exercised without a microphone or the real recognizer.
/// </summary>
public sealed class WindowsSttServiceTests
{
    private sealed class FakeEngine : IWindowsSpeechEngine
    {
        public event Action<string>? HypothesisGenerated;
        public event Action<string>? ResultGenerated;
        public event Action<Exception>? SessionFailed;
        public event Action? SessionCompleted;

        public Exception? StartThrows;
        public int StartCount, StopCount, CancelCount, DisposeCount;

        public Task StartAsync(CancellationToken ct)
        {
            StartCount++;
            if (StartThrows is not null) throw StartThrows;
            return Task.CompletedTask;
        }
        public Task StopAsync() { StopCount++; return Task.CompletedTask; }
        public Task CancelAsync() { CancelCount++; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { DisposeCount++; return ValueTask.CompletedTask; }

        public void FireHypothesis(string t) => HypothesisGenerated?.Invoke(t);
        public void FireResult(string t) => ResultGenerated?.Invoke(t);
        public void FireFailed(Exception e) => SessionFailed?.Invoke(e);
        public void FireCompleted() => SessionCompleted?.Invoke();
    }

    // Lets a test set an arbitrary HRESULT so ConnectAsync's error mapping can be verified.
    private sealed class HrException : Exception
    {
        public HrException(int hr, string message) : base(message) => HResult = hr;
    }

    [Fact]
    public void Hypothesis_MapsToInterim_EmptySuppressed()
    {
        var engine = new FakeEngine();
        var svc = new WindowsSttService(engine);
        var interims = new List<string>();
        svc.InterimTranscriptReceived += interims.Add;

        engine.FireHypothesis("hello wor");
        engine.FireHypothesis("   ");   // whitespace suppressed
        engine.FireHypothesis("hello world");

        Assert.Equal(new[] { "hello wor", "hello world" }, interims);
    }

    [Fact]
    public void Result_MapsToFinal_IncludingEmpty()
    {
        var engine = new FakeEngine();
        var svc = new WindowsSttService(engine);
        var finals = new List<string>();
        svc.FinalTranscriptReceived += finals.Add;

        engine.FireResult("hello world");
        engine.FireResult("");   // silence still fires (treated as "nothing heard" upstream)

        Assert.Equal(new[] { "hello world", "" }, finals);
    }

    [Fact]
    public void Completed_EndsReceiveLoop()
    {
        var engine = new FakeEngine();
        var svc = new WindowsSttService(engine);
        int ended = 0;
        svc.ReceiveLoopEnded += () => ended++;

        engine.FireCompleted();
        Assert.Equal(1, ended);
    }

    [Fact]
    public void Failure_RaisesErrorThenEndsReceiveLoop_InOrder()
    {
        var engine = new FakeEngine();
        var svc = new WindowsSttService(engine);
        var order = new List<string>();
        svc.ErrorOccurred += m => order.Add("error:" + m);
        svc.ReceiveLoopEnded += () => order.Add("ended");

        engine.FireFailed(new WindowsSpeechUnavailableException(
            WindowsSpeechFailure.NoMicrophone, "No microphone is available."));

        Assert.Equal(2, order.Count);
        Assert.StartsWith("error:", order[0]);
        Assert.Contains("microphone", order[0]);
        Assert.Equal("ended", order[1]);
    }

    [Fact]
    public void EventOrdering_InterimsThenFinalThenComplete()
    {
        var engine = new FakeEngine();
        var svc = new WindowsSttService(engine);
        var log = new List<string>();
        svc.InterimTranscriptReceived += t => log.Add("i:" + t);
        svc.FinalTranscriptReceived += t => log.Add("f:" + t);
        svc.ReceiveLoopEnded += () => log.Add("end");

        engine.FireHypothesis("he");
        engine.FireHypothesis("hello");
        engine.FireResult("hello there");
        engine.FireCompleted();

        Assert.Equal(new[] { "i:he", "i:hello", "f:hello there", "end" }, log);
    }

    [Fact]
    public async Task Connect_CallsStart_AndSendAudioIsNoOp()
    {
        var engine = new FakeEngine();
        var svc = new WindowsSttService(engine);

        await svc.ConnectAsync();
        Assert.Equal(1, engine.StartCount);

        // A second connect is idempotent (does not re-start).
        await svc.ConnectAsync();
        Assert.Equal(1, engine.StartCount);

        await svc.SendAudioAsync(new byte[64]); // no-op: the recognizer self-captures — must complete, never throw

        await svc.FinalizeAsync();
        Assert.Equal(1, engine.StopCount);

        await svc.DisposeAsync();
        Assert.Equal(1, engine.CancelCount);
        Assert.Equal(1, engine.DisposeCount);
    }

    [Fact]
    public async Task Connect_PropagatesUnavailableException_AsIs()
    {
        var privacy = new WindowsSpeechUnavailableException(
            WindowsSpeechFailure.PrivacyConsentRequired, "Turn on online speech recognition.");
        var engine = new FakeEngine { StartThrows = privacy };
        var svc = new WindowsSttService(engine);

        var ex = await Assert.ThrowsAsync<WindowsSpeechUnavailableException>(() => svc.ConnectAsync());
        Assert.Same(privacy, ex);
    }

    [Fact]
    public async Task Connect_MapsGenericException_ToUnavailable()
    {
        var engine = new FakeEngine { StartThrows = new InvalidOperationException("boom") };
        var svc = new WindowsSttService(engine);

        var ex = await Assert.ThrowsAsync<WindowsSpeechUnavailableException>(() => svc.ConnectAsync());
        Assert.Equal(WindowsSpeechFailure.Unknown, ex.Reason);
    }

    [Fact]
    public async Task Connect_MapsPrivacyHResult_ToConsentRequired()
    {
        var engine = new FakeEngine
        {
            StartThrows = new HrException(WindowsSpeechErrors.PrivacyConsentHResult, "denied"),
        };
        var svc = new WindowsSttService(engine);

        var ex = await Assert.ThrowsAsync<WindowsSpeechUnavailableException>(() => svc.ConnectAsync());
        Assert.Equal(WindowsSpeechFailure.PrivacyConsentRequired, ex.Reason);
        Assert.Contains("speech", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("The recording device is unavailable", WindowsSpeechFailure.NoMicrophone)]
    [InlineData("speech language not installed for this locale", WindowsSpeechFailure.LanguageUnavailable)]
    [InlineData("network is unreachable", WindowsSpeechFailure.NetworkRequired)]
    [InlineData("something entirely unexpected", WindowsSpeechFailure.Unknown)]
    public void Describe_ClassifiesByMessageKeywords(string message, WindowsSpeechFailure expected)
    {
        (WindowsSpeechFailure reason, string text) = WindowsSpeechErrors.Describe(0, message);
        Assert.Equal(expected, reason);
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    [Fact]
    public void Describe_PrivacyHResult_TakesPrecedence()
    {
        (WindowsSpeechFailure reason, string text) =
            WindowsSpeechErrors.Describe(WindowsSpeechErrors.PrivacyConsentHResult, "ignored message");
        Assert.Equal(WindowsSpeechFailure.PrivacyConsentRequired, reason);
        Assert.Contains("Settings", text);
    }
}
