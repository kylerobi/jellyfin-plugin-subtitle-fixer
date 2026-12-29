using Jellyfin.Plugin.SubtitleTimingFix.Services;

namespace Jellyfin.Plugin.SubtitleTimingFix.Listening;

/// <summary>A piece of sound to turn into text.</summary>
/// <param name="Start">When it starts, in seconds.</param>
/// <param name="Samples">The sound.</param>
/// <param name="Speech">When people talk in it, in seconds from its start.</param>
/// <param name="Hard">Whether it was cut while someone was talking, so its last words may be halves.</param>
public sealed record Piece(double Start, float[] Samples, IReadOnlyList<Speech> Speech, bool Hard)
{
    public double Length => Samples.Length / (double)SpeechEngine.SampleRate;
}

/// <summary>
/// Cuts sound that keeps coming in into pieces of a few seconds, in a pause where possible. Shorter pieces come out sooner but
/// are understood less well, because the speech model has less to go by.
/// </summary>
/// <param name="findSpeech">The voice detector.</param>
/// <param name="shortest">No piece is shorter than this many seconds, unless the sound stops or there's a long pause.</param>
/// <param name="longest">Someone who talks this many seconds without a pause is cut off.</param>
public sealed class SpeechCutter(Func<float[], IReadOnlyList<Speech>> findSpeech, double shortest, double longest)
{
    private const double Pause = 0.3;
    private const double Margin = 0.2;
    private const int Rate = SpeechEngine.SampleRate;

    private readonly List<float> _sound = [];
    private double _start;

    /// <summary>Gets up to where sound was added.</summary>
    public double End => _start + (_sound.Count / (double)Rate);

    /// <summary>Gets from where on sound hasn't been turned into text yet.</summary>
    public double Start => _start;

    /// <summary>Forgets what is left, to go on elsewhere.</summary>
    public void MoveTo(double start)
    {
        _sound.Clear();
        _start = start;
    }

    /// <summary>Adds sound that follows on the last. Small differences in time are rounding; larger ones are silence or a jump.</summary>
    public void Add(double start, float[] samples)
    {
        if (_sound.Count == 0)
        {
            _start = start;
        }

        var gap = start - End;
        if (gap is > 5 or < -5)
        {
            MoveTo(start);
        }
        else if (gap > 0.08)
        {
            _sound.AddRange(new float[(int)(gap * Rate)]);
        }
        else if (gap < -0.08)
        {
            samples = samples[Math.Min(samples.Length, (int)(-gap * Rate))..];
        }

        _sound.AddRange(samples);
    }

    /// <summary>The next piece, or null when there isn't enough sound yet.</summary>
    /// <param name="all">Nothing more is coming, so don't wait for it.</param>
    public Piece? Next(bool all = false)
    {
        while (true)
        {
            var length = Math.Min(_sound.Count / (double)Rate, longest);
            if (length < (all ? 0.3 : shortest))
            {
                return null;
            }

            var sound = _sound.GetRange(0, (int)(length * Rate)).ToArray();
            var speech = findSpeech(sound);
            if (speech.Count == 0)
            {
                Drop(all ? length : length - 0.5); // a word may just be starting
                continue;
            }

            if (speech[0].Start > 0.6)
            {
                Drop(speech[0].Start - Margin);
                continue;
            }

            // The latest pause that leaves a long enough piece.
            var full = length >= longest - 0.01;
            var cut = 0d;
            for (var i = 0; i < speech.Count; i++)
            {
                var next = i + 1 < speech.Count ? speech[i + 1].Start : length;
                if (next - speech[i].End >= Pause && (speech[i].End >= shortest || (i + 1 == speech.Count && next - speech[i].End > 1)))
                {
                    cut = Math.Min(next - 0.05, speech[i].End + Margin);
                }
            }

            var hard = false;
            if (cut == 0)
            {
                if (!full && !all)
                {
                    return null;
                }

                // Any small pause in the second half is better than the middle of a word.
                var small = speech.Where((s, i) => i > 0 && s.Start > longest / 2 && s.Start - speech[i - 1].End > 0.05).Select(s => s.Start - 0.03).ToList();
                hard = full && small.Count == 0 && speech[^1].End > length - 0.1;
                cut = full && small.Count > 0 ? small[^1] : length;
            }

            var count = Math.Min(sound.Length, (int)(cut * Rate));
            var piece = new Piece(_start, sound[..count], speech.Where(s => s.Start < cut).Select(s => new Speech(s.Start, Math.Min(s.End, cut))).ToList(), hard);
            Drop(cut);
            return piece;
        }
    }

    /// <summary>Puts back the end of a piece that was cut off, from this time on, so the next piece starts with it.</summary>
    public void PutBack(Piece piece, double from)
    {
        var at = Math.Clamp((int)((from - piece.Start) * Rate), 0, piece.Samples.Length);
        _sound.InsertRange(0, piece.Samples[at..]);
        _start -= (piece.Samples.Length - at) / (double)Rate;
    }

    private void Drop(double seconds)
    {
        var count = Math.Min(_sound.Count, (int)(seconds * Rate));
        _sound.RemoveRange(0, count);
        _start += count / (double)Rate;
    }
}
