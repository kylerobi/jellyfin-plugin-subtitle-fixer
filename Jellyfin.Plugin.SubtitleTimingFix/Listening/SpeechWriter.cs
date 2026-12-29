using System.Diagnostics;
using Jellyfin.Plugin.SubtitleTimingFix.Services;

namespace Jellyfin.Plugin.SubtitleTimingFix.Listening;

/// <summary>What came of one piece of sound.</summary>
/// <param name="Start">When it starts.</param>
/// <param name="Length">How long it is.</param>
/// <param name="Seconds">How long it took to turn it into text.</param>
/// <param name="Lines">The subtitles.</param>
public sealed record Made(double Start, double Length, double Seconds, IReadOnlyList<Line> Lines);

/// <summary>Turns sound that keeps coming in into subtitles.</summary>
/// <param name="engine">The speech engine now.</param>
/// <param name="language">Two-letter code of the language that is spoken, or null to find out.</param>
/// <param name="hurry">Whether the sound comes in as it's said, so waiting for more of it takes time.</param>
public sealed class SpeechWriter(Func<SpeechEngine> engine, string? language, bool hurry)
{
    /// <summary>The longest piece of sound when it's in a hurry, in seconds.</summary>
    public const double LongestInHurry = 6;

    private readonly SpeechCutter _cutter = new(samples => engine().FindSpeech(samples), hurry ? 2.5 : 5, hurry ? LongestInHurry : 12);
    private readonly List<string> _guesses = [];
    private string? _language = language;

    /// <summary>Gets from where on sound hasn't been turned into subtitles yet.</summary>
    public double Start => _cutter.Start;

    public void MoveTo(double start) => _cutter.MoveTo(start);

    public void Add(double start, float[] samples) => _cutter.Add(start, samples);

    /// <summary>The next few subtitles, or null when there isn't enough sound for them yet.</summary>
    /// <param name="all">Nothing more is coming, so don't wait for it.</param>
    /// <param name="cancellationToken">Stops it.</param>
    public async Task<Made?> NextAsync(bool all, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        if (_cutter.Next(all) is not { } piece)
        {
            return null;
        }

        IReadOnlyList<Line> lines = [];
        if (piece.Speech.Sum(s => s.End - s.Start) >= 0.25)
        {
            // Silence after it helps with short ones.
            var samples = new float[Math.Max(piece.Samples.Length + (SpeechEngine.SampleRate / 2), SpeechEngine.SampleRate * 2)];
            piece.Samples.CopyTo(samples, 0);
            var heard = await engine().WriteAsync(samples, _language ?? "auto", cancellationToken).ConfigureAwait(false);

            // The first language it hears three times stays; guessing again each time makes it switch on names and songs.
            if (_language is null && heard.Words.Count >= 3)
            {
                _guesses.Add(heard.Language);
                _language = _guesses.GroupBy(g => g).FirstOrDefault(g => g.Count() >= 3)?.Key;
            }

            lines = Write(piece, heard.Words);
        }

        return new Made(piece.Start, piece.Length, watch.Elapsed.TotalSeconds, lines);
    }

    private IReadOnlyList<Line> Write(Piece piece, IReadOnlyList<SpokenWord> heard)
    {
        // Words outside the times when someone talks are made up from noise.
        var words = heard.Select(w => w with { Time = Math.Clamp(w.Time, 0, piece.Length) })
            .Where(w => piece.Speech.Any(s => w.Time > s.Start - 0.7 && w.Time < s.End + 0.5)).ToList();
        if (words.Count == 0 || Listening.Lines.MadeUp(words, piece.Speech.Sum(s => s.End - s.Start)))
        {
            return [];
        }

        // Now and then the speech model stops halfway. Then the rest is listened to again.
        var last = words[^1].Time;
        if (piece.Speech.Sum(s => Math.Max(0, s.End - Math.Max(s.Start, last + 0.8))) > 1.2)
        {
            _cutter.PutBack(piece, piece.Start + last + 0.35);
            return Listening.Lines.Make(words.Select(w => w with { Time = piece.Start + w.Time }).ToList(), piece.Start + last + 0.6);
        }

        if (piece.Hard)
        {
            // The last word or two may be cut off, so the next piece says them again.
            var keep = words.FindLastIndex(w => w.Time < piece.Length - 1) + 1;
            if (keep > 0 && keep < words.Count && words[keep].Time > piece.Length / 2)
            {
                _cutter.PutBack(piece, piece.Start + words[keep].Time - 0.1);
                words = words[..keep];
            }

            words[^1] = words[^1] with { Text = words[^1].Text.TrimEnd('.', '-', '…') is { Length: > 0 } text ? text : words[^1].Text };
        }

        return Listening.Lines.Make(words.Select(w => w with { Time = piece.Start + w.Time }).ToList(), piece.Start + (piece.Hard ? words[^1].Time + 0.6 : piece.Speech[^1].End));
    }
}
