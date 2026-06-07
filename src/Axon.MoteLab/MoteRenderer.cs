using SkiaSharp;

namespace Axon.MoteLab;

public enum MoteState { Idle, Listening, Thinking, Acting, Speaking, Done, NowPlaying, Confirm, Error, Privacy, Focus, WritingSkill }

/// <summary>
/// Expressive SkiaSharp renderer for the Axon Mote. Personality is carried by the EYES (shape + size + gaze +
/// a quizzical asymmetric squint for curiosity, pops + sparkle for excitement) and the BODY POSE (squash/stretch,
/// lean, head-tilt, peer, hop), computed per-state in <see cref="ComputePose"/>. <see cref="DrawBlended"/> renders
/// a smooth, overshooting transition between two states (anticipate → engage → settle) by interpolating the poses
/// and cross-fading each state's accents/badges, so going from one state to another is animated, not a cut.
/// Silhouette is isolated in <see cref="BuildSilhouette"/> as the SVG swap point.
/// </summary>
public static class MoteRenderer
{
    private static readonly SKColor Violet  = new(0x8B, 0x7C, 0xFF);
    private static readonly SKColor IdleRim  = new(0xEF, 0xEF, 0xF8);
    private static readonly SKColor BodyTop  = new(0x26, 0x26, 0x36);
    private static readonly SKColor BodyBot  = new(0x0B, 0x0B, 0x14);
    private static readonly SKColor ErrorRed = new(0xFF, 0x5A, 0x52);
    private static readonly SKColor EyeWhite = new(0xF7, 0xF8, 0xFF);

    // The design sheet's RESTRAINED palette: the Mote is white-silver at rest and VIOLET in every active
    // state; colour is reserved for meaning — red only for error, the green ✓ disc for done. States are told
    // apart by their ACCENTS (waveform / dots / motion lines / code matrix / orbit / badges) and body
    // language, exactly like the sheet — never by a rainbow of body hues.
    private static readonly SKColor DoneGreen = new(0x35, 0xC7, 0x6A); // the ✓ disc (sheet's green circle)

    private struct Pose
    {
        public float OffsetX, OffsetY, ScaleX, ScaleY, RotateDeg;
        public float EyeSmile;   // 0 = open capsule, 1 = happy upward arc
        public float EyeWide;    // size multiplier (attentive/excited > 1)
        public float EyeNarrow;  // 0..1 lid lowering (focus/worry)
        public float EyeAsym;    // extra narrowing on ONE eye — a quizzical, curious squint
        public float GazeX, GazeY;
        public bool Sparkle;
    }

    public static SKColor AccentOf(MoteState s) => s switch
    {
        MoteState.Error => ErrorRed,                 // colour reserved for meaning: red = something's off
        MoteState.Idle or MoteState.Privacy => IdleRim, // calm silver-white at rest / minimal by choice
        _ => Violet,                                  // every active state wears the brand violet (the sheet)
    };
    private static bool IsActive(MoteState s) => s is not (MoteState.Idle or MoteState.Privacy);
    private static float DimOf(MoteState s) => s == MoteState.Privacy ? 0.5f : 1f;

    /// <summary>Single-state render (no transition).</summary>
    public static void Draw(SKCanvas canvas, SKRect cell, MoteState state, double time, float blink = 1f, float audio = 0f, bool accents = true, bool? badges = null)
        => DrawBlended(canvas, cell, state, state, 1f, time, blink, audio, accents, badges);

    /// <summary>
    /// Renders state <paramref name="to"/> blended from <paramref name="from"/> by <paramref name="p"/> (0..1):
    /// poses interpolate with an overshooting back-ease (the "engage/settle" snap), a squash bump mid-move gives
    /// the squishy "anticipate", the rim colour lerps, and each state's accents/badges cross-fade. At p==1 it's a
    /// plain single-state render.
    /// <para><paramref name="accents"/> gates the wide DECORATIONS (waveform / motion lines / orbit / thinking
    /// dots) that need margin around the creature; <paramref name="badges"/> gates the compact corner BADGES
    /// (✓ / ! / ?) that fit at any size. <c>badges</c> defaults to following <c>accents</c>; the island renders
    /// with accents OFF (its panels show waveform/dots already; at 34px they'd clip) but badges ON.</para>
    /// </summary>
    public static void DrawBlended(SKCanvas canvas, SKRect cell, MoteState from, MoteState to, float p,
                                   double time, float blink = 1f, float audio = 0f, bool accents = true, bool? badges = null)
    {
        bool showBadges = badges ?? accents;
        float side = Math.Min(cell.Width, cell.Height) * 0.60f;
        float cx = cell.MidX, cy = cell.MidY + cell.Height * 0.015f;
        var box = new SKRect(cx - side / 2f, cy - side / 2f, cx + side / 2f, cy + side / 2f);

        Pose pa = ComputePose(from, time, box);
        Pose pb = ComputePose(to, time, box);
        float w = EaseOutBack(p);                  // overshoot → lively snap into the new pose
        Pose pose = Lerp(pa, pb, w);
        if (p < 1f)                                // squishy "anticipate" bump while moving between states
        {
            float sq = Bump(p) * 0.12f;
            pose.ScaleX += sq;
            pose.ScaleY -= sq;
        }
        if (audio > 0f)                            // live mic level puffs the whole body — visibly "hearing you"
        {
            float pulse = Math.Clamp(audio, 0f, 1f) * 0.06f;
            pose.ScaleX += pulse;
            pose.ScaleY += pulse;
        }

        SKColor accent = LerpColor(AccentOf(from), AccentOf(to), p);
        float glow = L(IsActive(from) ? 1f : 0.55f, IsActive(to) ? 1f : 0.55f, p);
        float dim = L(DimOf(from), DimOf(to), p);

        // Behind-body accents, cross-faded. (Skipped in creature-only mode — the island's own panels show these.)
        if (accents)
        {
            WithAlpha(canvas, 1f - p, () => DrawBehindAccents(canvas, box, from, time, audio));
            WithAlpha(canvas, p, () => DrawBehindAccents(canvas, box, to, time, audio));
        }

        canvas.Save();
        canvas.Translate(pose.OffsetX, pose.OffsetY);
        if (pose.RotateDeg != 0) canvas.RotateDegrees(pose.RotateDeg, cx, cy);
        canvas.Scale(pose.ScaleX, pose.ScaleY, cx, cy);

        bool active = IsActive(p < 0.5f ? from : to);
        using SKPath body = BuildSilhouette(box, time, active ? 0.016f : 0.011f);
        DrawAmbientGlow(canvas, body, accent, glow);
        DrawBody(canvas, body, accent);
        DrawRimLight(canvas, body, accent, dim);
        DrawEyes(canvas, box, blink, dim, pose);
        canvas.Restore();

        // Wide front decorations (thinking dots) follow the accents gate; compact corner badges have their own.
        if (accents)
        {
            WithAlpha(canvas, 1f - p, () => DrawFrontAccents(canvas, box, from, time));
            WithAlpha(canvas, p, () => DrawFrontAccents(canvas, box, to, time));
        }
        if (showBadges)
        {
            WithAlpha(canvas, 1f - p, () => DrawFrontBadges(canvas, box, from));
            WithAlpha(canvas, p, () => DrawFrontBadges(canvas, box, to));
        }
    }

    private static void DrawBehindAccents(SKCanvas c, SKRect box, MoteState s, double t, float audio)
    {
        if (s == MoteState.Acting) DrawMotionLines(c, box, AccentOf(s), t);
        if (s == MoteState.Listening) DrawWaveform(c, box, AccentOf(s), t, audio);
        if (s == MoteState.Focus) DrawOrbit(c, box, AccentOf(s), t);
        if (s == MoteState.WritingSkill) DrawCodeMatrix(c, box, AccentOf(s), t);
    }

    private static void DrawFrontAccents(SKCanvas c, SKRect box, MoteState s, double t)
    {
        if (s == MoteState.Thinking) DrawThinkingDots(c, box, AccentOf(s), t);
    }

    private static void DrawFrontBadges(SKCanvas c, SKRect box, MoteState s)
    {
        if (s == MoteState.Done) DrawCheckBadge(c, box, DoneGreen);
        if (s == MoteState.Error) DrawErrorBadge(c, box, ErrorRed);
        if (s == MoteState.Confirm) DrawQueryBadge(c, box, Violet); // the sheet's violet ? hexagon
    }

    private static float Bump(double p) => (float)Math.Sin(Math.Clamp(p, 0, 1) * Math.PI);
    private static float L(float a, float b, float w) => a + (b - a) * w;

    private static float EaseOutBack(float x)
    {
        if (x >= 1f) return 1f;
        const float c1 = 1.70158f, c3 = c1 + 1f;
        float q = x - 1f;
        return 1f + c3 * q * q * q + c1 * q * q;
    }

    /// <summary>Saccade-like gaze: holds, then quickly darts to a new pseudo-random target — reads as curiosity.</summary>
    private static float Saccade(double t, double rate, int seed)
    {
        double phase = t * rate;
        int i = (int)Math.Floor(phase);
        float frac = (float)(phase - i);
        float Target(int n) => (float)Math.Sin(n * 12.9898 + seed * 7.13) * 0.5f;
        float prev = Target(i - 1), cur = Target(i);
        float k = Math.Min(frac / 0.22f, 1f);       // snap to the new target in the first ~22% of each hold
        float e = k * k * (3f - 2f * k);
        return prev + (cur - prev) * e;
    }

    private static Pose ComputePose(MoteState state, double t, SKRect box)
    {
        float W = box.Width, H = box.Height;
        float bs = (float)Math.Sin(t * (Math.PI * 2 / 3.4));
        var p = new Pose { ScaleX = 1f, ScaleY = 1f, EyeWide = 1f, Sparkle = true };
        p.ScaleY = 1f + 0.050f * bs;
        p.ScaleX = 1f - 0.034f * bs;
        p.OffsetY = -bs * H * 0.014f;

        switch (state)
        {
            case MoteState.Idle:
            {
                p.GazeX = Saccade(t, 0.35, 1) * 0.035f;          // slow, idle curiosity
                double m = t % 12.0;
                if (m < 1.4)                                      // CURIOUS beat: tilt + peer + quizzical squint
                {
                    float k = Bump(m / 1.4);
                    p.RotateDeg += k * 7f;
                    p.OffsetY -= k * H * 0.022f;                  // lean in / peer
                    p.ScaleX += k * 0.02f; p.ScaleY += k * 0.02f;
                    p.EyeWide = 1f + k * 0.28f;
                    p.EyeAsym = k * 0.34f;                        // one eye squints — "hm?"
                    p.GazeX += k * 0.05f;
                }
                else if (m is > 6.0 and < 7.4)                    // EXCITED beat: pop + wiggle + a happy flash
                {
                    float k = Bump((m - 6.0) / 1.4);
                    p.EyeWide = 1f + k * 0.5f;                    // eyes pop wide
                    p.OffsetX += (float)Math.Sin(t * 30) * W * 0.012f * k; // wiggle
                    p.OffsetY -= k * H * 0.055f;                  // little bounce
                    p.ScaleY += k * 0.07f; p.ScaleX -= k * 0.05f;
                    p.EyeSmile = Math.Max(0f, (k - 0.5f) * 2f);   // resolves into a happy arc at the peak
                }
                break;
            }
            case MoteState.Listening:
            {
                p.ScaleX *= 1.03f; p.ScaleY *= 1.03f;
                p.OffsetY -= H * 0.022f;
                p.OffsetY += (float)Math.Sin(t * 6.0) * H * 0.014f;   // eager bob
                p.RotateDeg += (float)Math.Sin(t * 1.1) * 4f;          // curious head-tilt
                p.EyeWide = 1.36f;                                     // big, attentive, intrigued
                p.GazeX = Saccade(t, 0.8, 2) * 0.05f;                  // eyes dart toward what it hears
                p.GazeY = -0.04f;
                p.EyeAsym = 0.16f + 0.12f * (float)Math.Sin(t * 0.7);  // a flickering quizzical squint
                break;
            }
            case MoteState.Thinking:
            {
                p.OffsetX = (float)Math.Sin(t * 1.5) * W * 0.045f;
                p.RotateDeg = (float)Math.Sin(t * 1.5) * 7f;
                p.GazeY = -0.08f;
                p.GazeX = Saccade(t, 0.5, 3) * 0.05f;                  // eyes wander between thoughts
                p.EyeNarrow = 0.34f;
                break;
            }
            case MoteState.Acting:
            {
                p.RotateDeg = -7f + (float)Math.Sin(t * 10.0) * 2f;
                p.ScaleX *= 1.07f; p.ScaleY *= 0.94f;                  // stretched = in motion
                p.OffsetX = (float)Math.Sin(t * 9.0) * W * 0.018f + W * 0.02f;
                p.OffsetY += (float)Math.Sin(t * 12.0) * H * 0.006f;   // energetic micro-bounce
                p.EyeNarrow = 0.30f; p.GazeX = 0.06f;                  // determined, eyes forward
                break;
            }
            case MoteState.WritingSkill:
            {
                // The sheet's "building capability" beat: head down over the work, typing rhythm, the code
                // matrix raining beside it (DrawCodeMatrix). Concentrated, not frantic.
                p.OffsetY += (float)Math.Sin(t * 8.0) * H * 0.006f;     // typing micro-bob
                p.RotateDeg = 3.5f + (float)Math.Sin(t * 1.3) * 1.5f;  // tipped toward the matrix
                p.GazeX = 0.07f; p.GazeY = 0.05f;                       // eyes down-right, on the code
                p.EyeNarrow = 0.38f;                                    // focused squint
                double gl = t % 5.0;                                    // occasional glance up — "still with you"
                if (gl < 0.5) { float k = Bump(gl / 0.5); p.GazeY -= k * 0.09f; p.EyeNarrow -= k * 0.2f; }
                break;
            }
            case MoteState.Done:
            {
                double hp = (t % 1.25) / 1.25;                         // bigger, springier hop
                float ssx, ssy, yy;
                if (hp < 0.12)      { float k = (float)(hp / 0.12);        ssx = 1f + 0.20f * k; ssy = 1f - 0.22f * k; yy = 0f; }
                else if (hp < 0.50) { float k = (float)((hp - 0.12) / 0.38); ssx = 1.20f - 0.32f * k; ssy = 0.78f + 0.42f * k; yy = -Bump(k * 0.5) * 0.17f; }
                else if (hp < 0.78) { float k = (float)((hp - 0.50) / 0.28); ssx = 0.88f + 0.12f * k; ssy = 1.20f - 0.20f * k; yy = -(float)Math.Cos(k * Math.PI / 2) * 0.17f; }
                else if (hp < 0.90) { float k = (float)((hp - 0.78) / 0.12); ssx = 1f + 0.20f * k; ssy = 1f - 0.22f * k; yy = 0f; }
                else                { float k = (float)((hp - 0.90) / 0.10); ssx = 1.20f - 0.20f * k; ssy = 0.78f + 0.22f * k; yy = 0f; }
                p.ScaleX *= ssx; p.ScaleY *= ssy; p.OffsetY += yy * H;
                p.EyeWide = 1f + (hp < 0.22 ? Bump(hp / 0.22) * 0.45f : 0f); // eyes pop at launch...
                p.EyeSmile = 1f;                                            // ...then beam ◠ ◠
                break;
            }
            case MoteState.Speaking:
            {
                p.OffsetY += (float)Math.Sin(t * 7.0) * H * 0.010f;        // gentle talking bob
                float syl = (float)Math.Sin(t * 9.0);
                p.ScaleY += syl * 0.018f; p.ScaleX -= syl * 0.011f;        // syllable squash pulse
                p.GazeY = -0.02f; p.EyeWide = 1.06f;                       // warm, engaged with the user
                break;
            }
            case MoteState.NowPlaying:
            {
                p.OffsetX = (float)Math.Sin(t * 2.6) * W * 0.030f;         // groove sway
                p.RotateDeg = (float)Math.Sin(t * 2.6) * 5f;              // head bob/tilt with the sway
                p.OffsetY += (float)Math.Abs(Math.Sin(t * 5.2)) * H * 0.012f; // bounce to the beat
                p.EyeNarrow = 0.30f;                                       // relaxed, eyes chilled out
                p.GazeX = (float)Math.Sin(t * 1.3) * 0.02f;
                break;
            }
            case MoteState.Confirm:
            {
                p.OffsetY -= H * 0.012f;                                   // lean in, expectant
                p.RotateDeg = (float)Math.Sin(t * 1.0) * 3f;              // patient little tilt
                p.EyeWide = 1.18f; p.GazeY = -0.03f;                       // attentive, eyes on you
                break;
            }
            case MoteState.Error:
            {
                double sp = t % 2.2;
                float shake = sp < 0.6 ? (float)(Math.Sin(sp * 55.0) * Math.Exp(-sp * 3.0)) : 0f;
                p.OffsetX = shake * W * 0.05f;
                p.GazeX = Saccade(t, 1.2, 4) * 0.03f;                  // nervous darting
                p.EyeNarrow = 0.26f; p.GazeY = 0.045f; p.Sparkle = false;
                break;
            }
            case MoteState.Privacy:
            {
                p.EyeNarrow = 0.5f; p.Sparkle = false;
                break;
            }
            case MoteState.Focus:
            {
                p.ScaleY = 1f + 0.012f * bs; p.ScaleX = 1f - 0.010f * bs;
                p.EyeNarrow = 0.42f;
                break;
            }
        }
        return p;
    }

    private static Pose Lerp(Pose a, Pose b, float w) => new()
    {
        OffsetX = L(a.OffsetX, b.OffsetX, w), OffsetY = L(a.OffsetY, b.OffsetY, w),
        ScaleX = L(a.ScaleX, b.ScaleX, w), ScaleY = L(a.ScaleY, b.ScaleY, w),
        RotateDeg = L(a.RotateDeg, b.RotateDeg, w),
        EyeSmile = L(a.EyeSmile, b.EyeSmile, w), EyeWide = L(a.EyeWide, b.EyeWide, w),
        EyeNarrow = L(a.EyeNarrow, b.EyeNarrow, w), EyeAsym = L(a.EyeAsym, b.EyeAsym, w),
        GazeX = L(a.GazeX, b.GazeX, w), GazeY = L(a.GazeY, b.GazeY, w),
        Sparkle = (w < 0.5f ? a.Sparkle : b.Sparkle),
    };

    private static SKColor LerpColor(SKColor a, SKColor b, float t)
    {
        t = Math.Clamp(t, 0, 1);
        return new SKColor(
            (byte)(a.Red + (b.Red - a.Red) * t), (byte)(a.Green + (b.Green - a.Green) * t),
            (byte)(a.Blue + (b.Blue - a.Blue) * t), (byte)(a.Alpha + (b.Alpha - a.Alpha) * t));
    }

    private static void WithAlpha(SKCanvas c, float alpha, Action draw)
    {
        int a = (int)(255 * Math.Clamp(alpha, 0, 1));
        if (a <= 2) return;
        if (a >= 253) { draw(); return; }
        using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)a) };
        c.SaveLayer(lp);
        draw();
        c.Restore();
    }

    /// <summary>SVG SWAP POINT — replace the anchors with SKPath.ParseSvgPathData(svg) scaled to <paramref name="box"/>.</summary>
    public static SKPath BuildSilhouette(SKRect box, double time = 0, float wobble = 0f)
    {
        var center = new SKPoint(box.MidX, box.Top + box.Height * 0.55f);
        SKPoint P(float nx, float ny, int i)
        {
            var p = new SKPoint(box.Left + nx * box.Width, box.Top + ny * box.Height);
            if (wobble <= 0f) return p;
            float vx = p.X - center.X, vy = p.Y - center.Y;
            float len = (float)Math.Sqrt(vx * vx + vy * vy);
            if (len < 1e-3f) return p;
            float off = wobble * box.Width * (float)Math.Sin(time * 1.25 + i * 1.9);
            return new SKPoint(p.X + vx / len * off, p.Y + vy / len * off);
        }
        SKPoint[] a =
        {
            P(0.50f, 0.03f, 0), P(0.78f, 0.17f, 1), P(0.97f, 0.56f, 2), P(0.77f, 0.95f, 3),
            P(0.50f, 1.00f, 4), P(0.23f, 0.95f, 5), P(0.04f, 0.58f, 6), P(0.21f, 0.17f, 7),
        };
        return SmoothClosed(a);
    }

    private static SKPath SmoothClosed(SKPoint[] p)
    {
        var path = new SKPath();
        int n = p.Length;
        path.MoveTo(p[0]);
        for (int i = 0; i < n; i++)
        {
            SKPoint p0 = p[(i - 1 + n) % n], p1 = p[i], p2 = p[(i + 1) % n], p3 = p[(i + 2) % n];
            var c1 = new SKPoint(p1.X + (p2.X - p0.X) / 6f, p1.Y + (p2.Y - p0.Y) / 6f);
            var c2 = new SKPoint(p2.X - (p3.X - p1.X) / 6f, p2.Y - (p3.Y - p1.Y) / 6f);
            path.CubicTo(c1, c2, p2);
        }
        path.Close();
        return path;
    }

    private static void DrawAmbientGlow(SKCanvas c, SKPath body, SKColor accent, float strength)
    {
        var b = body.Bounds;
        using var glow = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Fill, Color = accent.WithAlpha((byte)(64 * strength)),
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, b.Width * 0.11f),
        };
        c.DrawPath(body, glow);
    }

    private static void DrawBody(SKCanvas c, SKPath body, SKColor accent)
    {
        var b = body.Bounds;
        // The body's top picks up a whisper of the state accent so the WHOLE creature shifts colour with state —
        // at island scale the silhouette would otherwise melt into the pill's black and pose changes go unseen.
        SKColor top = LerpColor(BodyTop, accent, 0.24f);
        using (var fill = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Fill,
            Shader = SKShader.CreateLinearGradient(new SKPoint(b.MidX, b.Top), new SKPoint(b.MidX, b.Bottom),
                new[] { top, BodyBot }, new[] { 0f, 1f }, SKShaderTileMode.Clamp),
        })
            c.DrawPath(body, fill);

        c.Save();
        c.ClipPath(body, antialias: true);
        using (var sheen = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateRadialGradient(new SKPoint(b.MidX, b.Top + b.Height * 0.18f), b.Width * 0.50f,
                new[] { accent.WithAlpha(52), SKColors.Transparent }, new[] { 0f, 1f }, SKShaderTileMode.Clamp),
        })
            c.DrawRect(b, sheen);
        c.Restore();
    }

    private static void DrawRimLight(SKCanvas c, SKPath body, SKColor color, float dim)
    {
        var b = body.Bounds;
        using var rim = SKShader.CreateLinearGradient(new SKPoint(b.Left, b.Top), new SKPoint(b.Right, b.Bottom),
            new[] { color.WithAlpha((byte)(255 * dim)), color.WithAlpha((byte)(165 * dim)), SKColors.Transparent },
            new[] { 0f, 0.28f, 0.66f }, SKShaderTileMode.Clamp);
        using (var bloom = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = b.Width * 0.040f, Shader = rim,
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, b.Width * 0.028f), BlendMode = SKBlendMode.Plus,
        })
            c.DrawPath(body, bloom);
        using (var line = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = b.Width * 0.011f, Shader = rim,
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, b.Width * 0.004f), BlendMode = SKBlendMode.Plus,
        })
            c.DrawPath(body, line);
    }

    private static void DrawEyes(SKCanvas c, SKRect box, float blink, float dim, Pose pose)
    {
        float wide = Math.Clamp(pose.EyeWide, 0.2f, 2.2f);
        float narrow = Math.Clamp(pose.EyeNarrow, 0f, 0.92f);
        float smile = Math.Clamp(pose.EyeSmile, 0f, 1f);
        float w = box.Width * 0.068f * wide;
        float bh = box.Height * 0.172f * wide * Math.Clamp(blink, 0.06f, 1f);
        float dx = box.Width * 0.090f;
        float ex = pose.GazeX * box.Width;
        float ey = box.Top + box.Height * 0.57f + pose.GazeY * box.Height;

        float happy = blink > 0.6f ? smile : 0f;
        float open = 1f - happy;

        for (int side = -1; side <= 1; side += 2)
        {
            float cxe = box.MidX + side * dx + ex;
            // Curiosity: squint ONE eye (the right) a little more than the other — the quizzical "hm?" look.
            float sideNarrow = Math.Clamp(narrow + (side > 0 ? pose.EyeAsym : 0f), 0f, 0.92f);
            float h = bh * (1f - sideNarrow);
            if (open > 0.01f) DrawEyeOpen(c, cxe, ey, w, h, dim * open, pose.Sparkle && blink > 0.6f);
            if (happy > 0.01f) DrawEyeHappy(c, cxe, ey, w * 1.35f, dim * happy);
        }
    }

    private static void DrawEyeOpen(SKCanvas c, float x, float y, float w, float h, float dim, bool sparkle)
    {
        var r = new SKRect(x - w / 2f, y - h / 2f, x + w / 2f, y + h / 2f);
        float rad = w / 2f;
        using (var glow = new SKPaint
        {
            IsAntialias = true, Color = EyeWhite.WithAlpha((byte)(140 * dim)),
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, w * 0.7f),
        })
            c.DrawRoundRect(r, rad, rad, glow);
        using (var fill = new SKPaint { IsAntialias = true, Color = EyeWhite.WithAlpha((byte)(255 * dim)) })
            c.DrawRoundRect(r, rad, rad, fill);
        if (sparkle && h > w)
            using (var hi = new SKPaint { IsAntialias = true, Color = SKColors.White.WithAlpha((byte)(235 * dim)) })
                c.DrawCircle(x - w * 0.14f, y - h * 0.26f, w * 0.17f, hi);
    }

    private static void DrawEyeHappy(SKCanvas c, float x, float y, float w, float dim)
    {
        using var path = new SKPath();
        path.MoveTo(x - w / 2f, y + w * 0.12f);
        path.QuadTo(x, y - w * 0.55f, x + w / 2f, y + w * 0.12f);
        using (var glow = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = w * 0.42f, StrokeCap = SKStrokeCap.Round,
            Color = EyeWhite.WithAlpha((byte)(150 * dim)), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, w * 0.3f),
        })
            c.DrawPath(path, glow);
        using (var stroke = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = w * 0.40f, StrokeCap = SKStrokeCap.Round,
            Color = EyeWhite.WithAlpha((byte)(255 * dim)),
        })
            c.DrawPath(path, stroke);
    }

    // Accent geometry carries PIXEL FLOORS (Math.Max(proportional, px)) so the decorations stay legible at
    // island scale (~38px cell) — purely proportional sizing tuned on 360px lab cells goes sub-pixel there.
    private static void DrawWaveform(SKCanvas c, SKRect box, SKColor accent, double t, float audio)
    {
        const int bars = 5;
        float gap = Math.Max(box.Width * 0.052f, 1.7f), bw = Math.Max(box.Width * 0.028f, 1.4f);
        for (int side = -1; side <= 1; side += 2)
            for (int i = 0; i < bars; i++)
            {
                double phase = t * 5.0 + i * 0.6 + (side > 0 ? 1.3 : 0);
                float amp = 0.5f + 0.5f * (float)Math.Sin(phase);
                float h = box.Height * (0.10f + (0.22f + audio * 0.4f) * amp) * (1f - i * 0.10f);
                float x = side < 0 ? box.Left - gap - i * (bw + gap * 0.6f) : box.Right + gap + i * (bw + gap * 0.6f);
                var r = new SKRect(x - bw / 2f, box.MidY - h / 2f, x + bw / 2f, box.MidY + h / 2f);
                using var p = new SKPaint
                {
                    IsAntialias = true, Color = accent.WithAlpha(225),
                    MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, bw * 0.22f),
                };
                c.DrawRoundRect(r, bw / 2f, bw / 2f, p);
            }
    }

    private static void DrawThinkingDots(SKCanvas c, SKRect box, SKColor accent, double t)
    {
        float r = Math.Max(box.Width * 0.022f, 1.4f), y = box.Top - box.Height * 0.12f;
        for (int i = 0; i < 3; i++)
        {
            float x = box.MidX + (i - 1) * Math.Max(box.Width * 0.10f, 4.0f);
            float a = 0.45f + 0.55f * (float)Math.Max(0, Math.Sin(t * 4.0 - i * 0.7));
            using var p = new SKPaint
            {
                IsAntialias = true, Color = accent.WithAlpha((byte)(255 * a)),
                MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, r * 0.4f),
            };
            c.DrawCircle(x, y, r, p);
        }
    }

    private static void DrawMotionLines(SKCanvas c, SKRect box, SKColor accent, double t)
    {
        using var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round };
        for (int i = 0; i < 4; i++)
        {
            float y = box.Top + box.Height * (0.30f + i * 0.14f);
            float wiggle = (float)Math.Sin(t * 6 + i) * box.Width * 0.02f;
            float len = box.Width * (0.55f - i * 0.06f) + wiggle;
            float x1 = box.Left - box.Width * 0.08f;
            p.StrokeWidth = Math.Max(box.Height * 0.022f, 1.1f);
            p.Shader = SKShader.CreateLinearGradient(new SKPoint(x1 - len, y), new SKPoint(x1, y),
                new[] { SKColors.Transparent, accent.WithAlpha(215) }, new[] { 0f, 1f }, SKShaderTileMode.Clamp);
            c.DrawLine(x1 - len, y, x1, y, p);
        }
    }

    private static void DrawOrbit(SKCanvas c, SKRect box, SKColor accent, double t)
    {
        c.Save();
        c.Translate(box.MidX, box.MidY);
        c.RotateDegrees((float)(t * 22.0));
        using (var ring = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(box.Width * 0.007f, 0.8f), Color = accent.WithAlpha(110),
        })
        {
            var oval = new SKRect(-box.Width * 0.74f, -box.Height * 0.30f, box.Width * 0.74f, box.Height * 0.30f);
            c.DrawOval(oval, ring);
            using var star = new SKPaint { IsAntialias = true, Color = accent.WithAlpha(235) };
            for (int i = 0; i < 5; i++)
            {
                double ang = i * (Math.PI * 2 / 5);
                c.DrawCircle((float)Math.Cos(ang) * oval.Width / 2f, (float)Math.Sin(ang) * oval.Height / 2f, Math.Max(box.Width * 0.011f, 0.9f), star);
            }
        }
        c.Restore();
    }

    /// <summary>
    /// The WRITING SKILL accent: three columns of code-like dashes rising beside the head's right edge (the
    /// design sheet's code matrix). Each cell keeps a stable pseudo-random length/presence while it travels
    /// upward, with gaps so it reads as code rather than a ladder, fading out toward the column's ends.
    /// </summary>
    private static void DrawCodeMatrix(SKCanvas c, SKRect box, SKColor accent, double t)
    {
        float step = Math.Max(box.Height * 0.090f, 3.2f);     // vertical pitch between dashes
        float pitch = Math.Max(box.Width * 0.11f, 3.4f);      // horizontal pitch between columns
        using var p = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(box.Height * 0.024f, 1.2f), StrokeCap = SKStrokeCap.Round,
        };
        for (int col = 0; col < 3; col++)
        {
            float x = box.Right - box.Width * 0.02f + col * pitch;
            double phase = t * (1.6 + col * 0.5);             // per-column scroll speed (in rows/sec)
            float offset = (float)(phase % 1.0) * step;
            int band = (int)Math.Floor(phase);
            int rows = (int)(box.Height / step) + 2;
            for (int row = -1; row <= rows; row++)
            {
                float y = box.Top + row * step - offset;
                int id = row + band;                           // the dash's identity travels with the scroll
                float rnd = (float)Math.Abs(Math.Sin(id * 12.9898 + col * 7.13));
                if (rnd < 0.28f) continue;                     // gaps → code, not a solid ladder
                float len = Math.Max(box.Width * (0.04f + 0.06f * rnd), 2.0f);
                // Dissolve toward the column's vertical ends instead of hard-clipping at the box edge.
                float edge = Math.Clamp(Math.Min(y - (box.Top - step), box.Bottom + step - y) / (box.Height * 0.45f), 0f, 1f);
                p.Color = accent.WithAlpha((byte)((60 + 165 * rnd) * edge));
                c.DrawLine(x, y, x + len, y, p);
            }
        }
    }

    private static void DrawCheckBadge(SKCanvas c, SKRect box, SKColor accent)
    {
        float r = box.Width * 0.155f, bx = box.Right - r * 0.3f, by = box.Bottom - r * 0.45f;
        using (var halo = new SKPaint { IsAntialias = true, Color = accent.WithAlpha(90), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, r * 0.5f) })
            c.DrawCircle(bx, by, r * 1.05f, halo);
        using (var disc = new SKPaint { IsAntialias = true, Color = accent }) c.DrawCircle(bx, by, r, disc);
        using var check = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = r * 0.22f,
            StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = SKColors.White,
        };
        using var path = new SKPath();
        path.MoveTo(bx - r * 0.40f, by + r * 0.02f);
        path.LineTo(bx - r * 0.08f, by + r * 0.34f);
        path.LineTo(bx + r * 0.44f, by - r * 0.32f);
        c.DrawPath(path, check);
    }

    private static void DrawErrorBadge(SKCanvas c, SKRect box, SKColor accent)
    {
        float r = box.Width * 0.145f, bx = box.Right - r * 0.25f, by = box.Top + r * 0.30f;
        using (var halo = new SKPaint { IsAntialias = true, Color = accent.WithAlpha(90), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, r * 0.5f) })
            c.DrawCircle(bx, by, r * 1.05f, halo);
        using (var hex = new SKPaint { IsAntialias = true, Color = accent })
        {
            using var p = new SKPath();
            for (int i = 0; i < 6; i++)
            {
                double ang = Math.PI / 6 + i * Math.PI / 3;
                float x = bx + (float)Math.Cos(ang) * r, y = by + (float)Math.Sin(ang) * r;
                if (i == 0) p.MoveTo(x, y); else p.LineTo(x, y);
            }
            p.Close();
            c.DrawPath(p, hex);
        }
        using var bang = new SKPaint
        {
            IsAntialias = true, Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = r * 0.18f, StrokeCap = SKStrokeCap.Round,
        };
        c.DrawLine(bx, by - r * 0.42f, bx, by + r * 0.12f, bang);
        using var dot = new SKPaint { IsAntialias = true, Color = SKColors.White };
        c.DrawCircle(bx, by + r * 0.40f, r * 0.07f, dot);
    }

    private static void DrawQueryBadge(SKCanvas c, SKRect box, SKColor accent)
    {
        float r = box.Width * 0.150f, bx = box.Right - r * 0.25f, by = box.Top + r * 0.30f;
        using (var halo = new SKPaint { IsAntialias = true, Color = accent.WithAlpha(90), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, r * 0.5f) })
            c.DrawCircle(bx, by, r * 1.05f, halo);
        using (var hex = new SKPaint { IsAntialias = true, Color = accent })
        {
            using var p = new SKPath();
            for (int i = 0; i < 6; i++)
            {
                double ang = Math.PI / 6 + i * Math.PI / 3;
                float x = bx + (float)Math.Cos(ang) * r, y = by + (float)Math.Sin(ang) * r;
                if (i == 0) p.MoveTo(x, y); else p.LineTo(x, y);
            }
            p.Close();
            c.DrawPath(p, hex);
        }
        using var q = new SKPaint
        {
            IsAntialias = true, Color = SKColors.White, TextSize = r * 1.25f, TextAlign = SKTextAlign.Center,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold),
        };
        SKFontMetrics fm = q.FontMetrics;
        c.DrawText("?", bx, by - (fm.Ascent + fm.Descent) / 2f, q);
    }
}
