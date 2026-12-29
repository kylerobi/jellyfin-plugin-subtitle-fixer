namespace Jellyfin.Plugin.SubtitleTimingFix.Timing;

/// <summary>
/// Lines up subtitles that only have a few lines (forced ones, for the parts in another language) with the full subtitles of
/// the same video, which mostly have the same lines.
/// </summary>
public static class LineMatcher
{
    /// <summary>Lines that move by about the same belong together.</summary>
    private const double Same = 0.5;

    /// <summary>The same words, as a share of all words of both lines.</summary>
    private const double Alike = 0.7;

    /// <summary>A line of the few that has the same words as one of the full subtitles.</summary>
    /// <param name="Time">When it appears in the few.</param>
    /// <param name="Offset">How much later it appears in the full subtitles.</param>
    /// <param name="Weight">How much it says about the place: long and rare lines say more.</param>
    private readonly record struct Pair(int Line, double Time, double Offset, double Weight);

    /// <summary>How to move the few lines to where the full subtitles have them, or null when that isn't clear.</summary>
    /// <param name="few">The subtitles with a few lines.</param>
    /// <param name="full">The full subtitles, in the same language.</param>
    /// <param name="right">The right time for a time in the full subtitles.</param>
    public static Alignment? Find(IReadOnlyList<Cue> few, IReadOnlyList<Cue> full, Func<double, double> right)
    {
        var pairs = Pairs(few, full, out var usable);
        if (pairs.Count == 0)
        {
            return null;
        }

        // The best way through the lines in order. Changing the difference on the way (a cut, or another speed) has a price.
        var total = new double[pairs.Count];
        var from = new int[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            (total[i], from[i]) = (pairs[i].Weight, -1);
            for (var j = 0; j < i; j++)
            {
                if (pairs[j].Line == pairs[i].Line || pairs[j].Time + pairs[j].Offset > pairs[i].Time + pairs[i].Offset + 0.05)
                {
                    continue;
                }

                var change = Math.Abs(pairs[i].Offset - pairs[j].Offset);
                var value = total[j] + pairs[i].Weight - (change <= Same ? 0 : 12);
                if (value > total[i])
                {
                    (total[i], from[i]) = (value, j);
                }
            }
        }

        var best = new List<Pair>();
        for (var i = Array.IndexOf(total, total.Max()); i >= 0; i = from[i])
        {
            best.Insert(0, pairs[i]);
        }

        // One line that differs from both its neighbors is a sentence that is said twice.
        var parts = Parts(best);
        parts.RemoveAll(p => p.Count < 2 && parts.Count > 1);
        parts = Parts(parts.SelectMany(p => p).ToList());
        var found = parts.SelectMany(p => p).ToList();
        var weight = found.Sum(p => p.Weight);
        if (found.Count < 2 || (found.Count == 2 && usable > 3) || found.Count < usable * 0.4 || weight < 16)
        {
            return null;
        }

        // Another place that fits nearly as well: a song, or a scene that is repeated.
        var taken = parts.Select(p => Numbers.Median(p.Select(x => x.Offset))).ToList();
        var rest = pairs.Where(p => taken.TrueForAll(t => Math.Abs(p.Offset - t) > Same * 2)).OrderBy(p => p.Offset).ToList();
        var rival = 0.0;
        for (var i = 0; i < rest.Count; i++)
        {
            rival = Math.Max(rival, rest.Skip(i).TakeWhile(p => p.Offset - rest[i].Offset <= Same).GroupBy(p => p.Line).Sum(g => g.Max(p => p.Weight)));
        }

        if (weight < rival * 1.7)
        {
            return null;
        }

        var points = new List<ShiftPoint>();
        foreach (var part in parts)
        {
            for (var i = 0; i < part.Count; i++)
            {
                // Smoothed, because the two files may have been timed by different people.
                var near = Numbers.Median(part.Skip(Math.Max(0, i - 2)).Take(Math.Min(i, 2) + 3).Select(p => p.Offset));
                points.Add(new ShiftPoint(part[i].Time, right(part[i].Time + near) - part[i].Time));
            }
        }

        var middle = Numbers.Median(points.Select(p => p.Offset));
        return points.TrueForAll(p => Math.Abs(p.Offset - middle) <= 0.3)
            ? new Alignment(1, middle, true, 0)
            : new Alignment(1, points[0].Offset, true, 0, points);
    }

    private static List<List<Pair>> Parts(List<Pair> pairs)
    {
        var parts = new List<List<Pair>>();
        foreach (var pair in pairs)
        {
            if (parts.Count == 0 || Math.Abs(parts[^1][^1].Offset - pair.Offset) > Same)
            {
                parts.Add([]);
            }

            parts[^1].Add(pair);
        }

        return parts;
    }

    private static List<Pair> Pairs(IReadOnlyList<Cue> few, IReadOnlyList<Cue> full, out int usable)
    {
        var lines = full.Where(c => c.Text.Length > 0).Select(c => (c.Start, Words: TextMatcher.Words(c.Text).ToList())).Where(l => l.Words.Count > 0).ToList();
        var places = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            foreach (var word in lines[i].Words.Distinct())
            {
                if (!places.TryGetValue(word, out var list))
                {
                    places[word] = list = [];
                }

                list.Add(i);
            }
        }

        var pairs = new List<Pair>();
        usable = 0;
        for (var line = 0; line < few.Count; line++)
        {
            var words = TextMatcher.Words(few[line].Text).ToList();
            if (words.Count < 2)
            {
                continue; // "Yes." is everywhere
            }

            usable++;
            var weight = Math.Min(25, words.Sum(w => places.TryGetValue(w, out var at) ? Math.Log((double)(lines.Count + 1) / at.Count) : 0));
            var alike = new List<double>();
            foreach (var i in words.Where(places.ContainsKey).SelectMany(w => places[w]).Distinct())
            {
                // The full subtitles can have it in one line, or cut in two.
                var one = Share(words, lines[i].Words);
                var two = i + 1 < lines.Count ? Share(words, [.. lines[i].Words, .. lines[i + 1].Words]) : 0;
                if (Math.Max(one, two) >= Alike && (two <= one || Share(words, lines[i + 1].Words) < two) && lines[i].Words.Take(3).Contains(words[0]))
                {
                    alike.Add(lines[i].Start - few[line].Start);
                }
            }

            pairs.AddRange(alike.Select(offset => new Pair(line, few[line].Start, offset, weight / Math.Sqrt(alike.Count))));
        }

        return pairs;
    }

    private static double Share(List<string> a, List<string> b)
    {
        var left = new List<string>(b);
        return 2.0 * a.Count(left.Remove) / (a.Count + b.Count);
    }
}
