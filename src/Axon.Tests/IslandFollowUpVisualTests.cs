using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// DETERMINISTIC repro for the owner's "no listening visual on follow-up" bug: drives a REAL rendered
/// <see cref="IslandWindow"/> through the EXACT event sequence the live log shows for a hands-free follow-up —
/// ReplyReady→Speaking, TTS ends → Idle, and ~2 ms later the wake session re-presses → Listening — then OBSERVES
/// the visual state instead of reasoning about it. The previous "fix" (defer the idle collapse by one
/// Background-priority dispatcher tick) was reasoned, not observed, and didn't land: the two state changes arrive
/// as separate Dispatcher.Invoke calls 2 ms apart, so the dispatcher drains to idle (and the deferred collapse
/// runs) inside the gap. These tests pin the contract: after the hand-off, the Listening waveform pill must be
/// visible and opaque — including LATER, when stray Completed handlers / watchdogs could stomp it.
///
/// <para>B4 item 3 — flake containment: these tests assert real WPF animation timings (pumping the live
/// Dispatcher for hand-tuned millisecond windows and checking opacity/width mid-flight). Under full-suite CPU
/// contention those windows can slip, flaking the assertions even though the assertions themselves are correct
/// (verified by reading the failing assertions first — they are all wall-clock "pump N ms then sample the
/// render" checks, not logic bugs; every failure re-ran green standalone). <see cref="IslandVisualTimingCollection"/>
/// puts this class in its own non-parallelized xUnit collection so it stops sharing CPU with the rest of the
/// suite's parallel worker threads — the cheapest sound fix, with no change to any assertion.</para>
/// </summary>
[Collection(IslandVisualTimingCollection.Name)]
public sealed class IslandFollowUpVisualTests
{
    /// <summary>Pumps the WPF dispatcher (all priorities, real rendering) for the given wall-clock time.</summary>
    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = duration };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    /// <summary>Runs <paramref name="body"/> on an STA thread (WPF windows demand one) and rethrows its failure.</summary>
    private static void RunSta(Action body)
    {
        // These tests show a REAL island window on the live desktop, and the island's hover watch reads the REAL
        // cursor. A mouse parked in the top-center notch band (it happens — that's where the island lives) makes
        // the Peek/now-playing hover modes assert themselves and every "the pill melted away" check flake. Park
        // the cursor in the bottom-left corner for the run, then put it back where the user left it.
        Axon.Core.Win32.GetCursorPos(out var saved);
        SetCursorPos(2, 32000); // the OS clamps to the screen's bottom edge — far from the notch band
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
            finally
            {
                // Let any pending dispatcher work die with the thread.
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        bool finished = thread.Join(TimeSpan.FromSeconds(60));
        SetCursorPos(saved.X, saved.Y);
        Assert.True(finished, "island repro thread hung");
        if (failure is not null) throw failure;
    }

    private static void AssertListeningVisible(IslandWindow island, string when)
    {
        Assert.True(island.Pill.Visibility == Visibility.Visible,
            $"{when}: Pill.Visibility={island.Pill.Visibility} (expected Visible)");
        Assert.True(island.Pill.Opacity >= 0.85,
            $"{when}: Pill.Opacity={island.Pill.Opacity:0.###} (expected ≥0.85 — the pill faded out)");
        Assert.True(island.ListeningPanel.Visibility == Visibility.Visible,
            $"{when}: ListeningPanel.Visibility={island.ListeningPanel.Visibility} (expected Visible)");
        Assert.True(island.ListeningPanel.Opacity >= 0.85,
            $"{when}: ListeningPanel.Opacity={island.ListeningPanel.Opacity:0.###} (expected ≥0.85)");
        Assert.True(island.Pill.ActualWidth >= 60,
            $"{when}: Pill.ActualWidth={island.Pill.ActualWidth:0.#} (expected ≥60 — stuck at/near the 44px seed)");
    }

    /// <summary>
    /// The real follow-up timing: Speaking → Idle, the dispatcher drains (the deferred collapse fires), and the
    /// Listening press arrives a couple of milliseconds later — the exact interleaving from the owner's log
    /// (19:04:54.792 Idle → .794 Listening). The waveform must be visible both right after the expand settles AND
    /// one collapse-duration later (a replaced collapse's Completed handler must not stomp it).
    /// </summary>
    [Theory]
    [InlineData(16)]   // ~one timer tick: collapse just started when Listening lands (the logged 2 ms case)
    [InlineData(120)]  // mid-collapse: the melt is half-way through when Listening lands
    public void FollowUp_SpeakingToIdleToListening_ShowsTheListeningWaveform(int gapMs)
    {
        RunSta(() =>
        {
            var island = new IslandWindow();
            island.HoverProbeForTests = () => false; // the live mouse must never flake these asserts
            try
            {
                island.Show();
                Pump(TimeSpan.FromMilliseconds(150));

                // ReplyReady → ShowReply enters Speaking; StateChanged(Speaking) follows (no-op re-fit).
                island.ShowReply("Sure — it's about thirty-three degrees and partly cloudy right now.");
                island.SetState(AppState.Speaking);
                Pump(TimeSpan.FromMilliseconds(400));

                // TTS finished: the wake session returns to Idle, then re-presses ~2 ms later (follow-up window).
                island.SetState(AppState.Idle);
                Pump(TimeSpan.FromMilliseconds(gapMs));
                island.SetState(AppState.Listening);

                // Let the expand/cross-fade land, then verify the waveform actually shows.
                Pump(TimeSpan.FromMilliseconds(700));
                AssertListeningVisible(island, $"700ms after Listening (gap {gapMs}ms)");

                // And verify nothing delayed (Completed handlers, watchdogs, the deferred collapse) kills it later.
                Pump(TimeSpan.FromMilliseconds(600));
                AssertListeningVisible(island, $"1.3s after Listening (gap {gapMs}ms)");
            }
            finally
            {
                island.Close();
            }
        });
    }

    /// <summary>
    /// The LIVE-CAUGHT bug (axon.log 19:35:52→57): expanding into Listening from the FULLY-MELTED seed (the
    /// collapse animation completed long ago — opacity held at 0.0, pill Collapsed) left the pill at 0.29
    /// opacity after FIVE seconds, while the width animation from the very same ExpandPill call completed
    /// normally. The pill is a ghost — the owner's "no listening visual". This pins the contract from that
    /// exact precondition and samples the opacity timeline the way the live instrumentation did.
    /// </summary>
    [Fact]
    public void Listening_FromFullyMeltedSeed_BecomesOpaque()
    {
        RunSta(() =>
        {
            var island = new IslandWindow();
            island.HoverProbeForTests = () => false; // the live mouse must never flake these asserts
            try
            {
                island.Show();
                Pump(TimeSpan.FromMilliseconds(150));

                // A hover-peek style appearance, then a COMPLETED melt — the live precondition
                // (pill=Collapsed@0.00 w=0 at the moment the hotkey pressed). Speaking→Idle now shows the
                // ~2s "Task complete" peek first, so pump well past it before expecting the melt.
                island.SetState(AppState.Speaking);
                Pump(TimeSpan.FromMilliseconds(400));
                island.SetState(AppState.Idle);
                Pump(TimeSpan.FromMilliseconds(4000)); // done peek + melt + fill fully done
                Assert.True(island.Pill.Visibility == Visibility.Collapsed || island.Pill.Opacity <= 0.05,
                    $"precondition not reached: pill={island.Pill.Visibility}@{island.Pill.Opacity:0.###}");

                island.SetState(AppState.Listening);

                Pump(TimeSpan.FromMilliseconds(700)); // ExpandDur is 240ms — by 700ms it must be fully opaque
                AssertListeningVisible(island, "700ms after Listening-from-seed");

                Pump(TimeSpan.FromMilliseconds(4300)); // the live sample point: ~5s in
                AssertListeningVisible(island, "5s after Listening-from-seed");
            }
            finally
            {
                island.Close();
            }
        });
    }

    /// <summary>
    /// The ACTUAL owner bug, ground-truthed from axon.log (14:40:00 follow-up: pill + panel visible, but
    /// bars=5-7px with lvl≈0.000): the Listening waveform must be clearly VISIBLE and ANIMATED even with no mic
    /// audio, so the silent follow-up window reads as "listening" rather than a flat line. Asserts the bars reach
    /// a legible height and actually move over time, driven purely by the idle breathing animation (audio=0).
    /// </summary>
    [Fact]
    public void ListeningWaveform_IsVisiblyAnimated_WithNoAudio()
    {
        RunSta(() =>
        {
            var island = new IslandWindow();
            island.HoverProbeForTests = () => false; // the live mouse must never flake these asserts
            try
            {
                island.Show();
                Pump(TimeSpan.FromMilliseconds(150));

                island.SetState(AppState.Listening); // no SetAudioLevel → pure idle breathing
                Pump(TimeSpan.FromMilliseconds(400));

                double[] Sample() => new[]
                {
                    island.WBar0.Height, island.WBar1.Height, island.WBar2.Height, island.WBar3.Height,
                    island.WBar4.Height, island.WBar5.Height, island.WBar6.Height,
                };

                // Peak the waveform across ~1s of frames: the moving wave must, at some instant, reach a clearly
                // visible height (old idle maxed at ~7px in a 22px pill — invisible; the fix swings well past that).
                double peak = 0;
                var snapshots = new List<double[]>();
                for (int i = 0; i < 8; i++)
                {
                    Pump(TimeSpan.FromMilliseconds(130));
                    var s = Sample();
                    snapshots.Add(s);
                    peak = Math.Max(peak, s.Max());
                }

                Assert.True(peak >= 12.0, $"idle waveform peaked at only {peak:0.#}px — too flat to read as listening");

                // And it must be MOVING (a frozen tall bar would also be wrong): the center bar's height varies.
                double centerMin = snapshots.Min(s => s[3]), centerMax = snapshots.Max(s => s[3]);
                Assert.True(centerMax - centerMin >= 3.0,
                    $"center bar barely moved ({centerMin:0.#}→{centerMax:0.#}px) — the waveform looks static");
            }
            finally
            {
                island.Close();
            }
        });
    }

    /// <summary>
    /// The owner's "lost the island shape" screenshot: a LONG reply + the Mote slot once summed past the
    /// 560px host window, so the pill rendered as a full-width square strip (sides clipped flat). The slot
    /// must be reserved INSIDE the width cap — the pill never exceeds MaxPillWidth (520), keeping the
    /// rounded island silhouette visible at every reply length.
    /// </summary>
    [Fact]
    public void LongReply_PillNeverExceedsTheIslandCap()
    {
        RunSta(() =>
        {
            var island = new IslandWindow(enableMote: true); // the Mote slot is part of the regression
            island.HoverProbeForTests = () => false;
            try
            {
                island.Show();
                Pump(TimeSpan.FromMilliseconds(150));

                island.ShowReply(
                    "I could not find that installer in your Downloads folder, so I also checked your Desktop " +
                    "and the shared drive — no luck there either. Can you double-check the file name for me, " +
                    "or let me know if it lives somewhere else entirely?");
                island.SetState(AppState.Speaking);
                Pump(TimeSpan.FromMilliseconds(700)); // expand fully settles (ExpandDur is 240ms)

                Assert.True(island.Pill.ActualWidth <= 520.5,
                    $"pill grew to {island.Pill.ActualWidth:0.#}px — wider than MaxPillWidth (520); the island " +
                    "shape clips flat against the 560px window");

                // And the reply row must FIT its content cell (pill minus the Mote slot): a horizontal
                // StackPanel measures children unconstrained, so an oversized fixed wrap width made the
                // centered text bleed out the pill's LEFT edge under the creature ("cut on the left").
                double contentCell = island.Pill.ActualWidth - 66; // MoteSlotWidth
                Assert.True(island.SpeakingPanel.ActualWidth <= contentCell + 0.5,
                    $"reply row is {island.SpeakingPanel.ActualWidth:0.#}px but its cell is only " +
                    $"{contentCell:0.#}px — the text bleeds out of the pill on the left");
            }
            finally
            {
                island.Close();
            }
        });
    }

    /// <summary>
    /// THE vanish bug, pinned to the monotonic-gen drop-guard (IslandWindow.SetState): a barge-in/follow-up
    /// cancels the prior turn, but that turn's deferred "→ Idle" is marshalled across threads and can land
    /// AFTER the new Listening already rendered — melting the live pill to a dark seed while the mic is hot
    /// ("the island is dark, no blue waveform"). The companion stamps every transition with a monotonic gen;
    /// a SetState whose gen is older than the last one applied must be DROPPED. This test had no coverage
    /// before (every other test calls SetState with the default gen:0, which bypasses the guard) — that gap
    /// is exactly why the fix shipped unverified. It also asserts the guard does NOT over-drop: a genuinely
    /// NEWER Idle still melts the pill.
    /// </summary>
    [Fact]
    public void SupersededIdle_IsDropped_AndDoesNotMeltTheLiveListeningPill()
    {
        RunSta(() =>
        {
            var island = new IslandWindow();
            island.HoverProbeForTests = () => false; // the live mouse must never flake these asserts
            try
            {
                island.Show();
                Pump(TimeSpan.FromMilliseconds(150));

                // Follow-up Listening lands with the newest gen (10) and renders.
                island.SetState(AppState.Listening, gen: 10);
                Pump(TimeSpan.FromMilliseconds(700));
                AssertListeningVisible(island, "after Listening(gen 10)");

                // The prior turn's SUPERSEDED "→ Idle" (older gen 9) arrives late. It must be dropped, so the
                // live Listening pill is NOT melted. Pump well past the collapse defer + animation to be sure.
                island.SetState(AppState.Idle, gen: 9);
                Pump(TimeSpan.FromMilliseconds(700));
                AssertListeningVisible(island, "after a stale Idle(gen 9) — guard must drop it");

                // Sanity: the guard only drops OLDER gens. A genuinely newer Idle (gen 11) must still melt.
                island.SetState(AppState.Idle, gen: 11);
                Pump(TimeSpan.FromMilliseconds(1600)); // collapse defer (1 tick) + fade fully done
                Assert.True(island.Pill.Visibility == Visibility.Collapsed || island.Pill.Opacity <= 0.05,
                    $"a newer Idle(gen 11) should have melted the pill, but it is " +
                    $"{island.Pill.Visibility}@{island.Pill.Opacity:0.###} — the guard is over-dropping");
            }
            finally
            {
                island.Close();
            }
        });
    }

    /// <summary>
    /// A genuine return to idle (no follow-up) shows the ~2s "Task complete" DONE peek first (the design
    /// sheet's settle beat), and must STILL melt the pill away after it expires — the celebration must not
    /// break the collapse.
    /// </summary>
    [Fact]
    public void GenuineIdle_ShowsDonePeek_ThenCollapsesToSeed()
    {
        RunSta(() =>
        {
            var island = new IslandWindow();
            island.HoverProbeForTests = () => false; // the live mouse must never flake these asserts
            try
            {
                island.Show();
                Pump(TimeSpan.FromMilliseconds(150));

                island.ShowReply("Done.");
                island.SetState(AppState.Speaking);
                Pump(TimeSpan.FromMilliseconds(400));

                island.SetState(AppState.Idle);
                Pump(TimeSpan.FromMilliseconds(700)); // mid-peek: the "Task complete" line is on screen
                Assert.True(island.Pill.Visibility == Visibility.Visible && island.Pill.Opacity >= 0.85,
                    $"done peek not showing: pill={island.Pill.Visibility}@{island.Pill.Opacity:0.###}");
                Assert.Equal(Visibility.Visible, island.DonePanel.Visibility);

                Pump(TimeSpan.FromMilliseconds(3300)); // peek expires + collapse animation fully done

                Assert.True(island.Pill.Visibility == Visibility.Collapsed || island.Pill.Opacity <= 0.05,
                    $"idle pill still showing: Visibility={island.Pill.Visibility}, Opacity={island.Pill.Opacity:0.###}");
            }
            finally
            {
                island.Close();
            }
        });
    }
}

/// <summary>
/// Marker collection for <see cref="IslandFollowUpVisualTests"/> (B4 item 3): <c>DisableParallelization</c> keeps
/// these real-Dispatcher, real-timing WPF tests from running concurrently with the rest of the suite's parallel
/// collections, so they stop competing for CPU under full-suite load — the known flake class (verified by reading
/// the failing assertions first: they are all wall-clock "pump N ms then sample the render" checks, not logic
/// bugs; every failure re-ran green standalone). No assertion in <see cref="IslandFollowUpVisualTests"/> changed.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class IslandVisualTimingCollection
{
    public const string Name = "Island visual timing (sequential)";
}
