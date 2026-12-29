using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>
/// Decides whether the graphics card or the processor turns speech into text. Listening takes only seconds, so starting up the
/// graphics card can cost more than it saves: "auto" times both once and keeps the faster one.
/// </summary>
public sealed class GpuChoice
{
    private readonly ILogger<GpuChoice> _logger;

    public GpuChoice(ILogger<GpuChoice> logger)
    {
        _logger = logger;
        if (File.Exists(BusyPath))
        {
            // Left over from before this start of Jellyfin.
            Write(new Speed(ModelStore.Chosen.Id, null, null, "Jellyfin stopped while the graphics card was in use, so the processor is used from now on."));
            File.Delete(BusyPath);
            _logger.LogWarning("Jellyfin stopped while the graphics card was in use. Subtitle Timing Fix uses the processor from now on");
        }
    }

    private static string TimesPath => Path.Combine(Plugin.DataFolder, "speed.json");

    /// <summary>There while the graphics card is being used, so a driver crash that takes Jellyfin down is noticed after the restart.</summary>
    private static string BusyPath => Path.Combine(Plugin.DataFolder, "gpu-busy");

    /// <summary>What was measured, in seconds for starting up and listening to one clip.</summary>
    public sealed record Speed(string Model, double? Gpu, double? Cpu, string? GpuProblem);

    /// <summary>What was measured with the chosen model.</summary>
    public Speed Read()
    {
        var model = ModelStore.Chosen.Id;
        Speed? speed = null;
        try
        {
            speed = File.Exists(TimesPath) ? JsonSerializer.Deserialize<Speed>(File.ReadAllText(TimesPath)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogDebug(ex, "Couldn't read the measured speeds");
        }

        // A problem with the driver concerns every model; times only the one they were measured with.
        return speed?.Model == model ? speed : new Speed(model, null, null, speed?.GpuProblem);
    }

    /// <summary>Whether to use the graphics card for the next clip.</summary>
    public bool UseGpu()
    {
        var speed = Read();
        return Plugin.Instance?.Configuration.Processor switch
        {
            "cpu" => false,
            _ when speed.GpuProblem is not null => false,
            "gpu" => true,
            _ => speed.Gpu is null || (speed.Cpu is not null && speed.Gpu < speed.Cpu)
        };
    }

    /// <summary>Whether subtitles made while someone watches use the graphics card. Its start-up time doesn't matter there.</summary>
    public bool MayUseGpu() => Plugin.Instance?.Configuration.Processor != "cpu" && Read().GpuProblem is null;

    /// <summary>Whether both haven't been timed yet.</summary>
    public bool ShouldCompare() => Plugin.Instance?.Configuration.Processor is not ("cpu" or "gpu") && Read() is { GpuProblem: null } speed && (speed.Gpu is null || speed.Cpu is null);

    public void Write(Speed speed)
    {
        Directory.CreateDirectory(Plugin.DataFolder);
        File.WriteAllText(TimesPath + ".tmp", JsonSerializer.Serialize(speed));
        File.Move(TimesPath + ".tmp", TimesPath, true);
    }

    /// <summary>Forgets what was measured and any problem, to try the graphics card again.</summary>
    public void Reset()
    {
        File.Delete(TimesPath);
        File.Delete(BusyPath);
    }

    public static void MarkBusy()
    {
        Directory.CreateDirectory(Plugin.DataFolder);
        File.WriteAllText(BusyPath, string.Empty);
    }

    public static void ClearBusy() => File.Delete(BusyPath);
}
