using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.SubtitleTimingFix.Timing;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>Reads short pieces of a video's audio, and the subtitles inside it, with Jellyfin's own ffmpeg. Of the audio, only the part that is needed is read from the disk.</summary>
public sealed class AudioReader(IMediaEncoder encoder, ILogger<AudioReader> logger)
{
    /// <summary>16 kHz mono samples. Shorter than asked for at the end of the video.</summary>
    public async Task<float[]> SamplesAsync(string path, int streamIndex, double start, double length, CancellationToken cancellationToken)
    {
        var bytes = await RunAsync(path, streamIndex, start, length, ["-ar", "16000", "-f", "f32le"], cancellationToken).ConfigureAwait(false);
        return MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, bytes.Length / 4 * 4)).ToArray();
    }

    /// <summary>A piece to play in the browser.</summary>
    public Task<byte[]> Mp3Async(string path, int streamIndex, double start, double length, CancellationToken cancellationToken)
        => RunAsync(path, streamIndex, start, length, ["-ar", "44100", "-c:a", "libmp3lame", "-b:a", "96k", "-write_xing", "0", "-f", "mp3"], cancellationToken);

    /// <summary>A small piece of the video with its sound, in a form that every browser plays.</summary>
    public Task<byte[]> ClipAsync(string path, int videoIndex, int? audioIndex, double start, double length, CancellationToken cancellationToken)
    {
        string[] sound = audioIndex is { } index
            ? ["-map", "0:" + index.ToString(CultureInfo.InvariantCulture), "-af", "aresample=async=1:first_pts=0", "-ac", "2", "-ar", "44100", "-c:a", "aac", "-b:a", "96k"]
            : [];
        return RunAsync(
            encoder.EncoderPath,
            path,
            [
                "-nostdin", "-ss", start.ToString("0.000", CultureInfo.InvariantCulture), "-t", length.ToString("0.000", CultureInfo.InvariantCulture),
                "-i", "file:" + path, "-map", "0:" + videoIndex.ToString(CultureInfo.InvariantCulture), .. sound, "-sn", "-dn",
                "-vf", "fps=24,scale=-2:360,format=yuv420p", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28",
                "-map_metadata", "-1", "-map_chapters", "-1", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1"
            ],
            "This part of the video",
            false,
            TimeSpan.FromMinutes(2),
            cancellationToken);
    }

    /// <summary>
    /// Subtitles inside the video, as srt or ass. Jellyfin can do this too, but it keeps the result under a stream number that
    /// changes when a subtitle file is added, and then gives back another language.
    /// </summary>
    public Task<byte[]> SubtitlesAsync(string path, int streamIndex, bool styled, bool convert, CancellationToken cancellationToken)
        => RunAsync(
            encoder.EncoderPath,
            path,
            [
                "-nostdin", "-i", "file:" + path, "-map", "0:" + streamIndex.ToString(CultureInfo.InvariantCulture), "-vn", "-an", "-dn",
                "-c:s", convert ? "srt" : "copy", "-f", styled ? "ass" : "srt", "pipe:1"
            ],
            "The subtitles inside this video",
            true, // never save half of them
            TimeSpan.FromMinutes(20), // they are spread over the whole file
            cancellationToken);

    /// <summary>When picture subtitles inside the video (Blu-ray, DVD) are on screen. What they say isn't read.</summary>
    public async Task<IReadOnlyList<Cue>> PictureTimesAsync(string path, int streamIndex, CancellationToken cancellationToken)
    {
        var bytes = await RunAsync(
            encoder.ProbePath,
            path,
            ["-select_streams", streamIndex.ToString(CultureInfo.InvariantCulture), "-show_entries", "packet=pts_time,duration_time,size", "-of", "csv=p=0:nk=1", "-i", "file:" + path],
            "The subtitles inside this video",
            true,
            TimeSpan.FromMinutes(20),
            cancellationToken).ConfigureAwait(false);
        return PictureTimes(System.Text.Encoding.ASCII.GetString(bytes));
    }

    /// <summary>Reads ffprobe's list of packets. On Blu-rays a tiny packet clears the screen; DVDs give how long each picture stays.</summary>
    internal static IReadOnlyList<Cue> PictureTimes(string packets)
    {
        const int Clears = 60;
        var cues = new List<Cue>();
        double? shown = null;
        void End(double time)
        {
            if (shown is { } start && time > start)
            {
                cues.Add(new Cue(start, Math.Min(time, start + 10), string.Empty, true));
            }

            shown = null;
        }

        foreach (var line in packets.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(',');
            if (fields.Length < 3 || !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var time)
                || !int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
            {
                continue;
            }

            End(time);
            if (size > Clears)
            {
                shown = time;
                if (double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var length) && length > 0.2)
                {
                    End(time + length);
                }
            }
        }

        End(double.MaxValue);
        return cues;
    }

    private Task<byte[]> RunAsync(string path, int streamIndex, double start, double length, string[] output, CancellationToken cancellationToken)
        => RunAsync(
            encoder.EncoderPath,
            path,
            [
                "-nostdin", "-ss", start.ToString("0.000", CultureInfo.InvariantCulture), "-t", length.ToString("0.000", CultureInfo.InvariantCulture),
                "-i", "file:" + path, "-map", "0:" + streamIndex.ToString(CultureInfo.InvariantCulture), "-vn", "-sn", "-dn",
                // Silence where the audio track starts late, so sample 0 is always the asked time.
                "-af", "aresample=async=1:first_pts=0", "-ac", "1", .. output, "pipe:1"
            ],
            "The audio of this video",
            false,
            TimeSpan.FromMinutes(3),
            cancellationToken);

    private async Task<byte[]> RunAsync(string program, string path, string[] arguments, string what, bool whole, TimeSpan most, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (string[])["-hide_banner", "-loglevel", "error", .. arguments])
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg didn't start.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(most);
        try
        {
            using var result = new MemoryStream();
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.StandardOutput.BaseStream.CopyToAsync(result, limit.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 && (whole || result.Length == 0))
            {
                logger.LogError("{What} couldn't be read from {Path}: {Error}", what, path, await errors.ConfigureAwait(false));
                throw new IOException(what + " couldn't be read.");
            }

            return result.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException(what + " took too long to read.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
        }
    }
}
