using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BackstagePass.Charts;

/// <summary>
/// Count-in clicks for custom songs. Built-in songs carry a recorded "count-in" stem that the game plays on
/// the song event's CountIn programmer instrument; for custom songs the same instrument gets a synthesized
/// drumstick click track: the beats of the last bar before the first note (2 to 4 clicks).
/// </summary>
public static class CountIn
{
    public const int MaxClicks = 4, MinClicks = 2;
    public const int SampleRate = 24000;   // mono: the file is mostly silence up to the first note
    /// <summary>A click must end before the first note starts.</summary>
    public const long MinLeadUs = 40_000;

    /// <summary>Time of the first playable note of any part (µs), or -1 when the chart has none.</summary>
    public static long FirstNoteUs(ProcessedChart pc)
    {
        long t = long.MaxValue;
        foreach (var g in new[] { pc.Guitar, pc.Bass, pc.Pad5 })
            if (g != null) foreach (var d in g.Diffs) if (d.Notes.Count > 0) t = Math.Min(t, d.Notes[0].Us);
        if (pc.Drums != null) foreach (var d in pc.Drums.Diffs) if (d.Count > 0) t = Math.Min(t, d[0].Us);
        if (pc.Vocals != null && pc.Vocals.Spline.Count > 0) t = Math.Min(t, pc.Vocals.Spline[0].Us);
        return t == long.MaxValue ? -1 : t;
    }

    /// <summary>
    /// The click times: the beats (from the chart's beat map) in the bar before the first note, at most
    /// <see cref="MaxClicks"/>; Accent marks a bar line. Empty when fewer than <see cref="MinClicks"/> beats fit.
    /// </summary>
    public static List<(long Us, bool Accent)> Clicks(ProcessedChart pc)
    {
        var r = new List<(long, bool)>();
        long first = FirstNoteUs(pc);
        if (first <= 0) return r;
        var before = pc.Beats.Where(b => b.Us >= 0 && b.Us <= first - MinLeadUs).ToList();
        if (before.Count == 0) return r;
        // the bar that ends at (or contains) the first note: from its last bar line, else the last MaxClicks beats
        int start = Math.Max(0, before.Count - MaxClicks);
        int bar = before.FindLastIndex(b => b.Type == 0);
        if (bar >= start && before.Count - bar >= MinClicks) start = bar;
        for (int i = start; i < before.Count; i++) r.Add((before[i].Us, before[i].Type == 0));
        // a beat this close to the note sounds like a flam, not a count; and clicks must be evenly spaced
        if (r.Count < MinClicks) r.Clear();
        return r;
    }

    /// <summary>A 16-bit mono WAV (24 kHz) with a short drumstick-like click at each time.</summary>
    public static byte[] RenderWav(IReadOnlyList<(long Us, bool Accent)> clicks)
    {
        if (clicks.Count == 0) throw new ArgumentException("no clicks");
        const double clickSec = 0.03;
        long frames = (long)((clicks[^1].Us / 1e6 + clickSec + 0.25) * SampleRate);
        var pcm = new short[frames];
        var rng = new Random(12345);
        int n = (int)(clickSec * SampleRate);
        var shape = new float[n];
        // two sticks hitting: a bright partial plus a lower knock and a little noise, fast decay
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double env = Math.Exp(-t / 0.0045);
            double attack = Math.Min(1.0, i / 24.0);
            double s = 0.55 * Math.Sin(2 * Math.PI * 2600 * t) + 0.3 * Math.Sin(2 * Math.PI * 1150 * t) + 0.25 * (rng.NextDouble() * 2 - 1);
            shape[i] = (float)(s * env * attack);
        }
        foreach (var (us, accent) in clicks)
        {
            long at = us * SampleRate / 1_000_000;
            float gain = accent ? 0.62f : 0.48f;
            for (int i = 0; i < n && at + i < frames; i++)
            {
                if (at + i < 0) continue;
                short v = (short)Math.Clamp((int)(shape[i] * gain * 32767), short.MinValue, short.MaxValue);
                pcm[at + i] = v;
            }
        }
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        long data = frames * 2;
        w.Write("RIFF"u8); w.Write((int)(36 + data)); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(SampleRate); w.Write(SampleRate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write((int)data);
        var bytes = new byte[data];
        Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
        w.Write(bytes);
        w.Flush();
        return ms.ToArray();
    }
}
