using System.Numerics;
using System.Runtime.InteropServices;

namespace Laqta.Audio;

/// <summary>
/// Takes what the speakers play and removes every app that was also captured on its own.
/// Windows mixes the apps unchanged, so once a capture is lined up it cancels to silence and
/// only sound that no per-process capture contains is left. Works in 10 ms hops of stereo floats.
/// </summary>
internal sealed class SpeakerResidue
{
    public const int Hop = 480;
    private const int Reach = 5760;                // captures may be up to 120 ms apart
    private const int Pre = 1200, Post = 3120;     // context around the hop being decided
    private const int Window = Pre + Hop + Post;   // 100 ms
    private const int Length = Reach + Window + Reach;
    private const int Now = Reach + Pre;
    private const int Coarse = 6;
    private const int RunHops = 6;

    private const float Quiet = 1e-7f;             // mean square, about -70 dB
    private const float Audible = 6e-7f;           // about -62 dB
    private const float BelowKnown = 3e-4f;        // leftovers 35 dB under the removed sound are rounding, not voice

    private static readonly int[] Steps = { 0, -480, 480, -960, 960, -1440, 1440 };

    public sealed class Source
    {
        internal readonly float[] Data = new float[Length * 2];
        internal int Lag;
        internal float Gain = 1;
        internal bool Locked;
        internal int Missed, NextSearch;
    }

    private readonly float[] _speakers = new float[Length * 2];
    private readonly float[] _left = new float[Window * 2];
    private readonly float[] _coarseLeft = new float[Window / Coarse];
    private readonly float[] _coarseRef = new float[(Window + 2 * Reach) / Coarse];
    private readonly Queue<(float[] Samples, bool Active)> _pending = new();
    private bool _wasOpen;
    private int _tick;

    /// <summary>Frames between a sound entering and leaving this class.</summary>
    public const int Delay = Post + Reach + RunHops * Hop;

    /// <summary>Adds one hop of speaker sound (the sources must already have theirs) and returns one older hop of leftover sound.</summary>
    public void Process(ReadOnlySpan<float> speakers, IReadOnlyList<Source> sources, Span<float> output)
    {
        _tick++;
        Append(_speakers, speakers);
        Array.Copy(_speakers, Reach * 2, _left, 0, _left.Length);

        var hop = _left.AsSpan(Pre * 2, Hop * 2);
        float before = Energy(hop);
        if (before > Quiet) Remove(sources);
        float after = Energy(hop);
        _pending.Enqueue((hop.ToArray(), after > Audible && after > (before - after) * BelowKnown));
        Emit(output);
    }

    public static void Append(float[] history, ReadOnlySpan<float> hop)
    {
        Array.Copy(history, hop.Length, history, 0, history.Length - hop.Length);
        hop.CopyTo(history.AsSpan(history.Length - hop.Length));
    }

    private void Remove(IReadOnlyList<Source> sources)
    {
        var waiting = new List<Source>();
        foreach (var s in sources)
            if (Energy(s.Data.AsSpan(Reach * 2, Window * 2)) > Quiet || (s.Locked && Energy(Segment(s, s.Lag)) > Quiet)) waiting.Add(s);

        // Loudest match first: each removal makes the quieter ones easier to recognise.
        while (waiting.Count > 0)
        {
            Source? best = null;
            int bestLag = 0;
            float bestCut = 0.9f;
            foreach (var s in waiting)
            {
                if (!s.Locked) continue;
                foreach (int step in Steps)
                {
                    int lag = s.Lag + step;
                    if (Math.Abs(lag) > Reach) continue;
                    float cut = Cut(s, lag, s.Gain);
                    if (cut < bestCut) { bestCut = cut; best = s; bestLag = lag; }
                }
            }
            if (best == null)
            {
                foreach (var s in waiting)
                {
                    if (!s.Locked) continue;
                    var (gain, _) = Fit(s, s.Lag);
                    if (gain > s.Gain * 0.6f && gain < s.Gain * 1.4f) { best = s; bestLag = s.Lag; break; }
                }
            }
            if (best == null) best = Search(waiting, out bestLag);
            if (best == null) break;

            Learn(best, bestLag);
            best.Lag = bestLag;
            best.Locked = true;
            best.Missed = 0;
            Subtract(best);
            waiting.Remove(best);
        }

        foreach (var s in waiting)
            if (s.Locked && ++s.Missed > 100) s.Locked = false;
    }

    private Source? Search(List<Source> waiting, out int foundLag)
    {
        foundLag = 0;
        if (Energy(_left.AsSpan(Pre * 2, Hop * 2)) < Audible) return null;
        Source? best = null;
        float bestMatch = 0.35f;
        bool ready = false;
        foreach (var s in waiting)
        {
            if (_tick < s.NextSearch) continue;
            s.NextSearch = _tick + 5;
            if (!ready) { Shrink(_left, _coarseLeft); ready = true; }
            int lag = FindLag(s);
            var (gain, match) = Fit(s, lag);
            bool plausible = match > 0.9f ? gain is > 0.02f and < 3f : gain > s.Gain * 0.7f && gain < s.Gain * 1.3f;
            if (plausible && match > bestMatch) { bestMatch = match; best = s; foundLag = lag; }
        }
        if (best != null) best.NextSearch = 0;
        return best;
    }

    private int FindLag(Source s)
    {
        Shrink(s.Data, _coarseRef);
        int n = _coarseLeft.Length, lags = _coarseRef.Length - n;
        float top = 0;
        int at = 0;
        float energy = Dot(_coarseRef.AsSpan(0, n), _coarseRef.AsSpan(0, n));
        for (int i = 0; i <= lags; i++)
        {
            float c = Dot(_coarseLeft, _coarseRef.AsSpan(i, n));
            float score = c > 0 ? c * c / (energy + 1e-9f) : 0;
            if (score > top) { top = score; at = i; }
            if (i < lags) energy += _coarseRef[i + n] * _coarseRef[i + n] - _coarseRef[i] * _coarseRef[i];
        }
        int center = at * Coarse - Reach, lag = center;
        top = 0;
        for (int l = Math.Max(-Reach, center - 2 * Coarse); l <= Math.Min(Reach, center + 2 * Coarse); l++)
        {
            float match = Fit(s, l).Match;
            if (match > top) { top = match; lag = l; }
        }
        return lag;
    }

    /// <summary>A volume other than 100% shows up as a gain. Only trust it when nothing else is playing over it.</summary>
    private void Learn(Source s, int lag)
    {
        var (gain, match) = Fit(s, lag);
        if (match > 0.995f) s.Gain = Math.Abs(gain - 1) < 0.01f ? 1 : gain;
    }

    private static Span<float> Segment(Source s, int lag) => s.Data.AsSpan((Now + lag) * 2, Hop * 2);

    private float Cut(Source s, int lag, float gain)
    {
        var x = Segment(s, lag);
        var y = _left.AsSpan(Pre * 2, Hop * 2);
        float yy = Dot(y, y);
        return (yy - 2 * gain * Dot(y, x) + gain * gain * Dot(x, x)) / (yy + 1e-12f);
    }

    private (float Gain, float Match) Fit(Source s, int lag)
    {
        var x = s.Data.AsSpan((Reach + lag) * 2, Window * 2);
        float xy = Dot(_left, x), xx = Dot(x, x), yy = Dot(_left, _left);
        return (xy / (xx + 1e-12f), xy / (MathF.Sqrt(xx * yy) + 1e-12f));
    }

    private void Subtract(Source s)
    {
        var x = s.Data.AsSpan((Reach + s.Lag) * 2, Window * 2);
        for (int i = 0; i < _left.Length; i++) _left[i] -= x[i] * s.Gain;
    }

    /// <summary>Lets leftover sound out only when it lasts, so a 10 ms hiccup while a capture re-aligns stays silent.</summary>
    private void Emit(Span<float> output)
    {
        output.Clear();
        if (_pending.Count <= RunHops) return;
        int active = 0;
        foreach (var p in _pending) if (p.Active) active++;
        bool open = active >= (_wasOpen ? 1 : 4);
        var samples = _pending.Dequeue().Samples;
        if (open || _wasOpen)
        {
            for (int i = 0; i < Hop; i++)
            {
                float fade = open == _wasOpen ? 1 : open ? i / (float)Hop : 1 - i / (float)Hop;
                output[i * 2] = samples[i * 2] * fade;
                output[i * 2 + 1] = samples[i * 2 + 1] * fade;
            }
        }
        _wasOpen = open;
    }

    private static void Shrink(float[] stereo, float[] mono)
    {
        for (int i = 0, p = 0; i < mono.Length; i++)
        {
            float sum = 0;
            for (int k = 0; k < Coarse * 2; k++) sum += stereo[p++];
            mono[i] = sum;
        }
    }

    private static float Energy(ReadOnlySpan<float> x) => Dot(x, x) / x.Length;

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var va = MemoryMarshal.Cast<float, Vector<float>>(a);
        var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
        var sum = Vector<float>.Zero;
        for (int i = 0; i < va.Length; i++) sum += va[i] * vb[i];
        float total = Vector.Sum(sum);
        for (int i = va.Length * Vector<float>.Count; i < a.Length; i++) total += a[i] * b[i];
        return total;
    }
}
