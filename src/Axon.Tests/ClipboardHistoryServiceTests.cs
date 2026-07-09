using Axon;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Fake <see cref="IClipboardListener"/> — lets tests drive a "clipboard changed" event without any real
/// Win32 clipboard/window, per the thin-seam requirement (workstream C2b).
/// </summary>
internal sealed class FakeClipboardListener : IClipboardListener
{
    public bool Started { get; private set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }
    public event Action? ClipboardChanged;

    public void Start() { Started = true; StartCount++; }
    public void Stop() { Started = false; StopCount++; }
    public void Fire() => ClipboardChanged?.Invoke();
    public void Dispose() { }
}

/// <summary>
/// Covers <see cref="ClipboardHistoryService"/> (workstream C2b): the enable gate, the PURE denylist
/// decision (<see cref="ClipboardHistoryService.ShouldSkipProcess"/>), listener start/stop, and end-to-end
/// capture into a real temp-db <see cref="ClipboardHistoryStore"/> (never touching a real clipboard/window).
/// </summary>
public sealed class ClipboardHistoryServiceTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-clipboard-svc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    /// <summary>Awaits the service's next background capture attempt (bounded — never hangs a test).</summary>
    private static async Task<(bool Added, Exception? Error)> AwaitNextCapture(ClipboardHistoryService svc, Action trigger)
    {
        var tcs = new TaskCompletionSource<(bool, Exception?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(bool added, Exception? ex) => tcs.TrySetResult((added, ex));
        svc.CaptureAttempted += Handler;
        try
        {
            trigger();
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(completed == tcs.Task, "clipboard capture did not complete within the timeout");
            return await tcs.Task;
        }
        finally { svc.CaptureAttempted -= Handler; }
    }

    // ── Pure denylist decision ───────────────────────────────────────────────────

    [Theory]
    [InlineData("1password")]
    [InlineData("keepass")]
    [InlineData("bitwarden")]
    [InlineData("LastPass")] // case-insensitive (reuses ScreenContext's single-sourced list)
    public void ShouldSkipProcess_Denylisted_ReturnsTrue(string process)
        => Assert.True(ClipboardHistoryService.ShouldSkipProcess(process));

    [Theory]
    [InlineData("chrome")]
    [InlineData("notepad")]
    [InlineData(null)]
    [InlineData("")]
    public void ShouldSkipProcess_NonDenylisted_ReturnsFalse(string? process)
        => Assert.False(ClipboardHistoryService.ShouldSkipProcess(process));

    // ── Start/Stop ────────────────────────────────────────────────────────────────

    [Fact]
    public void Start_StartsUnderlyingListener()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            var svc = new ClipboardHistoryService(listener, store, () => true, () => 7, () => "text", () => "chrome");

            svc.Start();
            Assert.True(listener.Started);
            Assert.Equal(1, listener.StartCount);

            svc.Start(); // second call is a no-op
            Assert.Equal(1, listener.StartCount);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Stop_StopsUnderlyingListener()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            var svc = new ClipboardHistoryService(listener, store, () => true, () => 7, () => "text", () => "chrome");

            svc.Start();
            svc.Stop();
            Assert.False(listener.Started);
            Assert.Equal(1, listener.StopCount);

            svc.Stop(); // second call (never started again) is a no-op
            Assert.Equal(1, listener.StopCount);
        }
        finally { CleanUp(dir); }
    }

    // ── Capture gating + end-to-end ──────────────────────────────────────────────

    [Fact]
    public async Task ClipboardChanged_WhenEnabled_CapturesIntoStore()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => "hello from the test", getForegroundProcess: () => "chrome");

            var (added, error) = await AwaitNextCapture(svc, listener.Fire);
            Assert.True(added);
            Assert.Null(error);

            var recent = await store.SearchAsync(null, 10);
            Assert.Single(recent);
            Assert.Equal("hello from the test", recent[0].Text);
            Assert.Equal("chrome", recent[0].SourceProcess);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardChanged_ReturnsPromptly_WhileABlockedReadCompletesInBackground()
    {
        // REVIEW FIX (W1+W2 panel): the WM_CLIPBOARDUPDATE handler used to run the clipboard READ
        // synchronously on the listener's (UI) thread — a contended clipboard (STA Join + WinForms'
        // CLIPBRD_E_CANT_OPEN retries) froze the island for seconds on every system-wide copy. The whole
        // capture body now runs on the thread pool: firing the listener must return immediately even while
        // the read is blocked, and the capture must still complete once the read unblocks.
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            using var readGate = new ManualResetEventSlim(false);
            var captured = new TaskCompletionSource<(bool Added, Exception? Error)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => { readGate.Wait(TimeSpan.FromSeconds(10)); return "late text"; },
                getForegroundProcess: () => "chrome");
            svc.CaptureAttempted += (added, error) => captured.TrySetResult((added, error));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            listener.Fire(); // handler must NOT block on the gated read
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 500,
                $"the clipboard-change handler blocked the listener thread for {sw.ElapsedMilliseconds}ms");

            readGate.Set(); // unblock the background capture
            var (added, error) = await captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(added);
            Assert.Null(error);

            var recent = await store.SearchAsync(null, 10);
            Assert.Contains(recent, r => r.Text == "late text");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void ClipboardChanged_WhenDisabled_NeverReadsClipboardOrStores()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            bool readCalled = false;
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => false, retentionDays: () => 7,
                readClipboardText: () => { readCalled = true; return "should never be read"; },
                getForegroundProcess: () => "chrome");

            listener.Fire();

            Assert.False(readCalled); // disabled short-circuits BEFORE touching the clipboard at all
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void ClipboardChanged_ForegroundIsPasswordManager_NeverReadsClipboardOrStores()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            bool readCalled = false;
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => { readCalled = true; return "a vault secret"; },
                getForegroundProcess: () => "1Password"); // denylisted

            listener.Fire();

            Assert.False(readCalled); // denylist check happens BEFORE the clipboard is ever touched
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardChanged_EmptyClipboardText_IsNotCaptured()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            bool captureAttempted = false;
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => "   ", getForegroundProcess: () => "chrome");
            svc.CaptureAttempted += (_, _) => captureAttempted = true;

            // Whitespace-only clipboard text short-circuits BEFORE the background write — nothing to await.
            listener.Fire();
            await Task.Delay(100); // give any (unexpected) background task a moment

            Assert.False(captureAttempted);
            Assert.Empty(await store.SearchAsync(null, 10));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardChanged_ClipboardReadThrows_IsSwallowed()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => throw new InvalidOperationException("clipboard locked"),
                getForegroundProcess: () => "chrome");

            // Must not throw out of the event handler.
            var ex = Record.Exception(listener.Fire);
            Assert.Null(ex);
            await Task.Delay(50); // give any (unexpected) background task a moment
            Assert.Empty(await store.SearchAsync(null, 10));
        }
        finally { CleanUp(dir); }
    }

    // ── Sensitive-clipboard (OS-format opt-out) guard ────────────────────────────
    // Security-review fix: a password copied from a BROWSER-EXTENSION manager (Bitwarden/1Password/LastPass)
    // has foreground process chrome.exe/msedge.exe — invisible to ShouldSkipProcess's native-app denylist —
    // so it used to be captured verbatim. The isSensitiveClipboard seam lets these tests drive "sensitive
    // present" WITHOUT touching a real clipboard/Win32 format.

    [Fact]
    public void ClipboardChanged_ClipboardIsSensitive_NeverReadsClipboardOrStores()
    {
        // RED (pre-fix) would have this fail: with no sensitivity guard, ShouldSkipProcess("chrome") passes
        // (chrome isn't in the native denylist) and the read/store proceeds regardless of the OS opt-out.
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            bool readCalled = false;
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => { readCalled = true; return "a vault secret"; },
                getForegroundProcess: () => "chrome", // NOT process-denylisted — the OS-format guard must still catch it
                isSensitiveClipboard: () => true);

            listener.Fire();

            Assert.False(readCalled); // the sensitivity probe short-circuits BEFORE the clipboard is ever touched
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardChanged_ClipboardIsNotSensitive_CapturesAsToday()
    {
        // GREEN counterpart: the sensitivity guard must not block ordinary (non-sensitive) captures.
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => "hello from the test", getForegroundProcess: () => "chrome",
                isSensitiveClipboard: () => false);

            var (added, error) = await AwaitNextCapture(svc, listener.Fire);
            Assert.True(added);
            Assert.Null(error);

            var recent = await store.SearchAsync(null, 10);
            Assert.Single(recent);
            Assert.Equal("hello from the test", recent[0].Text);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void ClipboardChanged_SensitivityProbeThrows_FailsClosed_NeverReadsClipboardOrStores()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            bool readCalled = false;
            var svc = new ClipboardHistoryService(listener, store,
                isEnabled: () => true, retentionDays: () => 7,
                readClipboardText: () => { readCalled = true; return "should never be read"; },
                getForegroundProcess: () => "chrome",
                isSensitiveClipboard: () => throw new InvalidOperationException("clipboard format probe failed"));

            // Must not throw out of the event handler, and must fail CLOSED (skip), not open.
            var ex = Record.Exception(listener.Fire);
            Assert.Null(ex);
            Assert.False(readCalled);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void ClipboardHistoryService_DefaultsIsSensitiveClipboard_WhenNotSupplied()
    {
        // The 6-arg constructor call every OTHER test in this file (and App.xaml.cs pre-fix) uses must keep
        // compiling and behaving exactly as before — isSensitiveClipboard defaults to the real Win32 probe.
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            var listener = new FakeClipboardListener();
            var ex = Record.Exception(() =>
                new ClipboardHistoryService(listener, store, () => true, () => 7, () => "text", () => "chrome"));
            Assert.Null(ex);
        }
        finally { CleanUp(dir); }
    }
}
