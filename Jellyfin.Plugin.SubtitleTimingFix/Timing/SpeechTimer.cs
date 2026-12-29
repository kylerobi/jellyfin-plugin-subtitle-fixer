using System.Numerics;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.SubtitleTimingFix.Services;

namespace Jellyfin.Plugin.SubtitleTimingFix.Timing;

/// <summary>A part of the audio that was listened to, and when someone spoke in it. All times are seconds in the video.</summary>
public sealed record Listened(double Start, double Length, IReadOnlyList<Speech> Speech);

/// <summary>How well the subtitles fit the speech at their best position.</summary>
/// <param name="Scale">Speed difference (1 = none).</param>
/// <param name="Offset">Seconds to add after scaling.</param>
/// <param name="Score">How far the best position stands out from the average one, in noise units.</param>
/// <param name="Lead">How far the best position stands out from the next best, in noise units.</param>
/// <param name="Agreeing">How many of the parts point to the same position on their own.</param>
/// <param name="Lines">How many lines appear in the parts at that position.</param>
public sealed record SpeechFit(double Scale, double Offset, double Score, double Lead, int Agreeing, int Lines);

/// <summary>
/// Lines subtitles up with speech without understanding a word: the pattern of talking and silence is the same in every
/// language, so this works when the subtitles are a translation.
/// </summary>
public static class SpeechTimer
{
    private const double Frame = 0.05;

    /// <summary>Speed differences that happen in practice: film (23.976/24), PAL (25) and NTSC (29.97/30) conversions.</summary>
    public static readonly double[] Scales =
    [
        1, 25 / (24000 / 1001.0), 24000 / 1001.0 / 25, 24 / (24000 / 1001.0), 24000 / 1001.0 / 24, 25 / 24.0, 24 / 25.0
    ];

    /// <summary>Finds the position where the subtitles fit the speech best.</summary>
    public static SpeechFit Fit(IReadOnlyList<Listened> parts, IReadOnlyList<Cue> cues, double maxOffset, bool sameSpeed = false)
    {
        var spoken = cues.Where(c => c.Spoken).ToList();
        SpeechFit? best = null;
        foreach (var scale in sameSpeed ? [1] : Scales)
        {
            // Another speed has to be clearly better than none, because it's rare.
            var fit = Fit(parts, spoken, scale, maxOffset);
            if (best is null || fit.Score > best.Score * (best.Scale == 1 ? 1.15 : 1))
            {
                best = fit;
            }
        }

        return best!;
    }

    private static SpeechFit Fit(IReadOnlyList<Listened> parts, List<Cue> cues, double scale, double maxOffset)
    {
        // Two signs that the position is right: lines are on screen while someone talks, and they appear at the moment
        // someone starts talking. The second is much sharper in professionally timed subtitles.
        var steps = (int)(maxOffset / Frame);
        var overlap = parts.Select(p => Correlate(Talking(p), Showing(p, cues, scale, steps), steps)).ToList();
        var starts = parts.Select(p => Correlate(StartsTalking(p), Appearing(p, cues, scale, steps), steps)).ToList();
        var each = overlap.Zip(starts, Combine).ToList();
        var total = Combine(Sum(overlap, parts), Sum(starts, parts));

        var at = IndexOfMax(total, 0, total.Length);
        var apart = (int)(2.5 / Frame);
        var others = total.Where((_, i) => Math.Abs(i - at) > apart).ToArray();
        var noise = Spread(others);
        var near = (int)(6 / Frame);
        var agreeing = each.Count(s => Math.Abs(IndexOfMax(s, Math.Max(0, at - near), Math.Min(s.Length, at + near + 1)) - at) <= 0.6 / Frame);
        var offset = Refine(parts, cues, scale, (at - steps) * Frame);
        var lines = cues.Count(c => parts.Any(p => (c.Start * scale) + offset >= p.Start && (c.Start * scale) + offset < p.Start + p.Length));
        return new SpeechFit(scale, offset, (total[at] - others.Average()) / noise, (total[at] - others.Max()) / noise, agreeing, lines);
    }

    /// <summary>Adds up both signs, each measured in its own noise.</summary>
    private static double[] Combine(double[] overlap, double[] starts)
    {
        var overlapNoise = Spread(overlap);
        var startsNoise = Spread(starts);
        return overlap.Zip(starts, (x, y) => (x / overlapNoise) + (y / startsNoise)).ToArray();
    }

    private static double[] Sum(List<double[]> each, IReadOnlyList<Listened> parts)
    {
        var length = parts.Sum(p => p.Length);
        var sum = new double[each[0].Length];
        for (var p = 0; p < each.Count; p++)
        {
            for (var i = 0; i < sum.Length; i++)
            {
                sum[i] += each[p][i] * parts[p].Length / length;
            }
        }

        return sum;
    }

    private static double Spread(double[] values)
    {
        var mean = values.Average();
        return Math.Max(1e-6, Math.Sqrt(values.Average(v => (v - mean) * (v - mean))));
    }

    /// <summary>
    /// Subtitles usually appear with the first word but stay after the last one, so the overlap alone puts them a little
    /// off. The moments where speech starts after a pause give the exact time.
    /// </summary>
    private static double Refine(IReadOnlyList<Listened> parts, List<Cue> cues, double scale, double offset)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            var reach = pass == 0 ? 0.8 : 0.5;
            var differences = new List<double>();
            foreach (var start in parts.SelectMany(Starts))
            {
                var closest = cues.Select(c => start - ((c.Start * scale) + offset)).MinBy(Math.Abs);
                if (Math.Abs(closest) <= reach)
                {
                    differences.Add(closest);
                }
            }

            if (differences.Count < 5)
            {
                break;
            }

            offset += Numbers.Median(differences);
        }

        return offset;
    }

    private static float[] Talking(Listened part)
    {
        var frames = new float[Frames(part)];
        foreach (var s in part.Speech)
        {
            Fill(frames, s.Start - part.Start, s.End - part.Start);
        }

        return frames;
    }

    private static float[] StartsTalking(Listened part)
    {
        var frames = new float[Frames(part)];
        foreach (var time in Starts(part))
        {
            Bump(frames, time - part.Start);
        }

        return frames;
    }

    /// <summary>When lines are on screen. Index 0 is the subtitle time of the first frame at the largest offset.</summary>
    private static float[] Showing(Listened part, List<Cue> cues, double scale, int steps)
    {
        var frames = new float[Frames(part) + (2 * steps)];
        var shift = (steps * Frame) - part.Start;
        foreach (var c in cues)
        {
            Fill(frames, (c.Start * scale) + shift, (Math.Min(c.End, c.Start + 7) * scale) + shift);
        }

        return frames;
    }

    private static float[] Appearing(Listened part, List<Cue> cues, double scale, int steps)
    {
        var frames = new float[Frames(part) + (2 * steps)];
        var shift = (steps * Frame) - part.Start;
        foreach (var c in cues)
        {
            Bump(frames, (c.Start * scale) + shift);
        }

        return frames;
    }

    private static int Frames(Listened part) => Math.Max(1, (int)(part.Length / Frame));

    /// <summary>The moments where someone starts talking after a pause.</summary>
    private static IEnumerable<double> Starts(Listened part)
    {
        var silentFrom = part.Start;
        foreach (var speech in part.Speech)
        {
            if (speech.Start - silentFrom >= 0.3)
            {
                yield return speech.Start;
            }

            silentFrom = Math.Max(silentFrom, speech.End);
        }
    }

    /// <summary>The correlation between speech and subtitles for every offset from -steps to +steps frames.</summary>
    private static double[] Correlate(float[] speech, float[] lines, int steps)
    {
        var frames = speech.Length;
        var speechMean = speech.Average();
        double speechSquares = 0;
        for (var i = 0; i < frames; i++)
        {
            speech[i] -= speechMean;
            speechSquares += speech[i] * speech[i];
        }

        var result = new double[(2 * steps) + 1];
        double sum = 0, squares = 0;
        for (var i = 0; i < frames; i++)
        {
            sum += lines[i];
            squares += lines[i] * lines[i];
        }

        for (var d = 0; d <= 2 * steps; d++)
        {
            // lines[d..] against speech: the subtitles are moved later by (steps - d) frames.
            var spread = squares - (sum * sum / frames);
            if (spread > 1 && speechSquares > 1)
            {
                result[(2 * steps) - d] = Dot(speech, lines.AsSpan(d, frames)) / Math.Sqrt(speechSquares * spread);
            }

            if (d < 2 * steps)
            {
                sum += lines[d + frames] - lines[d];
                squares += (lines[d + frames] * lines[d + frames]) - (lines[d] * lines[d]);
            }
        }

        return result;
    }

    /// <summary>A soft mark about 0.3 s wide around a moment.</summary>
    private static void Bump(float[] frames, double time)
    {
        var center = (int)Math.Round(time / Frame);
        for (var i = Math.Max(0, center - 10); i <= Math.Min(frames.Length - 1, center + 10); i++)
        {
            var off = (i * Frame - time) / 0.15;
            frames[i] += (float)Math.Exp(-0.5 * off * off);
        }
    }

    private static double Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var va = MemoryMarshal.Cast<float, Vector<float>>(a);
        var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
        var sum = Vector<float>.Zero;
        for (var i = 0; i < va.Length; i++)
        {
            sum += va[i] * vb[i];
        }

        double total = Vector.Sum(sum);
        for (var i = va.Length * Vector<float>.Count; i < a.Length; i++)
        {
            total += a[i] * b[i];
        }

        return total;
    }

    private static void Fill(float[] frames, double from, double to)
    {
        var end = Math.Min(frames.Length, (int)Math.Round(to / Frame));
        for (var i = Math.Max(0, (int)Math.Round(from / Frame)); i < end; i++)
        {
            frames[i] = 1;
        }
    }

    private static int IndexOfMax(double[] values, int from, int to)
    {
        var best = from;
        for (var i = from + 1; i < to; i++)
        {
            if (values[i] > values[best])
            {
                best = i;
            }
        }

        return best;
    }
}
