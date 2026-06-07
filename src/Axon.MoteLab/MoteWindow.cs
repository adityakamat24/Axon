using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;

namespace Axon.MoteLab;

/// <summary>
/// The live animated Mote bench: a 60fps SkiaSharp surface driven by a <see cref="MoteController"/>, so pressing
/// 1-8 (or Space to cycle) ANIMATES from the current state into the next — anticipation, overshoot, eyes + accents
/// cross-fading — on top of the per-state idle life (breathing, blink, curious darting, excited pops). Nothing
/// here is wired into the real Dynamic Island; it's the tuning bench.
/// </summary>
public sealed class MoteWindow : Window
{
    private readonly SKElement _sk = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly MoteController _mote = new();
    private double _blinkStart = -10;
    private double _nextBlink = 2.0;

    public MoteWindow()
    {
        Title = "Axon Mote — live (1-8 states · Space cycles · transitions animate)";
        Width = 540;
        Height = 600;
        Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x0A, 0x0F));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = _sk;

        _sk.PaintSurface += OnPaint;
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) => _sk.InvalidateVisual();
        timer.Start();
        KeyDown += OnKey;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        const int count = 12; // MoteState members
        MoteState? next = e.Key switch
        {
            Key.D1 => MoteState.Idle,
            Key.D2 => MoteState.Listening,
            Key.D3 => MoteState.Thinking,
            Key.D4 => MoteState.Acting,
            Key.D5 => MoteState.Speaking,
            Key.D6 => MoteState.Done,
            Key.D7 => MoteState.NowPlaying,
            Key.D8 => MoteState.Confirm,
            Key.D9 => MoteState.Error,
            Key.D0 => MoteState.Privacy,
            Key.F => MoteState.Focus,
            Key.W => MoteState.WritingSkill,
            Key.Space => (MoteState)(((int)_mote.State + 1) % count),
            _ => null,
        };
        if (next is { } v) _mote.SetState(v, _clock.Elapsed.TotalSeconds);
    }

    private void OnPaint(object? sender, SKPaintSurfaceEventArgs e)
    {
        double t = _clock.Elapsed.TotalSeconds;
        SKCanvas canvas = e.Surface.Canvas;
        SKImageInfo info = e.Info;
        canvas.Clear(new SKColor(0x0A, 0x0A, 0x0F));

        var cell = new SKRect(0, 0, info.Width, info.Height - 44);
        StillRenderer.PaintBackdrop(canvas, cell, _mote.State);

        if (t > _nextBlink)
        {
            _blinkStart = t;
            _nextBlink = t + 2.6 + (t * 0.37 % 1.6);
        }
        float blink = BlinkCurve(t - _blinkStart);
        float audio = _mote.State == MoteState.Listening ? 0.35f + 0.45f * (float)Math.Abs(Math.Sin(t * 2.3)) : 0f;

        _mote.Render(canvas, cell, t, blink, audio);

        DrawHud(canvas, info);
    }

    private static float BlinkCurve(double dt)
    {
        const double dur = 0.16;
        if (dt < 0 || dt > dur) return 1f;
        return (float)(1.0 - Math.Sin(dt / dur * Math.PI));
    }

    private void DrawHud(SKCanvas c, SKImageInfo info)
    {
        using var p = new SKPaint
        {
            IsAntialias = true, Color = new SKColor(0x8A, 0x8A, 0x9A), TextSize = 14,
            TextAlign = SKTextAlign.Center, Typeface = SKTypeface.FromFamilyName("Segoe UI"),
        };
        c.DrawText($"{_mote.State.ToString().ToUpperInvariant()}   ·   1-9 / 0 / F switch · Space cycle",
            info.Width / 2f, info.Height - 16, p);
    }
}
