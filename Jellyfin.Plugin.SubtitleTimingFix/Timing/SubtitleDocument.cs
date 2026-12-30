using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleTimingFix.Timing;

/// <summary>One subtitle line on screen. Times are in seconds.</summary>
/// <param name="Start">When it appears.</param>
/// <param name="End">When it goes away.</param>
/// <param name="Text">What it says, without styling.</param>
/// <param name="Spoken">False for signs, songs and sound descriptions, which don't follow the dialogue.</param>
/// <param name="SoundFirst">Starts with a sound or a name in brackets ("[sighs] Come in"), so the words may come later than the line.</param>
public sealed record Cue(double Start, double End, string Text, bool Spoken, bool SoundFirst = false);

/// <summary>
/// A text subtitle file (SRT, WebVTT, ASS or SSA) whose times can be moved. Only the times are rewritten: every other byte
/// stays as it was, whatever the file's encoding.
/// </summary>
public sealed partial class SubtitleDocument
{
    private readonly string _raw;
    private readonly Encoding _rawEncoding;
    private readonly int _preamble;
    private readonly byte[] _bytes;
    private readonly List<Stamp> _stamps = new();
    private readonly List<Cue> _cues = new();

    private SubtitleDocument(byte[] bytes)
    {
        _bytes = bytes;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            (_rawEncoding, _preamble) = (Encoding.Unicode, 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            (_rawEncoding, _preamble) = (Encoding.BigEndianUnicode, 2);
        }
        else
        {
            // One character per byte, so whatever isn't a time is written back exactly as it was read.
            (_rawEncoding, _preamble) = (Encoding.Latin1, 0);
        }

        _raw = _rawEncoding.GetString(bytes, _preamble, bytes.Length - _preamble);
    }

    private readonly record struct Stamp(int Index, int Length, double Seconds);

    /// <summary>Gets the lines in the order they appear on screen.</summary>
    public IReadOnlyList<Cue> Cues => _cues;

    /// <summary>Reads a subtitle file.</summary>
    /// <exception cref="FormatException">There are no times in it that this plugin can read.</exception>
    public static SubtitleDocument Parse(byte[] bytes)
    {
        var doc = new SubtitleDocument(bytes);
        if (EventsSection().IsMatch(doc._raw))
        {
            doc.ReadAss();
        }
        else
        {
            doc.ReadSrtOrVtt();
        }

        if (doc._cues.Count == 0)
        {
            throw new FormatException("No subtitle lines found.");
        }

        doc._cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        doc.LeaveOutRepeated();
        return doc;
    }

    /// <summary>The file with every time changed to <c>time * scale + offset</c>. Times before zero become zero.</summary>
    public byte[] Retime(double scale, double offset) => Retime(t => (t * scale) + offset);

    /// <summary>The file with every time changed. Times before zero become zero.</summary>
    public byte[] Retime(Func<double, double> change)
    {
        var sb = new StringBuilder(_raw.Length + 64);
        var at = 0;
        foreach (var stamp in _stamps)
        {
            sb.Append(_raw, at, stamp.Index - at);
            sb.Append(Format(_raw.AsSpan(stamp.Index, stamp.Length), Math.Max(0, change(stamp.Seconds))));
            at = stamp.Index + stamp.Length;
        }

        sb.Append(_raw, at, _raw.Length - at);
        var body = _rawEncoding.GetBytes(sb.ToString());
        if (_preamble == 0)
        {
            return body;
        }

        var result = new byte[_preamble + body.Length];
        Array.Copy(_bytes, result, _preamble);
        body.CopyTo(result, _preamble);
        return result;
    }

    private void ReadSrtOrVtt()
    {
        var matches = ArrowLine().Matches(_raw);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var start = AddStamp(m.Groups[1]);
            var end = AddStamp(m.Groups[2]);

            var from = _raw.IndexOf('\n', m.Index + m.Length);
            var limit = i + 1 < matches.Count ? matches[i + 1].Index : _raw.Length;
            if (from < 0 || from >= limit)
            {
                continue;
            }

            var body = _raw[(from + 1)..limit];
            foreach (Match inline in InlineTime().Matches(body))
            {
                // WebVTT karaoke-style times inside the text.
                AddStamp(inline.Groups[1], from + 1);
            }

            var blank = BlankLine().Match(body);
            AddCue(start, end, ToText(blank.Success ? body[..blank.Index] : body), false);
        }

        _stamps.Sort((a, b) => a.Index.CompareTo(b.Index));
    }

    private void ReadAss()
    {
        // Column order comes from the Format line of [Events]; these are the usual places.
        int startAt = 1, endAt = 2, styleAt = 3, textAt = 9;
        var inEvents = false;
        var lineStart = 0;
        while (lineStart < _raw.Length)
        {
            var lineEnd = _raw.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = _raw.Length;
            }

            var line = _raw.AsSpan(lineStart, lineEnd - lineStart);
            var trimmed = line.TrimStart("\u00EF\u00BB\u00BF\uFEFF \t");
            if (trimmed.StartsWith("["))
            {
                inEvents = trimmed.StartsWith("[events]", StringComparison.OrdinalIgnoreCase);
            }
            else if (inEvents && trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var columns = trimmed[7..].ToString().Split(',').Select(c => c.Trim().ToUpperInvariant()).ToList();
                if (columns.Contains("START") && columns.Contains("END") && columns.Contains("TEXT"))
                {
                    (startAt, endAt, styleAt, textAt) = (columns.IndexOf("START"), columns.IndexOf("END"), columns.IndexOf("STYLE"), columns.IndexOf("TEXT"));
                }
            }
            else if (inEvents && (trimmed.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("Comment:", StringComparison.OrdinalIgnoreCase)))
            {
                ReadAssLine(lineStart + line.IndexOf(':') + 1, lineEnd, startAt, endAt, styleAt, textAt, trimmed[0] is 'D' or 'd');
            }

            lineStart = lineEnd + 1;
        }

        _stamps.Sort((a, b) => a.Index.CompareTo(b.Index));
    }

    private void ReadAssLine(int from, int to, int startAt, int endAt, int styleAt, int textAt, bool shown)
    {
        // The text is the last column and may contain commas itself.
        var fields = new List<(int From, int To)>();
        var at = from;
        while (fields.Count < textAt)
        {
            var comma = _raw.IndexOf(',', at, to - at);
            if (comma < 0)
            {
                return;
            }

            fields.Add((at, comma));
            at = comma + 1;
        }

        if (startAt >= fields.Count || endAt >= fields.Count)
        {
            return;
        }

        var startField = AssTime().Match(_raw[fields[startAt].From..fields[startAt].To]);
        var endField = AssTime().Match(_raw[fields[endAt].From..fields[endAt].To]);
        if (!startField.Success || !endField.Success)
        {
            return;
        }

        var start = AddStamp(startField.Groups[1], fields[startAt].From);
        var end = AddStamp(endField.Groups[1], fields[endAt].From);
        if (!shown)
        {
            return;
        }

        var style = styleAt >= 0 && styleAt < fields.Count ? _raw[fields[styleAt].From..fields[styleAt].To] : string.Empty;
        var raw = _raw[at..to];
        AddCue(start, end, ToText(raw), SignStyle().IsMatch(style) || SignTags().IsMatch(raw));
    }

    private double AddStamp(Group g, int offset = 0)
    {
        var seconds = Seconds(g.ValueSpan);
        _stamps.Add(new Stamp(offset + g.Index, g.Length, seconds));
        return seconds;
    }

    private void AddCue(double start, double end, string text, bool sign)
    {
        var plain = AssBreak().Replace(Tags().Replace(text, string.Empty), "\n").Trim();
        if (plain.Length == 0 || end <= start)
        {
            return;
        }

        // [door closes], (sighs) and ♪ lyrics ♪ aren't dialogue; "[Anna] Come in" is, without the brackets.
        var music = plain.Contains('♪', StringComparison.Ordinal) || plain.Contains('♫', StringComparison.Ordinal) || plain.StartsWith('#');
        var said = SpeakerName().Replace(Described().Replace(plain, " "), string.Empty).Trim();
        var spoken = !sign && !music && said.Any(char.IsLetterOrDigit);
        _cues.Add(new Cue(start, end, spoken ? said : plain, spoken, plain.TrimStart('-', '–', ' ') is ['[' or '(' or '（' or '【', ..]));
    }

    /// <summary>
    /// TV captions often roll up: every line shows the one before it again, above the new one. Only the new one is said when
    /// the line appears. The same text can also be there twice, once more as an outline or for the next bit of an effect.
    /// </summary>
    private void LeaveOutRepeated()
    {
        const double Touching = 0.1;
        var shown = _cues.ToList();
        for (var i = 1; i < shown.Count; i++)
        {
            if (!shown[i].Spoken)
            {
                continue;
            }

            var text = shown[i].Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var said = 0;
            for (var j = i - 1; j >= 0 && j >= i - 4; j--)
            {
                if (shown[j].End < shown[i].Start - Touching || !shown[j].Spoken)
                {
                    continue;
                }

                // The longest end of the line before that this one starts with.
                var before = shown[j].Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                for (var n = Math.Min(before.Length, text.Length); n > said; n--)
                {
                    if (before.AsSpan(before.Length - n).SequenceEqual(text.AsSpan(0, n)))
                    {
                        said = n;
                    }
                }
            }

            if (said > 0)
            {
                _cues[i] = said == text.Length ? shown[i] with { Spoken = false } : shown[i] with { Text = string.Join('\n', text[said..]) };
            }
        }
    }

    /// <summary>The bytes behind a piece of the file as readable text.</summary>
    private string ToText(string raw)
    {
        if (_preamble > 0)
        {
            return raw;
        }

        try
        {
            return Utf8Strict.GetString(Encoding.Latin1.GetBytes(raw));
        }
        catch (DecoderFallbackException)
        {
            return raw;
        }
    }

    private static readonly UTF8Encoding Utf8Strict = new(false, true);

    private static double Seconds(ReadOnlySpan<char> stamp)
    {
        double total = 0;
        var part = 0;
        var i = 0;
        for (; i < stamp.Length && stamp[i] is not (',' or '.'); i++)
        {
            if (stamp[i] == ':')
            {
                total = (total + part) * 60;
                part = 0;
            }
            else
            {
                part = (part * 10) + (stamp[i] - '0');
            }
        }

        total += part;
        var scale = 0.1;
        for (i++; i < stamp.Length; i++, scale /= 10)
        {
            total += (stamp[i] - '0') * scale;
        }

        return total;
    }

    /// <summary>Writes a time the way the old one was written: same separator, digits and hours.</summary>
    private static string Format(ReadOnlySpan<char> old, double seconds)
    {
        var dot = old.IndexOfAny(',', '.');
        var decimals = old.Length - dot - 1;
        var colons = old.Count(':');
        var hourDigits = colons == 2 ? old.IndexOf(':') : 0;

        var unit = (long)Math.Pow(10, decimals);
        var ticks = (long)Math.Round(seconds * unit, MidpointRounding.AwayFromZero);
        var (whole, fraction) = Math.DivRem(ticks, unit);
        var hours = whole / 3600;
        var text = string.Create(CultureInfo.InvariantCulture, $"{whole / 60 % 60:00}:{whole % 60:00}") + old[dot] + fraction.ToString(CultureInfo.InvariantCulture).PadLeft(decimals, '0');
        return hours > 0 || hourDigits > 0
            ? hours.ToString(CultureInfo.InvariantCulture).PadLeft(Math.Max(hourDigits, colons == 2 ? 1 : 2), '0') + ":" + text
            : text;
    }

    [GeneratedRegex(@"^(?:\u00EF\u00BB\u00BF|\uFEFF)?[ \t]*\[events\]", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex EventsSection();

    [GeneratedRegex(@"^[ \t]*((?:[0-9]{1,4}:)?[0-9]{1,2}:[0-9]{1,2}[,.][0-9]{1,3})[ \t]*-{1,2}>[ \t]*((?:[0-9]{1,4}:)?[0-9]{1,2}:[0-9]{1,2}[,.][0-9]{1,3})", RegexOptions.Multiline)]
    private static partial Regex ArrowLine();

    [GeneratedRegex(@"<((?:[0-9]{1,4}:)?[0-9]{2}:[0-9]{2}\.[0-9]{3})>")]
    private static partial Regex InlineTime();

    [GeneratedRegex(@"^[ \t]*\r?\n", RegexOptions.Multiline)]
    private static partial Regex BlankLine();

    [GeneratedRegex(@"^[ \t]*([0-9]{1,4}:[0-9]{1,2}:[0-9]{1,2}[.,][0-9]{1,3})[ \t]*$")]
    private static partial Regex AssTime();

    [GeneratedRegex(@"<[^<>]{0,200}>|\{[^{}]*\}")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\\[Nnh]")]
    private static partial Regex AssBreak();

    [GeneratedRegex(@"\[[^\[\]]*\]|\([^()]*\)|（[^（）]*）|【[^【】]*】")]
    private static partial Regex Described();

    [GeneratedRegex(@"^[ \t]*[-–—]*[ \t]*[\p{Lu}][\p{Lu}0-9 .'#-]{1,30}:(?=\s|$)|^[ \t]*[-–—]+[ \t]*", RegexOptions.Multiline)]
    private static partial Regex SpeakerName();

    [GeneratedRegex(@"\b(?:signs?|songs?|op|ed|opening|ending|titles?|karaoke|kara|lyrics?|credits?|romaji|kanji|typeset(?:ting)?|ts)\b|[_ -](?:op|ed)[0-9]*$|^(?:op|ed)[0-9]", RegexOptions.IgnoreCase)]
    private static partial Regex SignStyle();

    [GeneratedRegex(@"\\(?:pos|move|org|clip|iclip|p[1-9]|k[of]?[0-9]|K[0-9])")]
    private static partial Regex SignTags();
}
