using System.Globalization;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>What this server has to work with, to choose how many subtitles to work on at the same time.</summary>
/// <param name="Processors">Processor threads that Jellyfin may use.</param>
/// <param name="FreeMegabytes">Memory that is free now, or null when that isn't known.</param>
public sealed record Specs(int Processors, long? FreeMegabytes)
{
    /// <summary>More than this mostly makes the disks wait for each other.</summary>
    private const int Most = 4;

    /// <summary>Always left for Jellyfin and everything else.</summary>
    private const int LeaveMegabytes = 1024;

    /// <summary>How many at the same time, when the setting is Automatic.</summary>
    /// <param name="modelMegabytes">The size of the speech model, which each one loads.</param>
    public int Choose(int modelMegabytes)
    {
        // Each mostly waits for the disk or keeps one thread busy, so this leaves half of the processor alone. The graphics card
        // makes no difference: it does one at a time.
        var most = Math.Min(Most, Processors / 2);
        if (FreeMegabytes is { } free)
        {
            most = (int)Math.Min(most, (free - LeaveMegabytes) / ((modelMegabytes * 2) + 250));
        }

        return Math.Max(1, most);
    }

    /// <summary>Reads what is there now.</summary>
    public static Specs Read()
    {
        long? free = Number("/proc/meminfo", "MemAvailable:") / 1024;

        // A container can have less than the server.
        if (Number("/sys/fs/cgroup/memory.max") is { } limit && Number("/sys/fs/cgroup/memory.current") is { } used)
        {
            var files = Number("/sys/fs/cgroup/memory.stat", "inactive_file") ?? 0; // given back when it's needed
            var left = Math.Max(0, limit - used + files) / 1048576;
            free = free is null ? left : Math.Min(free.Value, left);
        }

        return new Specs(Environment.ProcessorCount, free);
    }

    private static long? Number(string path, string? name = null)
    {
        try
        {
            var line = File.ReadLines(path).FirstOrDefault(l => name is null || l.StartsWith(name, StringComparison.Ordinal));
            var value = line?[(name?.Length ?? 0)..].Trim().Split(' ')[0];
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null; // "max" is no limit
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
