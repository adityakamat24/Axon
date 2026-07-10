using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Axon.Core;
using Axon.Execution;
using Axon.Reasoning;
using Axon.Reminders;
using Axon.Storage;
using Brush = System.Windows.Media.Brush;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
// Axon.App enables BOTH UseWPF and UseWindowsForms, so these names are ambiguous under implicit usings
// (System.Windows.Forms also defines KeyEventArgs/TabControl). Alias each to its WPF type explicitly.
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TabControl = System.Windows.Controls.TabControl;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;

namespace Axon;

/// <summary>
/// The persistent COMMAND CENTER (workstream W1) — the one place to SEE and DRIVE Axon: type to it (composer +
/// live transcript), watch what's running (active builds + the foreground turn + reminders/watchers due soon),
/// triage failures that the 2.8s island toast dropped (a durable error inbox with retry/dismiss), and search
/// across every local store at once. Constructor-DI'd like <c>AuditLogWindow</c>; all reads run off the UI
/// thread via <see cref="System.Threading.Tasks.Task.Run"/>; every dependency is OPTIONAL so the window degrades
/// gracefully (and constructs headless in the STA smoke test) when a feature is disabled/unavailable.
/// </summary>
public partial class CommandCenterWindow : Window
{
    private const int TabAsk = 0, TabJobs = 1, TabErrors = 2, TabSearch = 3;
    private const int MaxTranscriptLines = 400;

    private static readonly Brush YouBrush = new SolidColorBrush(Color.FromRgb(0x8F, 0xB4, 0xFF));
    private static readonly Brush AxonBrush = new SolidColorBrush(Color.FromRgb(0x5B, 0xD6, 0x8A));
    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0x68, 0x5B));
    private static readonly Brush NeutralBrush = new SolidColorBrush(Color.FromRgb(0xB9, 0xB9, 0xC2));

    private readonly CompanionManager? _companion;
    private readonly UnifiedSearchService? _search;
    private readonly ErrorStore? _errors;
    private readonly ErrorInbox? _inbox;
    private readonly SqliteConversationStore? _conversation;
    private readonly BuildJobManager? _buildJobs;
    private readonly SqliteReminderStore? _reminders;
    private readonly SqliteWatcherStore? _watchers;

    private readonly ObservableCollection<TranscriptLine> _transcript = new();
    private readonly DispatcherTimer _jobsTimer;

    public CommandCenterWindow(
        CompanionManager? companion = null,
        UnifiedSearchService? search = null,
        ErrorStore? errors = null,
        ErrorInbox? inbox = null,
        SqliteConversationStore? conversation = null,
        BuildJobManager? buildJobs = null,
        SqliteReminderStore? reminders = null,
        SqliteWatcherStore? watchers = null)
    {
        _companion = companion;
        _search = search;
        _errors = errors;
        _inbox = inbox;
        _conversation = conversation;
        _buildJobs = buildJobs;
        _reminders = reminders;
        _watchers = watchers;

        InitializeComponent();

        TranscriptPanel.ItemsSource = _transcript;
        _jobsTimer = new DispatcherTimer { Interval = System.TimeSpan.FromSeconds(3) };
        _jobsTimer.Tick += OnJobsTimerTick;

        if (_companion is not null)
        {
            _companion.StateChanged += OnCompanionState;
            _companion.TypedTurnCompleted += OnCompanionTyped;
            _companion.ReplyReady += OnCompanionReply;
            _companion.FeedbackReceived += OnCompanionFeedback;
            _companion.InterimTranscriptReceived += OnCompanionInterim;
            _companion.TranscriptConfirmed += OnCompanionTranscriptConfirmed;
        }
        else
        {
            SendButton.IsEnabled = false;
            ComposerBox.IsEnabled = false;
            BusyText.Text = "Type-to-Axon is unavailable in this window.";
            BusyBanner.Visibility = Visibility.Visible;
        }

        if (_inbox is not null)
            _inbox.Recorded += OnErrorRecorded;

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadScrollback();
        RefreshErrors();
        _jobsTimer.Start();
        if (_companion is not null) UpdateBusy(_companion.CurrentState);
        try { ComposerBox.Focus(); } catch { }
    }

    private void OnClosed(object? sender, System.EventArgs e)
    {
        _jobsTimer.Stop();
        _jobsTimer.Tick -= OnJobsTimerTick;
        if (_companion is not null)
        {
            _companion.StateChanged -= OnCompanionState;
            _companion.TypedTurnCompleted -= OnCompanionTyped;
            _companion.ReplyReady -= OnCompanionReply;
            _companion.FeedbackReceived -= OnCompanionFeedback;
            _companion.InterimTranscriptReceived -= OnCompanionInterim;
            _companion.TranscriptConfirmed -= OnCompanionTranscriptConfirmed;
        }
        if (_inbox is not null)
            _inbox.Recorded -= OnErrorRecorded;
    }

    // ── ASK: composer + transcript ───────────────────────────────────────────────

    private async void LoadScrollback()
    {
        try
        {
            if (_conversation is null) return;
            IReadOnlyList<ScrollbackEntry> entries =
                await System.Threading.Tasks.Task.Run(() => _conversation.ReadRecent(60)).ConfigureAwait(true);
            foreach (ScrollbackEntry en in entries)
            {
                string role = RoleLabel(en.Role);
                _transcript.Add(new TranscriptLine(role, en.Text, en.CreatedUtc.ToLocalTime().ToString("HH:mm"), RoleBrushFor(role)));
            }
            TrimTranscript();
            ScrollTranscriptToEnd();
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] scrollback load failed: {ex.Message}"); }
    }

    private void OnComposerKeyDown(object sender, KeyEventArgs e)
    {
        // Enter submits; Shift+Enter inserts a newline (AcceptsReturn handles the newline).
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            OnSend(sender, e);
        }
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_companion is null) return;
            string text = (ComposerBox.Text ?? "").Trim();
            if (text.Length == 0) return;
            if (_companion.IsBusy)
            {
                UpdateBusy(_companion.CurrentState);
                return;
            }
            ComposerBox.Clear();
            LiveCaption.Text = "";
            SendButton.IsEnabled = false;
            string? reply = await _companion.SubmitTypedTextAsync(text);
            // TypedTurnCompleted + ReplyReady already appended both lines. A null reply with a still-idle loop
            // means the submit lost a race to a voice turn that opened between our check and the call.
            if (reply is null && _companion is { IsBusy: false })
                AppendTranscript("Error", "Couldn't run that just now — try again.");
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] send failed: {ex.Message}"); }
        finally { if (_companion is not null) SendButton.IsEnabled = !_companion.IsBusy; }
    }

    private void OnCompanionState(AppState state, long gen) =>
        Dispatcher.BeginInvoke(() => UpdateBusy(state));

    private void OnCompanionTyped(string user, string reply) => AppendTranscript("You", user);
    private void OnCompanionReply(string reply) => AppendTranscript("Axon", reply);
    private void OnCompanionFeedback(string msg) => AppendTranscript("Error", msg);

    private void OnCompanionInterim(string text) =>
        Dispatcher.BeginInvoke(() => { LiveCaption.Text = string.IsNullOrWhiteSpace(text) ? "" : "“" + text + "”"; });

    private void OnCompanionTranscriptConfirmed() =>
        Dispatcher.BeginInvoke(() => { LiveCaption.Text = ""; });

    private void UpdateBusy(AppState state)
    {
        // A dictation HOLD keeps CompanionManager.IsBusy true while State stays Idle, so a state-only check
        // would leave the banner hidden and Send enabled even though a submit will no-op — mirror the exact
        // IsBusy gate OnSend uses so the user always sees why nothing happened.
        bool dictating = _companion is { IsBusy: true } && state == AppState.Idle;
        bool busy = state != AppState.Idle || dictating;
        BusyBanner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
            BusyText.Text = dictating
                ? "Axon is dictating elsewhere…"
                : state switch
                {
                    AppState.Listening => "Axon is listening…",
                    AppState.Processing => "Axon is thinking…",
                    AppState.Speaking => "Axon is speaking…",
                    _ => "Axon is busy…",
                };
        if (_companion is not null) SendButton.IsEnabled = !busy;
    }

    private void AppendTranscript(string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => AppendTranscript(role, text)); return; }
        _transcript.Add(new TranscriptLine(role, text.Trim(), System.DateTime.Now.ToString("HH:mm"), RoleBrushFor(role)));
        TrimTranscript();
        ScrollTranscriptToEnd();
    }

    private void TrimTranscript()
    {
        while (_transcript.Count > MaxTranscriptLines) _transcript.RemoveAt(0);
    }

    private void ScrollTranscriptToEnd()
    {
        try { TranscriptScroll.ScrollToEnd(); } catch { }
    }

    private static string RoleLabel(string role) =>
        string.Equals(role, "user", System.StringComparison.OrdinalIgnoreCase) ? "You"
        : string.Equals(role, "assistant", System.StringComparison.OrdinalIgnoreCase) ? "Axon"
        : role;

    private static Brush RoleBrushFor(string role) => role switch
    {
        "You" => YouBrush,
        "Axon" => AxonBrush,
        "Error" => ErrorBrush,
        _ => NeutralBrush,
    };

    // ── JOBS ──────────────────────────────────────────────────────────────────────

    private void OnJobsTimerTick(object? sender, System.EventArgs e)
    {
        if (Tabs.SelectedIndex == TabJobs) RefreshJobs();
    }

    private void OnRefreshJobs(object sender, RoutedEventArgs e) => RefreshJobs();

    private async void RefreshJobs()
    {
        try
        {
            List<JobRow> rows = await System.Threading.Tasks.Task.Run(GatherJobs).ConfigureAwait(true);
            JobsGrid.ItemsSource = rows;
            JobsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] jobs refresh failed: {ex.Message}"); }
    }

    private List<JobRow> GatherJobs()
    {
        var rows = new List<JobRow>();

        // The foreground turn (a live conversation/typed turn owns the loop).
        if (_companion is not null && _companion.CurrentState != AppState.Idle)
            rows.Add(new JobRow("Turn", "Current interaction", _companion.CurrentState.ToString(), "now"));

        // Delegated builds (non-blocking background jobs).
        if (_buildJobs is not null)
        {
            try
            {
                foreach (BuildActivity b in _buildJobs.ActiveBuilds())
                    rows.Add(new JobRow("Build", b.Name, string.IsNullOrWhiteSpace(b.LastStatus) ? "running…" : b.LastStatus, Ago(b.StartedUtc)));
            }
            catch (System.Exception ex) { Logger.Log($"[CommandCenter] builds read failed: {ex.Message}"); }
        }

        // Reminders due within the next 24h, soonest first.
        if (_reminders is not null)
        {
            try
            {
                System.DateTime cutoff = System.DateTime.UtcNow.AddHours(24);
                var pending = _reminders.GetPendingAsync().GetAwaiter().GetResult();
                foreach (ReminderRecord r in pending.Where(r => r.DueUtc <= cutoff).OrderBy(r => r.DueUtc).Take(20))
                    rows.Add(new JobRow("Reminder", r.Text, "due " + r.DueUtc.ToLocalTime().ToString("g"), Until(r.DueUtc)));
            }
            catch (System.Exception ex) { Logger.Log($"[CommandCenter] reminders read failed: {ex.Message}"); }
        }

        // Standing watchers ("tell me when…").
        if (_watchers is not null)
        {
            try
            {
                foreach (WatcherRecord w in _watchers.GetActiveAsync().GetAwaiter().GetResult())
                    rows.Add(new JobRow("Watcher", w.Describe.Length > 0 ? w.Describe : $"{w.Kind}: {w.Arg1}", "waiting", Ago(w.CreatedUtc)));
            }
            catch (System.Exception ex) { Logger.Log($"[CommandCenter] watchers read failed: {ex.Message}"); }
        }

        return rows;
    }

    // ── ERRORS ────────────────────────────────────────────────────────────────────

    private void OnErrorRecorded() => Dispatcher.BeginInvoke(() => { if (Tabs.SelectedIndex == TabErrors) RefreshErrors(); });

    private void OnRefreshErrors(object sender, RoutedEventArgs e) => RefreshErrors();

    private async void RefreshErrors()
    {
        try
        {
            if (_errors is not { } store)
            {
                ErrorsEmpty.Text = "Error inbox unavailable.";
                ErrorsEmpty.Visibility = Visibility.Visible;
                return;
            }
            var records = await System.Threading.Tasks.Task.Run(
                () => store.ListActiveAsync(200).GetAwaiter().GetResult()).ConfigureAwait(true);
            var rows = records.Select(er => new ErrorRow(
                er.Id, er.TsUtc.ToLocalTime().ToString("MMM d HH:mm"), er.Source, er.Message,
                er.RetryText, er.RetryText.Length > 0)).ToList();
            ErrorsGrid.ItemsSource = rows;
            ErrorsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (rows.Count == 0) ErrorsEmpty.Text = "No errors — all clear.";
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] errors refresh failed: {ex.Message}"); }
    }

    private async void OnRetryError(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is not ErrorRow row) return;

            // No retryable request, or no companion → just dismiss (nothing to re-run).
            if (!row.HasRetry || _companion is null)
            {
                if (_errors is not null) await _errors.DismissAsync(row.Id);
                RefreshErrors();
                return;
            }

            // Don't DISCARD the error record until the retry has actually run. If Axon is busy (a voice turn or
            // a dictation hold), keep the row and tell the user, instead of losing both the record and the retry.
            if (_companion.IsBusy)
            {
                Tabs.SelectedIndex = TabAsk;
                UpdateBusy(_companion.CurrentState);
                AppendTranscript("Error", "Axon is busy right now — try that retry again in a moment.");
                return;
            }

            Tabs.SelectedIndex = TabAsk;
            string? reply = await _companion.SubmitTypedTextAsync(row.RetryText);
            if (reply is null)
            {
                // Lost a race to a turn that opened between the busy check and the call — keep the record.
                AppendTranscript("Error", "Couldn't run that retry just now — try again.");
                return;
            }
            // The retry actually ran — now it's safe to clear the original error record.
            if (_errors is not null) await _errors.DismissAsync(row.Id);
            RefreshErrors();
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] retry failed: {ex.Message}"); }
    }

    private async void OnDismissError(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is not ErrorRow row) return;
            if (_errors is not null) await _errors.DismissAsync(row.Id);
            RefreshErrors();
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] dismiss failed: {ex.Message}"); }
    }

    private async void OnClearAllErrors(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_errors is not null) await _errors.DismissAllAsync();
            RefreshErrors();
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] clear-all failed: {ex.Message}"); }
    }

    // ── SEARCH ────────────────────────────────────────────────────────────────────

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; OnRunSearch(sender, e); }
    }

    private async void OnRunSearch(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_search is not { } search)
            {
                SearchEmpty.Text = "Search is unavailable in this window.";
                SearchEmpty.Visibility = Visibility.Visible;
                return;
            }
            string q = (SearchBox.Text ?? "").Trim();
            IReadOnlyList<SearchHit> hits = await System.Threading.Tasks.Task.Run(
                () => search.SearchAsync(q.Length == 0 ? null : q).GetAwaiter().GetResult()).ConfigureAwait(true);
            var rows = hits.Select(h => new SearchResultRow(
                h.Kind, h.Title, h.Snippet, h.TimestampUtc.ToLocalTime().ToString("MMM d HH:mm"), h.RevealRef)).ToList();
            ResultsList.ItemsSource = rows;
            SearchEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (rows.Count == 0)
                SearchEmpty.Text = q.Length == 0 ? "Type something to search." : $"No results for “{q}”.";
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] search failed: {ex.Message}"); }
    }

    private async void OnResultClicked(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is not SearchResultRow row) return;
            // "Reveal" the most actionable kind: re-open a saved board through the normal desktop path.
            if (string.Equals(row.Kind, "Board", System.StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(row.RevealRef) && _companion is not null)
            {
                Tabs.SelectedIndex = TabAsk;
                if (_companion.IsBusy) { UpdateBusy(_companion.CurrentState); AppendTranscript("Error", "Axon is busy — try opening that again in a moment."); return; }
                string? reply = await _companion.SubmitTypedTextAsync($"show my {row.RevealRef} board");
                if (reply is null) AppendTranscript("Error", "Couldn't open that just now — try again.");
            }
            // Other kinds already show their full snippet inline — nothing more to open.
        }
        catch (System.Exception ex) { Logger.Log($"[CommandCenter] reveal failed: {ex.Message}"); }
    }

    // ── Tabs ──────────────────────────────────────────────────────────────────────

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectionChanged is a routed event — inner DataGrid/ListBox selections bubble here too. Only act on
        // the TabControl's own selection change (Source is the raising Selector).
        if (e.Source is not TabControl) return;
        switch (Tabs.SelectedIndex)
        {
            case TabJobs: RefreshJobs(); break;
            case TabErrors: RefreshErrors(); break;
        }
    }

    // ── Formatting helpers ─────────────────────────────────────────────────────────

    private static string Ago(System.DateTime utc)
    {
        System.TimeSpan d = System.DateTime.UtcNow - utc.ToUniversalTime();
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes}m ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}h ago";
        return utc.ToLocalTime().ToString("MMM d");
    }

    private static string Until(System.DateTime utc)
    {
        System.TimeSpan d = utc.ToUniversalTime() - System.DateTime.UtcNow;
        if (d.TotalSeconds <= 0) return "now";
        if (d.TotalMinutes < 60) return $"in {(int)d.TotalMinutes}m";
        if (d.TotalHours < 24) return $"in {(int)d.TotalHours}h";
        return utc.ToLocalTime().ToString("MMM d");
    }

    // ── View models ────────────────────────────────────────────────────────────────

    private sealed record TranscriptLine(string Role, string Text, string TimeLocal, Brush RoleBrush);
    private sealed record JobRow(string Kind, string Title, string Status, string When);
    private sealed record ErrorRow(long Id, string TimeLocal, string Source, string Message, string RetryText, bool HasRetry);
    private sealed record SearchResultRow(string Kind, string Title, string Snippet, string TimeLocal, string? RevealRef);
}
