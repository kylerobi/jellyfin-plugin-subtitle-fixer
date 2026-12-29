using System.Diagnostics;
using System.Globalization;

namespace Jellyfin.Plugin.SubtitleTimingFix.Listening;

/// <summary>How busy the graphics card or the processor is, from 0 to 1, as far as that can be read from here.</summary>
public static class ServerLoad
{
    /// <summary>How busy the graphics card is, or else the processor. Null when that can't be read.</summary>
    public static async Task<double?> NowAsync(bool card, CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("SUBTITLETIMINGFIX_TEST_LOAD") is { Length: > 0 } test)
        {
            // A file with the number, so a test can change it.
            return double.TryParse(await File.ReadAllTextAsync(test, cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture, out var value) ? value : null;
        }

        return await (card ? GraphicsAsync(cancellationToken) : ProcessorAsync(cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// The busiest part of the graphics card, or null when that can't be read. NVIDIA and AMD tell it for the whole card. Intel's
    /// driver only tells it for each program, and only for programs of the same user: Jellyfin's own, so its transcodes.
    /// </summary>
    private static async Task<double?> GraphicsAsync(CancellationToken cancellationToken)
    {
        var found = new List<double>();
        if (File.Exists("/dev/nvidiactl") && await NvidiaAsync(cancellationToken).ConfigureAwait(false) is { } nvidia)
        {
            found.Add(nvidia);
        }

        var before = Engines();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            if (Amd() is { } amd)
            {
                found.Add(amd / 6); // it changes from moment to moment, so this makes the average
            }
        }

        var total = found.Count > 0 ? found.Sum() : (double?)null;
        var seconds = watch.Elapsed.TotalSeconds;
        var after = Engines();
        if (after.Count > 0)
        {
            var most = after.GroupBy(e => (e.Key.Card, e.Key.Engine))
                .Select(g => g.Sum(e => before.TryGetValue(e.Key, out var b) ? Used(b, e.Value, seconds) : 0))
                .Max();
            total = Math.Max(total ?? 0, most);
        }

        return total is { } t ? Math.Clamp(t, 0, 1) : null;
    }

    /// <summary>The whole processor.</summary>
    private static async Task<double?> ProcessorAsync(CancellationToken cancellationToken)
    {
        var before = Ticks();
        await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        var after = Ticks();
        return before is { } b && after is { } a && a.All > b.All ? 1 - ((double)(a.Idle - b.Idle) / (a.All - b.All)) : null;
    }

    private static double Used(Engine before, Engine after, double seconds)
        => after.Total > 0 ? (after.Total > before.Total ? (after.Busy - before.Busy) / (double)(after.Total - before.Total) / after.Count : 0)
            : (after.Busy - before.Busy) / 1e9 / seconds / after.Count;

    /// <param name="Busy">Time or cycles it has worked.</param>
    /// <param name="Total">All cycles there were, or 0 when Busy is in nanoseconds.</param>
    /// <param name="Count">How many of these the card has.</param>
    private readonly record struct Engine(long Busy, long Total, int Count);

    /// <summary>What the kernel says each program had the card do, for every program that may be looked at.</summary>
    private static Dictionary<(string Card, string Client, string Engine), Engine> Engines()
    {
        var all = new Dictionary<(string, string, string), Engine>();
        foreach (var process in Folders("/proc").Where(p => char.IsAsciiDigit(Path.GetFileName(p)[0])))
        {
            foreach (var handle in Entries(Path.Combine(process, "fd")))
            {
                try
                {
                    if (new FileInfo(handle).LinkTarget?.StartsWith("/dev/dri/", StringComparison.Ordinal) != true)
                    {
                        continue;
                    }

                    Parse(File.ReadAllLines(Path.Combine(process, "fdinfo", Path.GetFileName(handle))), all);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The program ended or closed it.
                }
            }
        }

        return all;
    }

    private static void Parse(string[] lines, Dictionary<(string, string, string), Engine> all)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line.StartsWith("drm-", StringComparison.Ordinal))
            {
                values[line[4..colon]] = line[(colon + 1)..].Trim().Split(' ')[0];
            }
        }

        long Number(string name) => values.TryGetValue(name, out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
        var card = values.GetValueOrDefault("pdev", string.Empty);
        if (!values.TryGetValue("client-id", out var client))
        {
            return;
        }

        foreach (var name in values.Keys)
        {
            // i915 and amdgpu count nanoseconds, xe counts cycles.
            if (name.StartsWith("engine-", StringComparison.Ordinal) && !name.StartsWith("engine-capacity-", StringComparison.Ordinal))
            {
                all[(card, client, name[7..])] = new Engine(Number(name), 0, (int)Math.Max(1, Number("engine-capacity-" + name[7..])));
            }
            else if (name.StartsWith("cycles-", StringComparison.Ordinal) && Number("total-" + name) is > 0 and var total)
            {
                all[(card, client, name[7..])] = new Engine(Number(name), total, (int)Math.Max(1, Number("engine-capacity-" + name[7..])));
            }
        }
    }

    private static double? Amd()
    {
        double? most = null;
        foreach (var card in Folders("/sys/class/drm").Where(c => !Path.GetFileName(c).Contains('-', StringComparison.Ordinal)))
        {
            try
            {
                var path = Path.Combine(card, "device", "gpu_busy_percent");
                if (File.Exists(path) && int.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, out var percent))
                {
                    most = Math.Max(most ?? 0, percent / 100.0);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Some cards only tell it while they're awake.
            }
        }

        return most;
    }

    private static async Task<double?> NvidiaAsync(CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("nvidia-smi") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--query-gpu=utilization.gpu,utilization.encoder,utilization.decoder");
        info.ArgumentList.Add("--format=csv,noheader,nounits");
        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var text = await process.StandardOutput.ReadToEndAsync(limit.Token).ConfigureAwait(false);
                var numbers = text.Split([',', '\n'], StringSplitOptions.TrimEntries)
                    .Select(n => int.TryParse(n, CultureInfo.InvariantCulture, out var percent) ? percent / 100.0 : -1).Where(n => n >= 0).ToList();
                return numbers.Count > 0 ? numbers.Max() : null;
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null; // not in this container
        }
    }

    private static (long Idle, long All)? Ticks()
    {
        try
        {
            var numbers = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
                .Select(n => long.Parse(n, CultureInfo.InvariantCulture)).ToList();
            return (numbers[3] + numbers[4], numbers.Sum());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string[] Folders(string path) => List(path, Directory.GetDirectories);

    private static string[] Entries(string path) => List(path, Directory.GetFileSystemEntries);

    private static string[] List(string path, Func<string, string[]> read)
    {
        try
        {
            return read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
