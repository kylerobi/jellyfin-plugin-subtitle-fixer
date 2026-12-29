using System.Runtime.CompilerServices;
using Jellyfin.Plugin.SubtitleTimingFix.Services;

namespace Jellyfin.Plugin.SubtitleTimingFix.Timing;

/// <summary>How subtitle times should change: new time = old time * Scale + Offset.</summary>
/// <param name="Scale">Speed difference (1 = none).</param>
/// <param name="Offset">Seconds to add.</param>
/// <param name="ByWords">True when lines were recognized, false when the pattern of speech was used.</param>
/// <param name="SecondsHeard">How much audio was turned into text or checked for voices.</param>
/// <param name="Points">Set when the difference changes along the video: how far to move there, evenly in between. Replaces Scale and Offset.</param>
public sealed record Alignment(double Scale, double Offset, bool ByWords, double SecondsHeard, IReadOnlyList<ShiftPoint>? Points = null)
{
    /// <summary>The new time.</summary>
    public double Apply(double time)
    {
        if (Points is null)
        {
            return (time * Scale) + Offset;
        }

        if (time <= Points[0].Time)
        {
            return time + Points[0].Offset;
        }

        for (var i = 1; i < Points.Count; i++)
        {
            var (a, b) = (Points[i - 1], Points[i]);
            if (time < b.Time)
            {
                return time + a.Offset + ((b.Offset - a.Offset) * (time - a.Time) / (b.Time - a.Time));
            }
        }

        return time + Points[^1].Offset;
    }

    /// <summary>How far a time moves.</summary>
    public double Off(double time) => Apply(time) - time;
}

/// <summary>How far to move the subtitles at one place.</summary>
/// <param name="Time">The time in the subtitle file.</param>
/// <param name="Offset">Seconds to add there.</param>
public readonly record struct ShiftPoint(double Time, double Offset);

/// <summary>The subtitles couldn't be matched to the audio. The message is shown to the user.</summary>
public class NoMatchException(string message) : Exception(message);

/// <summary>Much was heard clearly, in several places, and none of it is in the subtitles.</summary>
/// <param name="heard">What was heard at each place.</param>
public sealed class OtherVideoException(IReadOnlyList<IReadOnlyList<HeardWord>> heard) : NoMatchException("Nothing that was heard in this video is in these subtitles. They seem to be for another video.")
{
    public IReadOnlyList<IReadOnlyList<HeardWord>> Heard => heard;
}

/// <summary>There is too little text to match, by the plugin or by hand.</summary>
public sealed class TooFewLinesException() : NoMatchException("These subtitles have too few spoken lines to match.");

/// <summary>What the aligner needs to know about a video.</summary>
/// <param name="Duration">Length in seconds, or 0 if unknown.</param>
/// <param name="SpeechLanguage">Two-letter code for the audio, or "auto".</param>
/// <param name="CompareWords">Whether the subtitles may be in the language that is spoken.</param>
/// <param name="ReadAudio">Reads 16 kHz samples: start and length in seconds.</param>
/// <param name="SameLanguage">Whether the subtitles are surely in the language that is spoken.</param>
/// <param name="Written">Two-letter code for the subtitles, or null when unknown.</param>
/// <param name="Learned">Gets the language that is spoken, when that wasn't known and turned out to be another one than the subtitles'.</param>
/// <param name="Many">One of many that nobody looks at: try the speech pattern first, which is several times faster, and only trust it when it's the same all through the video.</param>
public sealed record AlignRequest(double Duration, string SpeechLanguage, bool CompareWords, Func<double, double, CancellationToken, Task<float[]>> ReadAudio, bool Many = false, bool SameLanguage = false, string? Written = null, Action<string>? Learned = null);

/// <summary>
/// Works out how far off subtitles are while listening to as little audio as possible: a sentence near the start, another
/// near the end to make sure the difference stays the same, and more only when those aren't clear.
/// </summary>
public sealed class Aligner(SpeechEngine engine, Action<string>? log = null)
{
    private const double Clip = 30;

    /// <summary>In how many parts the speech pattern is compared: few first, spread over the video, and more each time it isn't clear.</summary>
    private static readonly int[] Steps = [2, 4, 8, 14];

    /// <summary>Differences this small between the start and the end are measuring noise.</summary>
    private const double Same = 0.45;

    /// <summary>A change up to this much is spread evenly when it isn't known where it happens.</summary>
    private const double Uneven = 1.5;

    /// <summary>Knowing where the difference changes to this many seconds is enough.</summary>
    private const double Narrow = 60;

    /// <summary>In a stretch up to this long, the place can be found by when people talk.</summary>
    private const double Findable = 900;

    /// <summary>How many more places to listen at when the difference changes along the video.</summary>
    private const int MostBetween = 24;

    /// <summary>Seconds of audio turned into text between the start and the end after which it settles for what it knows.</summary>
    private const double MostHeard = 900;

    /// <summary>Lines of scenes the video doesn't have, as a share of all lines, that may be left over.</summary>
    private const double MostExtra = 0.12;

    /// <summary>The speech pattern needs at least this many lines to go by.</summary>
    private const int MinLines = 20;

    private const string Unmatched = "The plugin couldn't match these subtitles to what is said in this video.";

    /// <summary>This many words in half a minute are clear speech, and not a guess at music or noise.</summary>
    private const int Clearly = 45;

    private readonly List<(IReadOnlyList<HeardWord> Words, float[] Clip)> _missing = [];
    private bool _recognized;

    /// <summary>Whether part of the video didn't fit what the speech pattern found.</summary>
    private bool _disagree;

    private double _heard;

    /// <summary>Where voices were looked for, and when someone talks there. In order, and never overlapping.</summary>
    private readonly List<Listened> _voices = [];

    /// <summary>The parts that the speech pattern was compared in, where they start (silent ones too), and what came out per part.</summary>
    private readonly List<Listened> _parts = [];
    private readonly List<double> _tried = [];
    private readonly Dictionary<(double Start, double Scale), (double[] Overlap, double[] Starts)> _signs = [];

    /// <summary>How many places had clear words in another language than the subtitles'.</summary>
    private int _foreign;

    /// <summary>Whether that is so.</summary>
    private bool Foreign => _foreign >= 2;

    public async Task<Alignment> AlignAsync(IReadOnlyList<Cue> cues, AlignRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await FindAsync(cues, request, cancellationToken).ConfigureAwait(false);
        }
        catch (NoMatchException) when (request.SameLanguage && !_recognized && _missing.Count >= 3 && cues.Count(c => c.Spoken) >= 60)
        {
            // A wrong language in the video's file would look the same: this is asked for words that aren't spoken.
            foreach (var (_, clip) in _missing.TakeLast(2))
            {
                var spoken = await engine.LanguageAsync(clip, cancellationToken).ConfigureAwait(false);
                if (spoken != request.SpeechLanguage)
                {
                    log?.Invoke($"The audio is marked as {request.SpeechLanguage} but sounds like {spoken}");
                    throw new NoMatchException("The plugin couldn't match these subtitles. The audio may be in another language than the video's file says.");
                }
            }

            throw new OtherVideoException(_missing.ConvertAll(m => m.Words));
        }
    }

    private async Task<Alignment> FindAsync(IReadOnlyList<Cue> cues, AlignRequest request, CancellationToken cancellationToken)
    {
        var spoken = cues.Where(c => c.Spoken).ToList();
        if (spoken.Count < 5)
        {
            throw new TooFewLinesException();
        }

        if (request.Many)
        {
            // In a film, a few words take less reading than the last two steps of the speech pattern.
            var words = request.CompareWords && engine.CanRead;
            NoMatchException? changes = null;
            int[][] rounds = words && request.SameLanguage ? [[2, 4], [8, 14]] : [Steps];
            foreach (var steps in rounds)
            {
                if (await BySpeechAsync(spoken, request, steps, cancellationToken).ConfigureAwait(false) is { } fits)
                {
                    return (_disagree ? await InStretchesAsync(spoken, request, cancellationToken).ConfigureAwait(false) : null) ?? fits;
                }

                try
                {
                    if (words && steps == rounds[0] && await ByWordsAsync(spoken, request, cancellationToken).ConfigureAwait(false) is { } found)
                    {
                        return found;
                    }
                }
                catch (NoMatchException ex)
                {
                    changes = ex; // the difference isn't the same everywhere, which may still be found by when people talk
                }
            }

            return await InStretchesAsync(spoken, request, cancellationToken).ConfigureAwait(false) ?? throw changes ?? new NoMatchException(Unmatched);
        }

        if (request.CompareWords && engine.CanRead)
        {
            var words = await ByWordsAsync(spoken, request, cancellationToken).ConfigureAwait(false);
            if (words is not null)
            {
                return words;
            }
        }

        var same = await BySpeechAsync(spoken, request, Steps, cancellationToken).ConfigureAwait(false);
        if (same is not null && !_disagree)
        {
            return same;
        }

        return await InStretchesAsync(spoken, request, cancellationToken).ConfigureAwait(false) ?? same ?? throw new NoMatchException(Unmatched);
    }

    /// <summary>
    /// By the speech pattern when the difference jumps, as when the subtitles were made for a version with other scenes or breaks.
    /// Looks for voices in the whole video, which costs little, unless many words were clear and none was in the subtitles.
    /// </summary>
    private async Task<Alignment?> InStretchesAsync(List<Cue> cues, AlignRequest request, CancellationToken cancellationToken)
    {
        const double Part = 240;
        var length = request.Duration > 0 ? request.Duration : cues[^1].End + 60;
        if (cues.Count < 2 * MinLines || length is < 600 or > 4 * 3600 || (request.SameLanguage && _missing.Count >= 3))
        {
            return null;
        }

        var all = await VoicesAsync(0, length, request, cancellationToken).ConfigureAwait(false);
        var parts = new List<Listened>();
        for (var start = 0.0; start < all.Length - 10; start += Part)
        {
            parts.Add(SpeechTimer.Piece(all, start, Part));
        }

        if (parts.Count == 0 || SpeechTimer.AcrossJumps(parts, cues, 120, log) is not { } stretches)
        {
            return null;
        }

        var shifts = new List<ShiftPoint> { new(0, stretches[0].Offset) };
        var extra = 0;
        for (var i = 1; i < stretches.Count; i++)
        {
            // Which minute it is in is known, give or take one; the exact place is between two lines.
            var (a, b) = (stretches[i - 1], stretches[i]);
            var from = Math.Max(shifts[^1].Time, a.To - Math.Max(a.Offset, b.Offset) - 100);
            var to = a.To - Math.Min(a.Offset, b.Offset) + 100;
            var inside = cues.Where(c => c.Start >= from && c.Start <= to).ToList();
            if (inside.Count < 2)
            {
                // Nothing is said around there, so any moment is right.
                shifts.Add(new ShiftPoint(from + 0.001, a.Offset));
                shifts.Add(new ShiftPoint(from + 0.002, b.Offset));
                continue;
            }

            if (await JumpAsync(inside, a.Offset, b.Offset, request, cancellationToken).ConfigureAwait(false) is not var (last, next, between) || (extra += between) > cues.Count * MostExtra)
            {
                return null;
            }

            log?.Invoke(FormattableString.Invariant($"Jumps {b.Offset - a.Offset:+0.00;-0.00} s between {last.End:0.0} and {next.Start:0.0} s, {between} lines too many"));
            shifts.Add(new ShiftPoint(last.End, a.Offset));
            shifts.Add(new ShiftPoint(Math.Max(next.Start, last.End + 0.001), b.Offset));
        }

        return new Alignment(1, stretches[0].Offset, false, _heard, shifts);
    }

    private async Task<Alignment?> ByWordsAsync(List<Cue> cues, AlignRequest request, CancellationToken cancellationToken)
    {
        var first = cues[0].Start;
        var span = cues[^1].Start - first;
        var start = await FindNearAsync(cues, request, [first, first + (span * 0.12), first + (span * 0.25), first + (span * 0.4)], cancellationToken).ConfigureAwait(false);
        if (start is null)
        {
            return null;
        }

        if (span < 150)
        {
            return new Alignment(1, start.Offset, true, _heard);
        }

        var last = cues[^1].Start + start.Offset;
        var end = await FindNearAsync(cues, request, [last - (span * 0.1), last - (span * 0.2), last - (span * 0.32)], cancellationToken).ConfigureAwait(false);
        if (end is null || end.SubtitleTime - start.SubtitleTime < 60)
        {
            // One clear match is what was asked for. The speech pattern would only be a weaker second opinion.
            return start.Lines >= 4 ? new Alignment(1, start.Offset, true, _heard) : null;
        }

        var drift = end.Offset - start.Offset;
        if (Math.Abs(drift) <= Same)
        {
            return new Alignment(1, (start.Offset + end.Offset) / 2, true, _heard);
        }

        // Growing steadily: made for another film speed. The middle has to fit too, since a cut looks the same from the ends.
        var distance = end.SubtitleTime - start.SubtitleTime;
        var scale = SpeechTimer.Scales.MinBy(s => Math.Abs(((s - 1) * distance) - drift));
        if (Math.Abs((scale - 1) * distance) > Same && Math.Abs(((scale - 1) * distance) - drift) <= Same)
        {
            var offset = (start.Offset + start.SubtitleTime + end.Offset + end.SubtitleTime - (scale * (start.SubtitleTime + end.SubtitleTime))) / 2;
            var center = ((start.SubtitleTime + end.SubtitleTime) / 2 * scale) + offset;
            var middle = await FindNearAsync(cues, request, [center, center - (span * 0.1), center + (span * 0.1)], cancellationToken).ConfigureAwait(false);
            if (middle is not null && Math.Abs((middle.SubtitleTime * scale) + offset - middle.SubtitleTime - middle.Offset) <= Same)
            {
                return new Alignment(scale, offset, true, _heard);
            }
        }

        if (await AlongAsync(cues, request, start, end, cancellationToken).ConfigureAwait(false) is { } along)
        {
            return along;
        }

        throw new NoMatchException(FormattableString.Invariant($"These subtitles are for a different version of this video: they are off by {start.Offset:0.0} s near the start and {end.Offset:0.0} s near the end, and it isn't clear where that changes."));
    }

    /// <summary>
    /// The difference isn't the same everywhere: the video plays at an unusual speed, or a moment was cut or added. Listens
    /// at more places in between until it's known how the difference changes, and moves every line by what fits there.
    /// </summary>
    private async Task<Alignment?> AlongAsync(List<Cue> cues, AlignRequest request, MatchPoint start, MatchPoint end, CancellationToken cancellationToken)
    {
        var points = new List<MatchPoint> { start, end };
        var silent = new HashSet<MatchPoint>(); // nothing was recognized between this one and the next
        var most = _heard + MostHeard; // what was heard before doesn't count: a sync checks for voices in much more audio first
        for (var tries = 0; tries < MostBetween && _heard < most; tries++)
        {
            // The longest stretch where the difference changes, and that can still be made shorter.
            var i = Enumerable.Range(0, points.Count - 1)
                .Where(n => !silent.Contains(points[n]) && points[n + 1].SubtitleTime - points[n].SubtitleTime > Narrow && Math.Abs(points[n + 1].Offset - points[n].Offset) > Same)
                .OrderByDescending(n => points[n + 1].SubtitleTime - points[n].SubtitleTime)
                .DefaultIfEmpty(-1).First();
            if (i < 0)
            {
                break;
            }

            var (a, b) = (points[i], points[i + 1]);
            var length = b.SubtitleTime - a.SubtitleTime;
            var center = (a.SubtitleTime + a.Offset + b.SubtitleTime + b.Offset) / 2;
            var found = await FindNearAsync(cues, request, [center, center - (length * 0.2), center + (length * 0.2)], cancellationToken, Math.Clamp(length * 0.4, Clip + 5, 150),
                m => m.SubtitleTime > a.SubtitleTime + 8 && m.SubtitleTime < b.SubtitleTime - 8).ConfigureAwait(false);
            if (found is null)
            {
                silent.Add(a);
            }
            else
            {
                points.Insert(i + 1, found);
            }
        }

        // One place that disagrees with everything around it was misheard, or is too short to matter.
        for (var i = points.Count - 1; i >= 0 && points.Count > 2; i--)
        {
            var before = i > 0 && !Changes(points[i - 1], points[i]);
            var after = i < points.Count - 1 && !Changes(points[i], points[i + 1]);
            var rest = i == 0 ? !Changes(points[1], points[2]) : i == points.Count - 1 ? !Changes(points[i - 2], points[i - 1]) : !Changes(points[i - 1], points[i + 1]);
            if (!before && !after && rest)
            {
                points.RemoveAt(i);
            }
        }

        log?.Invoke("Along the video: " + string.Join(", ", points.Select(p => FormattableString.Invariant($"{p.SubtitleTime:0} s {p.Offset:+0.00;-0.00}"))));
        if (points.Max(p => p.Offset) - points.Min(p => p.Offset) <= Same)
        {
            return new Alignment(1, Numbers.Median(points.Select(p => p.Offset)), true, _heard);
        }

        var shifts = new List<ShiftPoint>();
        var extra = 0;
        for (var i = 0; i < points.Count; i++)
        {
            shifts.Add(new ShiftPoint(points[i].SubtitleTime, points[i].Offset));
            if (i == points.Count - 1 || !Changes(points[i], points[i + 1]))
            {
                continue;
            }

            var (a, b) = (points[i], points[i + 1]);
            var jump = b.Offset - a.Offset;
            var inside = cues.Where(c => c.Start >= a.SubtitleTime - 5 && c.Start <= b.SubtitleTime + 5).ToList();
            if (b.SubtitleTime - a.SubtitleTime > Findable || inside.Count < 2)
            {
                if (Math.Abs(jump) > Uneven)
                {
                    return null; // too many lines would end up wrong
                }

                continue; // little by little, so nothing is off by more than a part of it
            }

            if (await JumpAsync(inside, a.Offset, b.Offset, request, cancellationToken).ConfigureAwait(false) is not var (last, next, between) || (extra += between) > cues.Count * MostExtra)
            {
                return null;
            }

            log?.Invoke(FormattableString.Invariant($"Jumps {jump:+0.00;-0.00} s between {last.End:0.0} and {next.Start:0.0} s, {between} lines too many"));
            shifts[^1] = new ShiftPoint(Math.Min(a.SubtitleTime, last.End), a.Offset);
            shifts.Add(new ShiftPoint(last.End, a.Offset));
            shifts.Add(new ShiftPoint(Math.Max(next.Start, last.End + 0.001), b.Offset));
        }

        return new Alignment(1, start.Offset, true, _heard, shifts);

        static bool Changes(MatchPoint a, MatchPoint b) => Math.Abs(a.Offset - b.Offset) > Same;
    }

    /// <summary>
    /// Finds the two lines between which the difference jumps: lines before it should appear when someone starts talking with
    /// the first difference, and lines after it with the second. Pauses are preferred, since cuts are rarely in mid-sentence.
    /// When the video lacks a scene, its lines are left over between the two, and end up squeezed into the cut.
    /// </summary>
    private async Task<(Cue Last, Cue Next, int Between)?> JumpAsync(List<Cue> lines, double before, double after, AlignRequest request, CancellationToken cancellationToken)
    {
        var from = Math.Max(0, lines[0].Start + Math.Min(before, after) - 3);
        var voices = await VoicesAsync(from, lines[^1].Start + Math.Max(before, after) + 3 - from, request, cancellationToken).ConfigureAwait(false);
        var starts = voices.Speech.Select(s => s.Start).ToList();
        double Miss(Cue line, double offset) => starts.Count == 0 ? 0 : Math.Min(0.8, starts.Min(s => Math.Abs(s - line.Start - offset)));

        // What all lines up to one cost with the first difference, and all from one on with the second.
        var first = new double[lines.Count];
        var second = new double[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            first[i] = Miss(lines[i], before) + (i > 0 ? first[i - 1] : 0);
        }

        for (var i = lines.Count - 1; i >= 0; i--)
        {
            second[i] = Miss(lines[i], after) + (i < lines.Count - 1 ? second[i + 1] : 0);
        }

        var best = (Last: -1, Next: -1, Cost: double.MaxValue);
        for (var i = 0; i < lines.Count - 1; i++)
        {
            for (var next = i + 1; next < lines.Count; next++)
            {
                // What's left of the pause in the video. The subtitles were made for a cut there, so they have a pause too.
                var pause = lines[next].Start + after - lines[i].End - before;
                if (lines[next].Start + after > lines[i].Start + before + 0.3)
                {
                    var cost = first[i] + second[next] + ((next - i - 1) * 0.6) - (Math.Clamp(Math.Min(pause, lines[i + 1].Start - lines[i].End), -4, 4) * 0.15);
                    if (cost < best.Cost)
                    {
                        best = (i, next, cost);
                    }

                    if (pause > 0)
                    {
                        break; // leaving out more only makes sense until the lines fit
                    }
                }
            }
        }

        return best.Last < 0 ? null : (lines[best.Last], lines[best.Next], best.Next - best.Last - 1);
    }

    /// <summary>Listens around these times in the audio, one after the other, until a line is recognized.</summary>
    private async Task<MatchPoint?> FindNearAsync(List<Cue> cues, AlignRequest request, double[] times, CancellationToken cancellationToken, double look = 150, Func<MatchPoint, bool>? fits = null)
    {
        var unclear = new List<double>();
        foreach (var time in times)
        {
            if (Foreign)
            {
                return null; // the words can't be in the subtitles
            }

            if (await MostTalkAsync(engine, request, look == 150 ? time - 15 : time - (look / 2), look, _voices, cancellationToken).ConfigureAwait(false) is not var (at, clip)
                || unclear.Any(t => Math.Abs(t - at) < 10))
            {
                continue;
            }

            var words = await WordsAsync(engine, request, at, clip, cancellationToken).ConfigureAwait(false);
            _heard += Clip;
            var match = TextMatcher.Find(words, cues);
            log?.Invoke(FormattableString.Invariant($"Listened at {at:0} s: {words.Count} words, ") + (match is null ? "no clear match" : FormattableString.Invariant($"{match.Lines} lines, {match.Offset:+0.00;-0.00} s")));
            _recognized |= match is not null;
            if (match is null && words.Count >= Clearly)
            {
                _missing.Add((words, clip.ToArray()));

                // One place could be a song or a guest. After two, more listening is no use.
                if (!_recognized && request is { SpeechLanguage: "auto", Written: { } written } && engine.Language is { } spoken && spoken != written && ++_foreign == 2)
                {
                    request.Learned?.Invoke(spoken);
                    log?.Invoke($"Spoken is {spoken}, not {written}");
                }
            }

            if (match is not null && fits?.Invoke(match) != false)
            {
                return match;
            }

            unclear.Add(at);
        }

        return null;
    }

    /// <summary>What is said around a time in the video, with times in the video. Empty when nobody talks clearly there.</summary>
    public static async Task<IReadOnlyList<HeardWord>> HearAsync(SpeechEngine engine, AlignRequest request, double time, CancellationToken cancellationToken)
    {
        if (await MostTalkAsync(engine, request, time, 150, [], cancellationToken).ConfigureAwait(false) is not var (at, clip))
        {
            return [];
        }

        var words = await WordsAsync(engine, request, at, clip, cancellationToken).ConfigureAwait(false);
        return words.Count >= Clearly ? words : [];
    }

    /// <summary>The half minute with the most talking. Checking for voices costs almost nothing.</summary>
    private static async Task<(double At, Memory<float> Clip)?> MostTalkAsync(SpeechEngine engine, AlignRequest request, double from, double look, List<Listened> voices, CancellationToken cancellationToken)
    {
        from = Clamp(from, request.Duration - look);
        if (voices.Find(v => v.Start <= from && v.Start + v.Length >= from + look) is { } known)
        {
            // Voices were looked for here already, so only the half minute itself has to be read.
            var there = SpeechTimer.Piece(known, from, look).Speech;
            if (there.Count == 0)
            {
                return null;
            }

            var begins = Most(there, from);
            return (begins, await request.ReadAudio(begins, Math.Min(Clip, from + look - begins), cancellationToken).ConfigureAwait(false));
        }

        var samples = await request.ReadAudio(from, look, cancellationToken).ConfigureAwait(false);
        var speech = engine.FindSpeech(samples);
        if (speech.Count == 0)
        {
            return null;
        }

        var at = Most(speech, 0);
        var begin = Math.Min(samples.Length, (int)(at * SpeechEngine.SampleRate));
        return (from + at, samples.AsMemory(begin, Math.Min(samples.Length - begin, (int)(Clip * SpeechEngine.SampleRate))));

        static double Most(IReadOnlyList<Speech> speech, double first)
            => speech.Select(s => Math.Max(first, s.Start - 0.4)).MaxBy(t => speech.Sum(s => Math.Max(0, Math.Min(s.End, t + Clip) - Math.Max(s.Start, t))));
    }

    /// <summary>When someone talks in this stretch of the video. Only reads what wasn't looked at before.</summary>
    private async Task<Listened> VoicesAsync(double from, double length, AlignRequest request, CancellationToken cancellationToken)
    {
        const double Part = 240;
        const double Margin = 1; // the detector needs a moment to notice that someone is talking
        var to = from + length;
        for (var at = from; at < to - 0.05;)
        {
            if (_voices.Find(v => v.Start <= at + 0.05 && v.Start + v.Length > at + 0.05) is { } known)
            {
                at = known.Start + known.Length;
                continue;
            }

            var end = Math.Min(Math.Min(to, at + Part), _voices.Where(v => v.Start > at).Select(v => v.Start).DefaultIfEmpty(to).First());
            var start = Math.Max(0, at - Margin);
            var samples = await request.ReadAudio(start, end + Margin - start, cancellationToken).ConfigureAwait(false);
            var read = start + (samples.Length / (double)SpeechEngine.SampleRate);
            var stops = read < end - 0.05; // the end of the audio
            end = Math.Min(end, read);
            if (end - at > 0.05)
            {
                Remember(SpeechTimer.Piece(new Listened(start, read - start, engine.FindSpeech(samples).Select(s => new Speech(s.Start + start, s.End + start)).ToList()), at, end - at));
                _heard += end - at;
            }

            if (stops)
            {
                to = Math.Max(from, Math.Min(to, end));
                break;
            }

            at = end;
        }

        // Someone who talks across a border is still talking.
        var speech = new List<Speech>();
        foreach (var s in _voices.SelectMany(v => v.Speech))
        {
            if (speech.Count > 0 && s.Start - speech[^1].End < 0.1)
            {
                speech[^1] = speech[^1] with { End = Math.Max(s.End, speech[^1].End) };
            }
            else
            {
                speech.Add(s);
            }
        }

        return SpeechTimer.Piece(new Listened(from, to - from, speech), from, to - from);
    }

    /// <summary>Keeps where people talk, without what was known already.</summary>
    private void Remember(Listened part)
    {
        var i = _voices.FindIndex(v => v.Start > part.Start);
        i = i < 0 ? _voices.Count : i;
        var from = i > 0 ? Math.Max(part.Start, _voices[i - 1].Start + _voices[i - 1].Length) : part.Start;
        var to = i < _voices.Count ? Math.Min(part.Start + part.Length, _voices[i].Start) : part.Start + part.Length;
        if (to - from > 0.05)
        {
            _voices.Insert(i, SpeechTimer.Piece(part, from, to - from));
        }
    }

    private static async Task<List<HeardWord>> WordsAsync(SpeechEngine engine, AlignRequest request, double at, Memory<float> clip, CancellationToken cancellationToken)
        => (await engine.ReadAsync(clip, request.SpeechLanguage, cancellationToken).ConfigureAwait(false)).Select(w => w with { Start = w.Start + at }).ToList();

    /// <summary>By the speech pattern, in more parts each time it isn't clear. Null when it never is.</summary>
    private async Task<Alignment?> BySpeechAsync(List<Cue> cues, AlignRequest request, int[] steps, CancellationToken cancellationToken)
    {
        var first = cues[0].Start;
        var last = cues[^1].End;
        var length = request.Duration > 0 ? request.Duration : last + 60;
        const double Part = 240;

        if (cues.Count < MinLines)
        {
            return null; // never clear, see IsClear, so listening is no use
        }

        foreach (var count in steps)
        {
            var from = Clamp(first - 30, length - Part);
            var to = Math.Max(from, Clamp(last - Part + 30, length - Part));
            var starts = new List<double>();
            for (var i = 0; i < count; i++)
            {
                var start = from + ((to - from) * i / (count - 1));
                if (!_tried.Concat(starts).Any(t => Math.Abs(t - start) < Part * 0.9))
                {
                    starts.Add(start);
                }
            }

            _tried.AddRange(starts);
            await foreach (var (start, samples) in AheadAsync(starts, Part, request, cancellationToken).ConfigureAwait(false))
            {
                var speech = engine.FindSpeech(samples).Select(s => new Speech(s.Start + start, s.End + start)).ToList();
                var part = new Listened(start, samples.Length / (double)SpeechEngine.SampleRate, speech);
                _heard += part.Length;
                Remember(part);
                if (speech.Sum(s => s.End - s.Start) >= 10)
                {
                    // Music, credits and the end of the file say nothing.
                    _parts.Add(part);
                }
            }

            if (_parts.Count == 0 || starts.Count == 0)
            {
                continue;
            }

            var fit = SpeechTimer.Fit(_parts, cues, 120, false, _signs);
            log?.Invoke(FormattableString.Invariant($"Speech pattern over {_parts.Count} parts: x{fit.Scale:0.#####} {fit.Offset:+0.00;-0.00} s, score {fit.Score:0.00}, lead {fit.Lead:0.0}, {fit.Agreeing} agree, {fit.Lines} lines"));
            if (IsClear(fit, _parts.Count) && (!request.Many || fit.Agreeing >= Math.Ceiling(_parts.Count * 0.75)))
            {
                _disagree = fit.Agreeing < _parts.Count && fit.Scale == 1;
                return new Alignment(fit.Scale, fit.Offset, false, _heard);
            }
        }

        return null;
    }

    /// <summary>Reads these parts of the audio. While one is checked for voices, the next is read already.</summary>
    private static async IAsyncEnumerable<(double Start, float[] Samples)> AheadAsync(List<double> starts, double length, AlignRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Task<float[]>? next = null;
        try
        {
            for (var i = 0; i < starts.Count; i++)
            {
                var now = next ?? request.ReadAudio(starts[i], length, cancellationToken);
                next = i + 1 < starts.Count ? request.ReadAudio(starts[i + 1], length, cancellationToken) : null;
                yield return (starts[i], await now.ConfigureAwait(false));
            }
        }
        finally
        {
            if (next is not null)
            {
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); // stopped halfway
            }
        }
    }

    // Subtitles of other films reached a score of 5.3 and a lead of 2.1 at most (92 tries).
    internal static bool IsClear(SpeechFit fit, int parts)
        => fit.Lines >= MinLines // a few lines can fit in many places
            && ((fit.Score >= 6 && fit.Lead >= 2.5 && fit.Agreeing >= Math.Max(1, (int)Math.Ceiling(parts * 0.4)))
                || (fit.Score >= 5.6 && fit.Lead >= 2.2 && parts >= 2 && fit.Agreeing == parts));

    private static double Clamp(double time, double max) => Math.Max(0, max > 0 ? Math.Min(time, max) : time);
}
