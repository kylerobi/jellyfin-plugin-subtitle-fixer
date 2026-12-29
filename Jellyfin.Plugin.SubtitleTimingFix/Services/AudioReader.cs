using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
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

    /// <summary>
    /// Subtitles inside the video, as srt or ass. Jellyfin can do this too, but it keeps the result under a stream number that
    /// changes when a subtitle file is added, and then gives back another language.
    /// </summary>
    public Task<byte[]> SubtitlesAsync(string path, int streamIndex, bool styled, bool convert, CancellationToken cancellationToken)
        => RunAsync(
            path,
            [
                "-i", "file:" + path, "-map", "0:" + streamIndex.ToString(CultureInfo.InvariantCulture), "-vn", "-an", "-dn",
                "-c:s", convert ? "srt" : "copy", "-f", styled ? "ass" : "srt", "pipe:1"
            ],
            "The subtitles inside this video",
            true, // never save half of them
            TimeSpan.FromMinutes(20), // they are spread over the whole file
            cancellationToken);

    private Task<byte[]> RunAsync(string path, int streamIndex, double start, double length, string[] output, CancellationToken cancellationToken)
        => RunAsync(
            path,
            [
                "-ss", start.ToString("0.000", CultureInfo.InvariantCulture), "-t", length.ToString("0.000", CultureInfo.InvariantCulture),
                "-i", "file:" + path, "-map", "0:" + streamIndex.ToString(CultureInfo.InvariantCulture), "-vn", "-sn", "-dn",
                // Silence where the audio track starts late, so sample 0 is always the asked time.
                "-af", "aresample=async=1:first_pts=0", "-ac", "1", .. output, "pipe:1"
            ],
            "The audio of this video",
            false,
            TimeSpan.FromMinutes(3),
            cancellationToken);

    private async Task<byte[]> RunAsync(string path, string[] arguments, string what, bool whole, TimeSpan most, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(encoder.EncoderPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", .. arguments])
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
