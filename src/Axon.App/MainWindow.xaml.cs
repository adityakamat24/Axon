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

    /// <summary>W1: opens the Command Center (App assigns its ShowCommandCenter). Invoked by the CC hotkey.</summary>
    public Action? OpenCommandCenter;

    public MainWindow(AppSettings settings, CompanionManager companion, OverlayWindow overlay, IslandWindow? island)
    {
        InitializeComponent();

        _companion = companion;
        _overlay = overlay;
        _island = island;
        _hotkey = new HotkeyService(settings.HotkeyModifiers, settings.HotkeyVirtualKey,
            settings.EnableDictation ? settings.DictationHotkeyModifiers : 0,
            settings.EnableDictation ? settings.DictationHotkeyVirtualKey : 0,
            // Computer-use abort hotkey only when the surface is enabled (no point registering it otherwise).
            settings.EnableComputerUse ? settings.ComputerUseKillHotkeyModifiers : 0,
            settings.EnableComputerUse ? settings.ComputerUseKillHotkeyVirtualKey : 0,
            // W1: Command Center hotkey.
            settings.EnableCommandCenterHotkey ? settings.CommandCenterHotkeyModifiers : 0,
            settings.EnableCommandCenterHotkey ? settings.CommandCenterHotkeyVirtualKey : 0);

        // The tier-5 vision target preview is overlay-only (the dot flies to the grounded point before the
        // confirm dialog) — the overlay stays hidden otherwise, so summon it just for the flight.
        _companion.PointReceived += (x, y, label) =>
            Dispatcher.Invoke(() => { _overlay.Show(); _overlay.ShowTargetAt(x, y, label); });

        // Wire companion events to the overlay ONLY when the island failed to construct: the island is the
        // primary surface, and duplicating state/feedback near the cursor was distracting (the owner asked for
        // the cursor dot and its toast bubble to go — 2026-06-09). With no island, the overlay remains the
        // fallback so the agent is never faceless.
        if (island is null)
        {
            _companion.StateChanged += (state, _) =>
                Dispatcher.Invoke(() => _overlay.SetState(state));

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
        }

        // Wire companion events to the island ALONGSIDE the overlay — the island is the primary state/output
        // surface. Only when the island actually constructed (it is optional; the overlay above is the fallback).
        // Every island entry point self-marshals, but we mirror the overlay's Dispatcher pattern.
        // AudioLevelChanged is high-frequency (~50/s), so it goes through BeginInvoke to avoid blocking.
        if (island is not null)
        {
            _companion.StateChanged += (state, gen) =>
                Dispatcher.Invoke(() => island.SetState(state, gen));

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

            // Tap-to-cancel on the Thinking pill aborts an in-flight turn (model reasoning / a slow tool) so a
            // long multi-round turn is never uninterruptible — mirrors the hotkey Processing barge-in.
            island.CancelRequested += () => _companion.CancelTurn();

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
        // W1: Command Center hotkey -> open (App wired OpenCommandCenter to ShowCommandCenter).
        _hotkey.CommandCenterPressed += () => Dispatcher.Invoke(() => OpenCommandCenter?.Invoke());
        // Computer-use kill switch: a momentary press aborts any running UIA actuation sequence at once.
        _hotkey.KillSwitchPressed += () =>
        {
            Axon.Core.ComputerUseKillSwitch.Instance.Trip();
            // C3c: an abort also revokes every session-granted computer-use trust pairing, not just the
            // in-flight action — a runaway or wrong-looking sequence shouldn't keep sailing through on a
            // grant that predates it going wrong.
            Axon.Core.SessionTrust.Instance.Clear();
            Axon.Core.Logger.Log("[ComputerUse] KILL SWITCH pressed — aborting any in-flight UIA action and clearing session trust");
        };
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _hotkey.Dispose();
    }
}
