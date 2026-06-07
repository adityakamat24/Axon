using System.IO;
using SkiaSharp;

namespace Axon.MoteLab;

/// <summary>Offscreen PNG renders for reviewing the Mote without a window (hero, all states, motion flip-book).</summary>
internal static class StillRenderer
{
    private static readonly SKColor Bg = new(0x0A, 0x0A, 0x0F);

    public static void RenderAll(string outDir)
    {
        Directory.CreateDirectory(outDir);

        // Hero: a single large Idle Mote at a flattering breath phase.
        RenderPng(Path.Combine(outDir, "hero-idle.png"), 720, 720, c =>
        {
            PaintBackdrop(c, new SKRect(0, 0, 720, 720), MoteState.Idle);
            MoteRenderer.Draw(c, new SKRect(0, 0, 720, 720), MoteState.Idle, time: 1.0);
        });

        // Contact sheet of every state.
        (MoteState s, string label)[] states =
        {
            (MoteState.Idle, "IDLE"), (MoteState.Listening, "LISTENING"), (MoteState.Thinking, "THINKING"),
            (MoteState.Acting, "ACTING"), (MoteState.Speaking, "SPEAKING"), (MoteState.Done, "DONE"),
            (MoteState.NowPlaying, "NOW PLAYING"), (MoteState.Confirm, "CONFIRM"), (MoteState.Error, "ERROR"),
            (MoteState.Privacy, "PRIVACY"), (MoteState.Focus, "FOCUS"), (MoteState.WritingSkill, "WRITING SKILL"),
        };
        int cols = 4, rows = 3, cw = 360, ch = 360, pad = 8;
        RenderPng(Path.Combine(outDir, "states.png"), cols * cw + pad * 2, rows * ch + pad * 2, c =>
        {
            for (int i = 0; i < states.Length; i++)
            {
                int col = i % cols, row = i / cols;
                var cell = new SKRect(pad + col * cw, pad + row * ch, pad + (col + 1) * cw, pad + (row + 1) * ch);
                PaintBackdrop(c, cell, states[i].s);
                // Sample each state at a moment that shows its expression (hop peak, mid-shake, tilt, etc.).
                MoteRenderer.Draw(c, cell, states[i].s, TimeFor(states[i].s), audio: 0.5f);
                DrawLabel(c, cell, states[i].label);
            }
        });

        // Done HOP strip: 6 frames across one 1.3s hop cycle — verifies anticipation/launch/land + happy eyes.
        for (int i = 0; i < 6; i++)
        {
            double time = i * (1.3 / 6.0);
            int idx = i;
            RenderPng(Path.Combine(outDir, $"done-hop-{idx}.png"), 320, 360, c =>
            {
                PaintBackdrop(c, new SKRect(0, 0, 320, 360), MoteState.Done);
                MoteRenderer.Draw(c, new SKRect(0, 0, 320, 360), MoteState.Done, time);
            });
        }

        // Transition strip: Listening → Done across p = 0..1, to verify the blend animates (anticipate/overshoot).
        for (int i = 0; i < 6; i++)
        {
            float p = i / 5f;
            int idx = i;
            RenderPng(Path.Combine(outDir, $"trans-{idx}.png"), 320, 360, c =>
            {
                PaintBackdrop(c, new SKRect(0, 0, 320, 360), p < 0.5f ? MoteState.Listening : MoteState.Done);
                MoteRenderer.DrawBlended(c, new SKRect(0, 0, 320, 360), MoteState.Listening, MoteState.Done, p, time: 0.9, audio: 0.5f);
            });
        }

        // Idle motion flip-book (with the periodic delight) to judge liveliness.
        for (int i = 0; i < 8; i++)
        {
            double time = i * (8.0 / 8.0);            // sample across the 8s idle cycle (catches a delight burst)
            float blink = i == 6 ? 0.15f : 1f;
            int idx = i;
            RenderPng(Path.Combine(outDir, $"motion-{idx}.png"), 360, 360, c =>
            {
                PaintBackdrop(c, new SKRect(0, 0, 360, 360), MoteState.Idle);
                MoteRenderer.Draw(c, new SKRect(0, 0, 360, 360), MoteState.Idle, time, blink);
            });
        }

        RenderIslandScale(outDir);
    }

    /// <summary>
    /// Renders the ISLAND's exact view of the Mote — the live 52×38 cell with accents + badges on the pill's
    /// black — at several sample times per state, then blows each cell up 6× nearest-neighbour. This answers
    /// "do the states actually read as DIFFERENT at island scale?" with the same pixels the user sees.
    /// </summary>
    private static void RenderIslandScale(string outDir)
    {
        MoteState[] states = { MoteState.Idle, MoteState.Listening, MoteState.Thinking, MoteState.Acting,
                               MoteState.WritingSkill, MoteState.Speaking, MoteState.NowPlaying,
                               MoteState.Confirm, MoteState.Done, MoteState.Error };
        double[] times = { 0.0, 0.35, 0.70, 1.05, 1.40 };
        const int nw = 52, nh = 38, zoom = 6, pad = 10, label = 26;
        int cw = nw * zoom + pad, chh = nh * zoom + pad + label;

        RenderPng(Path.Combine(outDir, "island-scale.png"), times.Length * cw + pad, states.Length * chh + pad, c =>
        {
            c.Clear(new SKColor(0x0A, 0x0A, 0x0C)); // the pill's own black
            for (int r = 0; r < states.Length; r++)
            for (int t = 0; t < times.Length; t++)
            {
                // Render at TRUE island size first, then scale up so anti-aliasing/detail loss is honest.
                // Mirrors the island's live call: accents + badges ON, live audio while listening.
                using var cell = SKSurface.Create(new SKImageInfo(nw, nh, SKColorType.Rgba8888, SKAlphaType.Premul));
                cell.Canvas.Clear(new SKColor(0x0A, 0x0A, 0x0C));
                float audio = states[r] == MoteState.Listening ? 0.5f : 0f;
                MoteRenderer.Draw(cell.Canvas, new SKRect(0, 0, nw, nh), states[r], times[t], audio: audio, accents: true, badges: true);
                cell.Canvas.Flush();
                using var snap = cell.Snapshot();
                var dst = new SKRect(pad + t * cw, pad + r * chh, pad + t * cw + nw * zoom, pad + r * chh + nh * zoom);
                using var paint = new SKPaint { FilterQuality = SKFilterQuality.None };
                c.DrawImage(snap, dst, paint);
                if (t == 0) DrawLabel(c, new SKRect(dst.Left, dst.Top, dst.Right, dst.Bottom + label + 20), states[r].ToString().ToUpperInvariant());
            }
        });
    }

    // A still moment per state that best shows its personality.
    private static double TimeFor(MoteState s) => s switch
    {
        MoteState.Idle => 3.00,         // calm mid-breath (away from the curious/excited beats)
        MoteState.Done => 0.45,         // near the top of the hop (stretched + happy eyes)
        MoteState.Error => 0.12,        // mid-shudder
        MoteState.Thinking => 1.05,     // tilted in the sway, looking up
        MoteState.Acting => 0.50,       // leaning forward
        MoteState.Speaking => 0.35,     // mid talking pulse
        MoteState.NowPlaying => 0.40,   // grooving sway
        MoteState.Confirm => 0.50,      // leaning in, attentive
        MoteState.WritingSkill => 0.80, // head down over the work, matrix raining
        _ => 0.60,
    };

    private static void RenderPng(string path, int w, int h, Action<SKCanvas> draw)
    {
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(Bg);
        draw(canvas);
        canvas.Flush();
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.OpenWrite(path);
        data.SaveTo(fs);
    }

    /// <summary>Soft radial halo behind the Mote — brighter in active states. Shared with the live window.</summary>
    public static void PaintBackdrop(SKCanvas c, SKRect cell, MoteState state)
    {
        SKColor a = state == MoteState.Error ? new SKColor(0xFF, 0x5A, 0x52) : new SKColor(0x8B, 0x7C, 0xFF);
        bool active = state is not (MoteState.Idle or MoteState.Privacy);
        using var halo = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateRadialGradient(
                new SKPoint(cell.MidX, cell.MidY + cell.Height * 0.015f), cell.Width * 0.5f,
                new[] { a.WithAlpha((byte)(active ? 32 : 15)), SKColors.Transparent }, new[] { 0f, 1f },
                SKShaderTileMode.Clamp),
        };
        c.DrawRect(cell, halo);
    }

    private static void DrawLabel(SKCanvas c, SKRect cell, string text)
    {
        using var p = new SKPaint
        {
            IsAntialias = true, Color = new SKColor(0x9A, 0x9A, 0xAA), TextSize = 15,
            TextAlign = SKTextAlign.Center, Typeface = SKTypeface.FromFamilyName("Segoe UI"),
        };
        c.DrawText(text, cell.MidX, cell.Bottom - 24, p);
    }
}
