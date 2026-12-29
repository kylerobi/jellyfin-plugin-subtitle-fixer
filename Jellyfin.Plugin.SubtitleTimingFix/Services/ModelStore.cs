using System.Security.Cryptography;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whisper.net;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>A speech-to-text model that understands about 100 languages.</summary>
/// <param name="Id">Its name in the settings.</param>
/// <param name="Megabytes">Download size.</param>
/// <param name="Sha1">Checksum published by whisper.cpp.</param>
/// <param name="Heads">Preset for exact word times.</param>
public sealed record SpeechModel(string Id, int Megabytes, string Sha1, WhisperAlignmentHeadsPreset Heads);

/// <summary>Downloads the speech model the first time it's needed and keeps it in the plugin's data folder.</summary>
public sealed class ModelStore(IHttpClientFactory http, IHostApplicationLifetime lifetime, ILogger<ModelStore> logger)
{
    public static readonly SpeechModel[] Models =
    [
        new("tiny", 75, "bd577a113a864445d4c299885e0cb97d4ba92b5f", WhisperAlignmentHeadsPreset.Tiny),
        new("base", 142, "465707469ff3a37a2b9b8d8f89f2f99de7299dac", WhisperAlignmentHeadsPreset.Base),
        new("small", 466, "55356645c2b361a969dfd0ef2c5a50d530afd8d5", WhisperAlignmentHeadsPreset.Small)
    ];

    private readonly Lock _lock = new();
    private (string Id, Task<string> Task)? _download;

    /// <summary>Gets the download progress from 0 to 1, or null when nothing is downloading.</summary>
    public double? Progress { get; private set; }

    /// <summary>Gets why the last download failed, or null.</summary>
    public string? Error { get; private set; }

    public static SpeechModel Chosen => Models.FirstOrDefault(m => m.Id == Plugin.Instance?.Configuration.Model) ?? Models[1];

    /// <summary>The model's file here or, so it isn't downloaded twice, in Live Subtitles' folder. Null when it's in neither.</summary>
    public static string? Find(SpeechModel model) => new[] { PathOf(model), OtherPathOf(model) }.FirstOrDefault(File.Exists);

    private static string PathOf(SpeechModel model) => Path.Combine(Plugin.DataFolder, "models", $"ggml-{model.Id}.bin");

    private static string OtherPathOf(SpeechModel model) => Path.Combine(Path.GetDirectoryName(Plugin.DataFolder)!, "LiveSubtitles", "models", $"ggml-{model.Id}.bin");

    /// <summary>
    /// The model's file, downloaded first if needed. The download carries on when whoever asked for it stops waiting.
    /// </summary>
    public Task<string> Start(SpeechModel model)
    {
        var path = PathOf(model);
        lock (_lock)
        {
            if (Find(model) is { } there)
            {
                return Task.FromResult(there);
            }

            if (_download is { Task.IsCompleted: false } running)
            {
                if (running.Id == model.Id)
                {
                    return running.Task;
                }

                var next = AfterAsync(running.Task, model, path);
                _download = (model.Id, next);
                return next;
            }

            var task = Task.Run(() => DownloadAsync(model, path, lifetime.ApplicationStopping));
            _ = task.ContinueWith(t => t.Exception, TaskScheduler.Default); // shown on the settings page through Error
            _download = (model.Id, task);
            return task;
        }
    }

    private async Task<string> AfterAsync(Task before, SpeechModel model, string path)
    {
        await before.ContinueWith(t => t.Exception, TaskScheduler.Default).ConfigureAwait(false);
        return await DownloadAsync(model, path, lifetime.ApplicationStopping).ConfigureAwait(false);
    }

    private async Task<string> DownloadAsync(SpeechModel model, string path, CancellationToken cancellationToken)
    {
        Error = null;
        Progress = 0;
        // Live Subtitles may be downloading the same model right now.
        while (new FileInfo(OtherPathOf(model) + ".part") is { Exists: true } other && DateTime.UtcNow - other.LastWriteTimeUtc < TimeSpan.FromMinutes(1))
        {
            Progress = Math.Min(1, other.Length / (model.Megabytes * 1048576.0));
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }

        if (Find(model) is { } there)
        {
            Progress = null;
            return there;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = path + ".part";
        var origin = Environment.GetEnvironmentVariable("SUBTITLETIMINGFIX_TEST_MODELS") ?? "https://huggingface.co/ggerganov/whisper.cpp/resolve/main";
        try
        {
            logger.LogInformation("Downloading the {Model} speech model ({Size} MB)", model.Id, model.Megabytes);
            using var client = http.CreateClient(NamedClient.Default);
            client.Timeout = Timeout.InfiniteTimeSpan;
            using var response = await client.GetAsync($"{origin}/ggml-{model.Id}.bin", HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? (model.Megabytes * 1_000_000L);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                var target = File.Create(partial);
                await using (target.ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 17];
                    long done = 0;
                    while (true)
                    {
                        // A connection that stays silent for a minute is dead.
                        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        stalled.CancelAfter(TimeSpan.FromMinutes(1));
                        var read = await source.ReadAsync(buffer, stalled.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        sha.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        done += read;
                        Progress = Math.Min(1, (double)done / total);
                    }
                }
            }

            if (!string.Equals(Convert.ToHexString(sha.GetHashAndReset()), model.Sha1, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The downloaded speech model is damaged.");
            }

            File.Move(partial, path, true);
            return path;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            File.Delete(partial);
            Error = "The speech model couldn't be downloaded from huggingface.co.";
            logger.LogError(ex, "Couldn't download the {Model} speech model", model.Id);
            throw new IOException(Error, ex);
        }
        finally
        {
            Progress = null;
        }
    }
}
