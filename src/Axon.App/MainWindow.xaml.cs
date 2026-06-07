using System.Windows;
using Axon.Core;

namespace Axon;

/// <summary>
/// Invisible message-pump window. Hosts the HotkeyService (requires an HWND)
/// and drives CompanionManager.
/// </summary>
public partial class MainWindow : Window
{
    private readonly HotkeyService _hotkey;
    private readonly CompanionManager _companion;
    private readonly OverlayWindow _overlay;
    private readonly IslandWindow? _island;   // null when the island failed to construct — the core runs without it

    public MainWindow(AppSettings settings, CompanionManager companion, OverlayWindow overlay, IslandWindow? island)
    {
        InitializeComponent();

        _companion = companion;
        _overlay = overlay;
        _island = island;
        _hotkey = new HotkeyService(settings.HotkeyModifiers, settings.HotkeyVirtualKey,
            settings.EnableDictation ? settings.DictationHotkeyModifiers : 0,
            settings.EnableDictation ? settings.DictationHotkeyVirtualKey : 0);

        // Wire companion events to overlay
        _companion.StateChanged += state =>
            Dispatcher.Invoke(() => _overlay.SetState(state));

        _companion.PointReceived += (x, y, label) =>
            Dispatcher.Invoke(() => _overlay.ShowTargetAt(x, y, label));

        // BeginInvoke (NON-blocking), NOT Invoke: AudioLevelChanged fires ~50×/s FROM THE AUDIO CAPTURE THREAD.
        // A blocking Invoke makes the capture thread wait on the UI thread — and when push-to-talk is released,
        // the UI thread is inside _audio.Stop() (WASAPI StopRecording/Dispose) waiting for that same capture
        // thread to finish its callback ⇒ DEADLOCK (the app froze right after "[Audio] Stopping", before
        // "Capture stopped"). A fire-and-forget level meter must never block the capture thread. (The island's
        // AudioLevelChanged subscription already uses BeginInvoke for the same reason.)
        _companion.AudioLevelChanged += level =>
            Dispatcher.BeginInvoke(() => _overlay.SetAudioLevel(level));

        _companion.FeedbackReceived += msg =>
            Dispatcher.Invoke(() => _overlay.ShowFeedback(msg));

        _companion.TranscriptConfirmed +=
            () => Dispatcher.Invoke(() => _overlay.PulseSpinner());

        // Wire companion events to the island ALONGSIDE the overlay — the island is the primary state/output
        // surface. Only when the island actually constructed (it is optional; the overlay above is the fallback).
        // Every island entry point self-marshals, but we mirror the overlay's Dispatcher pattern.
        // AudioLevelChanged is high-frequency (~50/s), so it goes through BeginInvoke to avoid blocking.
        if (island is not null)
        {
            _companion.StateChanged += state =>
                Dispatcher.Invoke(() => island.SetState(state));

            _companion.AudioLevelChanged += level =>
                Dispatcher.BeginInvoke(() => island.SetAudioLevel(level));

            _companion.InterimTranscriptReceived += text =>
                Dispatcher.Invoke(() => island.SetInterimTranscript(text));

            _companion.ReplyReady += text =>
                Dispatcher.Invoke(() => island.ShowReply(text));

            _companion.ActionActivity += (name, argsJson, started) =>
                Dispatcher.Invoke(() => island.SetActionActivity(name, started, argsJson));

            // Every surfaced failure also shows the Mote's transient ERROR beat (red shudder + the message).
            _companion.FeedbackReceived += msg =>
                Dispatcher.Invoke(() => island.ShowErrorPeek(msg));

            _companion.TranscriptConfirmed +=
                () => Dispatcher.Invoke(() => island.OnTranscriptConfirmed());

            // present_options → render the island options card; null clears it (a new turn started).
            _companion.OptionsReady += payload =>
                Dispatcher.Invoke(() => island.ShowOptions(payload));

            // Tap-to-stop on the Speaking pill interrupts the spoken reply.
            island.StopSpeakingRequested += () => _companion.StopSpeaking();

            // Tapping a choice on the options card runs a turn as if the user had spoken that pick.
            island.OptionChosen += label => _ = _companion.SubmitChoiceAsync(label);
        }

        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hotkey.Register(this);
        _hotkey.PushToTalkPressed  += () => _ = _companion.OnPushToTalkPressed();
        _hotkey.PushToTalkReleased += () => _ = _companion.OnPushToTalkReleased();
        // Dictate Anywhere: a second hold-hotkey that types cleaned speech into the focused app.
        _hotkey.DictationPressed  += () => _ = _companion.OnDictationPressedAsync();
        _hotkey.DictationReleased += () => _ = _companion.OnDictationReleasedAsync();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _hotkey.Dispose();
    }
}
