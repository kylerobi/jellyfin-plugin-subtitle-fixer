using Jellyfin.Plugin.SubtitleTimingFix.Services;

namespace Jellyfin.Plugin.SubtitleTimingFix.Timing;

/// <summary>
/// Lines subtitles up with other subtitles of the same video that are on time, such as the ones inside it. In another language
/// the words are no help, but lines appear at the same moments, which says much more than when people talk.
/// </summary>
public static class OtherSubtitles
{
    private const double Part = 120;

    /// <summary>Lines closer together than this are one stretch of text on screen, so they are cut a little apart.</summary>
    private const double Gap = 0.3;

    /// <summary>With fewer lines than this for each of the others, one of them has only signs, songs or forced lines.</summary>
    private const double Enough = 0.35;

    /// <summary>How to move the lines, or null when it isn't clear.</summary>
    /// <param name="cues">The subtitles to move.</param>
    /// <param name="right">The ones that are on time.</param>
    /// <param name="sameLanguage">Whether both should have the same words.</param>
    public static Alignment? Find(IReadOnlyList<Cue> cues, IReadOnlyList<Cue> right, bool sameLanguage)
    {
        var lines = cues.Where(c => c.Spoken).ToList();
        var others = right.Where(c => c.Spoken).ToList();
        if (lines.Count < 20 || others.Count < 20 || lines.Count < others.Count * Enough || others.Count < lines.Count * Enough)
        {
            return null;
        }

        if (sameLanguage)
        {
            return LineMatcher.Find(lines, others, t => t);
        }

        // With few lines, a stretch that is off can't be told from chance.
        return lines.Count >= 120 && others.Count >= 100 && ByTime(lines, others) is { } found && Fits(lines, others, found) ? found : null;
    }

    private static Alignment? ByTime(List<Cue> lines, List<Cue> others)
    {
        var parts = Parts(others);
        if (parts.Count == 0)
        {
            return null;
        }

        var whole = SpeechTimer.Fit(parts, lines, 120);
        if (Clear(whole, parts.Count) && whole.Agreeing == parts.Count)
        {
            return new Alignment(whole.Scale, whole.Offset, false, 0);
        }

        // Another cut of the video, such as a different place for the opening: one difference before it and another after it.
        var best = (At: 0, Score: 0.0, Before: whole, After: whole);
        var step = Math.Max(1, parts.Count / 12);
        for (var at = step; at < parts.Count; at += step)
        {
            var before = SpeechTimer.Fit(parts.Take(at).ToList(), lines, 120, true);
            if (!Clear(before, at))
            {
                continue;
            }

            var after = SpeechTimer.Fit(parts.Skip(at).ToList(), lines, 120, true);
            if (Clear(after, parts.Count - at) && before.Score + after.Score > best.Score)
            {
                best = (at, before.Score + after.Score, before, after);
            }
        }

        if (best.At > 0 && Math.Abs(best.Before.Offset - best.After.Offset) > 0.4 && Split(lines, others, best.Before.Offset, best.After.Offset) is { } split)
        {
            return split;
        }

        // Most of the parts can fit while a stretch of them is off.
        return Clear(whole, parts.Count) && whole.Agreeing >= Math.Ceiling(parts.Count * 0.75) ? new Alignment(whole.Scale, whole.Offset, false, 0) : null;
    }

    /// <summary>Stricter than for speech: these fit much better when they are right.</summary>
    internal static bool Clear(SpeechFit fit, int parts) => Aligner.IsClear(fit, parts) && fit.Agreeing >= Math.Ceiling(parts * 0.6);

    private static List<Listened> Parts(List<Cue> others)
    {
        var shown = new List<Speech>();
        for (var i = 0; i < others.Count; i++)
        {
            var end = i + 1 < others.Count ? Math.Min(others[i].End, others[i + 1].Start - Gap) : others[i].End;
            shown.Add(new Speech(others[i].Start, Math.Max(others[i].Start + 0.1, end)));
        }

        var from = Math.Max(0, others[0].Start - 5);
        var count = Math.Max(1, (int)Math.Round((others[^1].End + 5 - from) / Part));
        return Enumerable.Range(0, count)
            .Select(i => from + (i * Part))
            .Select((start, i) => (Start: start, Length: i == count - 1 ? Math.Max(30, others[^1].End + 5 - start) : Part))
            .Select(p => new Listened(p.Start, p.Length, shown.Where(s => s.Start >= p.Start && s.Start < p.Start + p.Length).ToList()))
            .Where(p => p.Speech.Count >= 5)
            .ToList();
    }

    /// <summary>
    /// Whether lines now appear together with the others all through the video. A stretch where they don't was cut or added in
    /// one of the versions, or the subtitles are for something else.
    /// </summary>
    private static bool Fits(List<Cue> lines, List<Cue> others, Alignment found)
    {
        const int Window = 24;
        var starts = others.Select(o => o.Start).ToArray();
        var misses = lines.Select(l => found.Apply(l.Start)).Where(t => t > starts[0] - 5 && t < starts[^1] + 5).Select(t => Miss(starts, t)).ToList();
        if (misses.Count < Math.Max(20, lines.Count * 0.7) || Numbers.Median(misses) > 0.3)
        {
            return false;
        }

        return Enumerable.Range(0, Math.Max(1, misses.Count / Window))
            .All(i => Numbers.Median(misses.Skip(i * Window).Take(Window)) <= 0.4);
    }

    /// <summary>How far a time is from the closest line that appears.</summary>
    private static double Miss(double[] starts, double time)
    {
        var at = Array.BinarySearch(starts, time);
        at = at < 0 ? ~at : at;
        return Math.Min(0.8, Math.Min(at < starts.Length ? starts[at] - time : 1, at > 0 ? time - starts[at - 1] : 1));
    }

    /// <summary>Finds the line from which the second difference fits better.</summary>
    private static Alignment? Split(List<Cue> lines, List<Cue> others, double before, double after)
    {
        var starts = others.Select(o => o.Start).ToArray();
        var cost = lines.Sum(l => Miss(starts, l.Start + after));
        var best = (At: 0, Cost: double.MaxValue);
        for (var i = 0; i < lines.Count; i++)
        {
            // Lines must stay in order.
            if (i > 0 && lines[i].Start + after >= lines[i - 1].Start + before && cost < best.Cost)
            {
                best = (i, cost);
            }

            cost += Miss(starts, lines[i].Start + before) - Miss(starts, lines[i].Start + after);
        }

        if (best.At < 5 || lines.Count - best.At < 5)
        {
            return null;
        }

        var (last, next) = (lines[best.At - 1], lines[best.At]);
        return new Alignment(1, before, false, 0,
        [
            new ShiftPoint(lines[0].Start, before),
            new ShiftPoint(Math.Min(last.End, next.Start - 0.001), before),
            new ShiftPoint(next.Start, after)
        ]);
    }
}
