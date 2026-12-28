using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>Reads short pieces of a video's audio with Jellyfin's own ffmpeg. Only the part that is needed is read from the disk.</summary>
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

    private async Task<byte[]> RunAsync(string path, int streamIndex, double start, double length, string[] output, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(encoder.EncoderPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        string[] arguments =
        [
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-ss", start.ToString("0.000", CultureInfo.InvariantCulture), "-t", length.ToString("0.000", CultureInfo.InvariantCulture),
            "-i", "file:" + path, "-map", "0:" + streamIndex.ToString(CultureInfo.InvariantCulture), "-vn", "-sn", "-dn",
            // Silence where the audio track starts late, so sample 0 is always the asked time.
            "-af", "aresample=async=1:first_pts=0", "-ac", "1", .. output, "pipe:1"
        ];
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg didn't start.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            using var result = new MemoryStream();
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.StandardOutput.BaseStream.CopyToAsync(result, limit.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 && result.Length == 0)
            {
                logger.LogError("ffmpeg couldn't read the audio of {Path}: {Error}", path, await errors.ConfigureAwait(false));
                throw new IOException("The audio of this video couldn't be read.");
            }

            return result.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("Reading the audio of this video took too long.");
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
