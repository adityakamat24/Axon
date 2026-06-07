using SkiaSharp;

namespace Axon.MoteLab;

/// <summary>
/// Drives the Mote's state with ANIMATED transitions. Holds the current + previous state and the moment of the
/// switch; each frame it hands <see cref="MoteRenderer.DrawBlended"/> a 0..1 progress so the Mote eases (with an
/// overshoot + a mid-move squash) from the old state's pose/accents into the new one's, rather than cutting. This
/// is the exact object the real Dynamic Island will use later — it just needs the app state fed into SetState.
/// </summary>
public sealed class MoteController
{
    private const double TransitionSeconds = 0.5;

    private MoteState _from = MoteState.Idle;
    private MoteState _to = MoteState.Idle;
    private double _switchAt = -100;

    public MoteState State => _to;

    public void SetState(MoteState state, double now)
    {
        if (state == _to) return;
        // If a transition is still mid-flight, start the new one from where we are (snappy, no popping).
        _from = _to;
        _to = state;
        _switchAt = now;
    }

    public void Render(SKCanvas canvas, SKRect cell, double now, float blink, float audio, bool accents = true, bool? badges = null)
    {
        float p = (float)Math.Clamp((now - _switchAt) / TransitionSeconds, 0, 1);
        MoteRenderer.DrawBlended(canvas, cell, _from, _to, p, now, blink, audio, accents, badges);
    }
}
