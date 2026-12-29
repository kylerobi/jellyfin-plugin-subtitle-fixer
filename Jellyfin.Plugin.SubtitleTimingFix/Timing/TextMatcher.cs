using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.SubtitleTimingFix.Timing;

/// <summary>A word heard in the audio.</summary>
/// <param name="Text">The word, or one character in languages written without spaces.</param>
/// <param name="Start">When it starts, in seconds.</param>
public readonly record struct HeardWord(string Text, double Start);

/// <summary>A place where the audio and the subtitles line up.</summary>
/// <param name="SubtitleTime">The time in the subtitle file.</param>
/// <param name="Offset">Seconds to add to the subtitles there. Positive means they are too early.</param>
/// <param name="Lines">How many subtitle lines agree.</param>
public sealed record MatchPoint(double SubtitleTime, double Offset, int Lines);

/// <summary>Finds the heard words in the subtitles, wherever in the file they are.</summary>
public static class TextMatcher
{
    /// <summary>Matches further apart than this are about a different place in the subtitles.</summary>
    private const double SamePlace = 1.2;

    /// <summary>Splits text into comparable words: no case, accents or punctuation.</summary>
    public static IEnumerable<string> Words(string text)
    {
        var word = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormKD))
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’' or '‘' or '`')
            {
                continue;
            }

            var letter = char.IsLetterOrDigit(c);
            if (word.Length > 0 && (!letter || WithoutSpaces(c)))
            {
                yield return word.ToString();
                word.Clear();
            }

            if (letter && WithoutSpaces(c))
            {
                yield return c.ToString();
            }
            else if (letter)
            {
                word.Append(char.ToLowerInvariant(c));
            }
        }

        if (word.Length > 0)
        {
            yield return word.ToString();
        }
    }

    /// <summary>Whether a character belongs to a script written without spaces (Chinese, Japanese, Thai, Lao, Khmer, Burmese).</summary>
    public static bool WithoutSpaces(char c)
        => c is (>= '\u2E80' and <= '\u9FFF') or (>= '\uF900' and <= '\uFAFF') or (>= '\u0E00' and <= '\u0EFF') or (>= '\u1000' and <= '\u109F') or (>= '\u1780' and <= '\u17FF');

    /// <summary>Finds where the heard words are in the subtitles, or null when that isn't clear.</summary>
    public static MatchPoint? Find(IReadOnlyList<HeardWord> heard, IReadOnlyList<Cue> cues)
    {
        var said = new List<Said>();
        for (var c = 0; c < cues.Count; c++)
        {
            if (!cues[c].Spoken)
            {
                continue;
            }

            var words = Words(cues[c].Text).ToList();
            for (var w = 0; w < words.Count; w++)
            {
                said.Add(new Said(words[w], c, w, cues[c].Start + ((cues[c].End - cues[c].Start) * 0.85 * w / words.Count)));
            }
        }

        if (said.Count == 0 || heard.Count == 0)
        {
            return null;
        }

        var places = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < said.Count; i++)
        {
            if (!places.TryGetValue(said[i].Word, out var list))
            {
                places[said[i].Word] = list = new List<int>();
            }

            list.Add(i);
        }

        var runs = Runs(heard, said, places);
        if (runs.Count == 0)
        {
            return null;
        }

        // The right place is where many runs agree on the same time difference.
        runs.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var best = Strongest(runs, null);
        var rival = Strongest(runs, best.Center);
        var chosen = runs.Where(r => Math.Abs(r.Offset - best.Center) <= SamePlace).ToList();
        var lines = chosen.SelectMany(r => Enumerable.Range(0, r.Length).Select(k => said[r.SaidAt + k].Cue)).Distinct().Count();
        var matched = chosen.Sum(r => r.Length);
        if (matched < 7 || lines < 2 || best.Weight < 28 || best.Weight < rival.Weight * 1.7)
        {
            return null;
        }

        // Lines whose first word was heard give the exact time; the rest only an estimate.
        // A line that starts with a sound can appear well before its first word, so those only count when most lines are like that.
        var exact = new List<double>();
        var early = new List<double>();
        foreach (var run in chosen)
        {
            for (var k = 0; k < run.Length; k++)
            {
                var s = said[run.SaidAt + k];
                if (s.InCue == 0)
                {
                    (cues[s.Cue].SoundFirst ? early : exact).Add(heard[run.HeardAt + k].Start - cues[s.Cue].Start);
                }
            }
        }

        if (exact.Count < 2 && cues.Count(c => c.SoundFirst) > cues.Count / 2)
        {
            exact.AddRange(early);
        }

        if (exact.Count < 2)
        {
            return null;
        }

        var offset = Numbers.Median(exact);
        exact.RemoveAll(e => Math.Abs(e - offset) > 0.8);
        if (exact.Count < 2)
        {
            return null;
        }

        var middle = Numbers.Median(chosen.Select(r => said[r.SaidAt].Time));
        return new MatchPoint(middle, Numbers.Median(exact), lines);
    }

    /// <summary>Stretches of at least three words that are the same in both.</summary>
    private static List<Run> Runs(IReadOnlyList<HeardWord> heard, List<Said> said, Dictionary<string, List<int>> places)
    {
        var runs = new List<Run>();
        for (var h = 0; h < heard.Count; h++)
        {
            if (!places.TryGetValue(heard[h].Text, out var starts))
            {
                continue;
            }

            foreach (var s in starts)
            {
                if (h > 0 && s > 0 && heard[h - 1].Text == said[s - 1].Word)
                {
                    continue; // part of a run that started earlier
                }

                var length = 0;
                double weight = 0, difference = 0;
                while (h + length < heard.Count && s + length < said.Count && heard[h + length].Text == said[s + length].Word)
                {
                    // Rare words say more about the place than common ones.
                    weight += Math.Log((double)(said.Count + 1) / places[said[s + length].Word].Count);
                    difference += heard[h + length].Start - said[s + length].Time;
                    length++;
                }

                if (length >= 3 || (length == 2 && weight > 13))
                {
                    runs.Add(new Run(h, s, length, weight, difference / length));
                }
            }
        }

        return runs;
    }

    private static (double Center, double Weight) Strongest(List<Run> sorted, double? except)
    {
        (double Center, double Weight) best = (0, 0);
        for (var i = 0; i < sorted.Count; i++)
        {
            if (except is { } e && Math.Abs(sorted[i].Offset - e) <= SamePlace * 2.5)
            {
                continue;
            }

            // Every heard word counts once, however many places in this group repeat it.
            var used = new HashSet<int>();
            double weight = 0, center = 0;
            for (var j = i; j < sorted.Count && sorted[j].Offset - sorted[i].Offset <= SamePlace; j++)
            {
                if (used.Add(sorted[j].HeardAt))
                {
                    weight += sorted[j].Weight;
                    center += sorted[j].Weight * sorted[j].Offset;
                }
            }

            if (weight > best.Weight)
            {
                best = (center / weight, weight);
            }
        }

        return best;
    }

    private readonly record struct Said(string Word, int Cue, int InCue, double Time);

    private readonly record struct Run(int HeardAt, int SaidAt, int Length, double Weight, double Offset);
}
