using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleTimingFix.Services;
using Jellyfin.Plugin.SubtitleTimingFix.Timing;

namespace Jellyfin.Plugin.SubtitleTimingFix.Listening;

/// <summary>A word as it's written, with its punctuation. Times are in seconds.</summary>
/// <param name="Joined">Whether it follows the one before without a space, as in Chinese or Japanese.</param>
public sealed record SpokenWord(string Text, double Time, bool Joined = false);

/// <summary>One subtitle on the screen, of at most two lines.</summary>
public sealed record Line(double Start, double End, string Text);

/// <summary>Turns recognized words into subtitles.</summary>
public static partial class Lines
{
    private const int Width = 42;

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|[♪♫]+")]
    private static partial Regex Sounds();

    /// <summary>The words of a piece of text. The speech model times its own pieces of words, not whole ones.</summary>
    /// <param name="text">What the speech model wrote.</param>
    /// <param name="pieces">Its pieces with their times.</param>
    public static IReadOnlyList<SpokenWord> Split(string text, IReadOnlyList<(string Text, double Time)> pieces)
    {
        text = Sounds().Replace(text, " "); // [Music] and such
        if (pieces.Count == 0 || string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var words = new List<SpokenWord>();
        if (text.Any(TextMatcher.WithoutSpaces))
        {
            foreach (var part in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var first = true;
                var word = new StringBuilder();
                foreach (var c in part)
                {
                    // Marks stay with the character before them.
                    if (word.Length > 0 && TextMatcher.WithoutSpaces(c) && !char.IsPunctuation(c) && char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark))
                    {
                        words.Add(new SpokenWord(word.ToString(), 0, !first));
                        first = false;
                        word.Clear();
                    }

                    word.Append(c);
                }

                words.Add(new SpokenWord(word.ToString(), 0, !first));
            }

            return words.Select((w, i) => w with { Time = pieces[(int)((long)i * pieces.Count / words.Count)].Time }).ToList();
        }

        var starts = pieces.Where((p, i) => i == 0 || p.Text.StartsWith(' ')).Select(p => p.Time).ToList();
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] is "-" or "–" or "—" or ">>")
            {
                continue;
            }

            words.Add(new SpokenWord(parts[i], starts[parts.Length == starts.Count ? i : (int)((long)i * starts.Count / parts.Length)]));
        }

        return words;
    }

    /// <summary>Whether this looks like what the speech model makes up from noise: the same few words over and over, or far too many.</summary>
    public static bool MadeUp(IReadOnlyList<SpokenWord> words, double speech)
    {
        var letters = words.Sum(w => w.Text.Length);
        if (letters / Math.Max(speech, 0.5) > 45)
        {
            return true;
        }

        return words.Count >= 12 && words.Select(w => w.Text.ToLowerInvariant()).Distinct().Count() <= words.Count / 4;
    }

    /// <summary>Divides words over subtitles, with breaks where sentences end.</summary>
    /// <param name="words">The words, in order.</param>
    /// <param name="end">When the last one was said.</param>
    public static IReadOnlyList<Line> Make(IReadOnlyList<SpokenWord> words, double end)
    {
        var groups = new List<List<SpokenWord>>();
        var wide = words.Any(w => w.Text.Any(TextMatcher.WithoutSpaces));
        var most = wide ? Width : Width * 2; // those characters are twice as wide
        foreach (var word in words)
        {
            var group = groups.Count > 0 ? groups[^1] : null;
            if (group is null || Join(group).Length + word.Text.Length + 1 > most - 4
                || (EndsSentence(group[^1].Text) && Join(group).Length > most / 4)
                || word.Time - group[^1].Time > 3)
            {
                groups.Add(group = []);
            }

            group.Add(word);
        }

        var lines = new List<Line>();
        for (var i = 0; i < groups.Count; i++)
        {
            var text = Join(groups[i]);
            var start = groups[i][0].Time;
            var next = i + 1 < groups.Count ? groups[i + 1][0].Time : double.MaxValue;
            var said = i + 1 < groups.Count ? groups[i][^1].Time + 0.6 : end;
            // Long enough to read, also when the next one isn't there yet; the player replaces it then.
            var until = Math.Max(said + 0.4, start + Math.Max(1.2, text.Length / (wide ? 9.0 : 18.0)));
            lines.Add(new Line(Math.Round(start, 2), Math.Round(Math.Min(until, next), 2), Wrap(text, wide ? Width / 2 : Width)));
        }

        return lines;
    }

    private static bool EndsSentence(string word)
        => word.TrimEnd('"', '\'', '”', '’', ')', '」') is [.., '.' or '?' or '!' or '。' or '？' or '！' or '؟'] && word is not ("Mr." or "Mrs." or "Ms." or "Dr." or "St.");

    private static string Join(IReadOnlyList<SpokenWord> words)
    {
        var text = new StringBuilder();
        foreach (var word in words)
        {
            if (text.Length > 0 && !word.Joined)
            {
                text.Append(' ');
            }

            text.Append(word.Text);
        }

        return text.ToString();
    }

    /// <summary>Two lines of about the same length when one is too short.</summary>
    private static string Wrap(string text, int width)
    {
        if (text.Length <= width)
        {
            return text;
        }

        var middle = text.Length / 2;
        var spaces = Enumerable.Range(1, text.Length - 2).Where(i => text[i] == ' ').ToList();
        if (spaces.Count > 0)
        {
            var at = spaces.MinBy(i => Math.Abs(i - middle));
            return text[..at] + "\n" + text[(at + 1)..];
        }

        return text.Any(TextMatcher.WithoutSpaces) ? text[..middle] + "\n" + text[middle..] : text;
    }
}
