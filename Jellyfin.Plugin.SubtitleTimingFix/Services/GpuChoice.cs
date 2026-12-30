using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>
/// Decides whether the graphics card or the processor turns speech into text. Listening takes only seconds, so starting up the
/// graphics card can cost more than it saves: "auto" times both once and keeps the faster one.
/// </summary>
public sealed class GpuChoice
{
    /// <summary>How long the processor is used after the first, second and any later crash in a row.</summary>
    private static readonly TimeSpan[] AfterCrash = [TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(7)];

    /// <summary>The same after an error that Jellyfin survived, such as the card being out of memory.</summary>
    private static readonly TimeSpan[] AfterError = [TimeSpan.FromMinutes(10), TimeSpan.FromHours(1), TimeSpan.FromDays(1)];

    /// <summary>A problem this long after the one before counts as the first again. Longer than the longest wait.</summary>
    private static readonly TimeSpan Forgotten = TimeSpan.FromDays(14);

    /// <summary>One use takes seconds. When it has gone on for this long, the card hangs.</summary>
    private static readonly TimeSpan Hanging = TimeSpan.FromMinutes(2);

    private static readonly Lock BusyLock = new();
    private static DateTime? _busySince;
    private static bool _stopping;

    private readonly Lock _lock = new();
    private readonly ILogger<GpuChoice> _logger;

    public GpuChoice(ILogger<GpuChoice> logger, IHostApplicationLifetime lifetime)
    {
        _logger = logger;
        lock (BusyLock)
        {
            _stopping = false;
            _busySince = null;
        }

        // Left over from before this start of Jellyfin.
        if (File.Exists(BusyPath))
        {
            var loading = File.ReadAllText(BusyPath) == Loading;
            Failed("Jellyfin stopped while the graphics card was in use, so the processor is used for now.", AfterCrash, loading);
            File.Delete(BusyPath);
        }

        lifetime.ApplicationStopping.Register(Stopping);
    }

    private const string Loading = "loading";

    private static string TimesPath => Path.Combine(Plugin.DataFolder, "speed.json");

    /// <summary>There while the graphics card is being used, so a driver crash that takes Jellyfin down is noticed after the restart.</summary>
    private static string BusyPath => Path.Combine(Plugin.DataFolder, "gpu-busy");

    /// <summary>What was measured, in seconds for starting up and listening to one clip, and how the graphics card failed.</summary>
    /// <param name="Model">The model it was measured with.</param>
    /// <param name="Gpu">Seconds on the graphics card.</param>
    /// <param name="Cpu">Seconds on the processor.</param>
    /// <param name="GpuProblem">What went wrong, until the card has worked again.</param>
    /// <param name="Failures">How many times in a row. Null in files from before the card was tried again by itself.</param>
    /// <param name="FailedAt">When it last went wrong.</param>
    /// <param name="RetryAt">When to try the card again. Null: right away.</param>
    /// <param name="AtLoading">Whether it went wrong while the drivers were loaded, so they may not be loaded until then.</param>
    public sealed record Speed(string Model, double? Gpu, double? Cpu, string? GpuProblem, int? Failures = null, DateTime? FailedAt = null, DateTime? RetryAt = null, bool AtLoading = false)
    {
        /// <summary>Whether the card has to be left alone for now. A clock that was set back doesn't make it wait longer.</summary>
        public bool Waiting() => GpuProblem is not null && RetryAt > DateTime.UtcNow && !(FailedAt > DateTime.UtcNow.AddMinutes(1));
    }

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
        return speed is null ? new Speed(model, null, null, null) : speed.Model == model ? speed : speed with { Model = model, Gpu = null, Cpu = null };
    }

    /// <summary>Whether to use the graphics card for the next clip.</summary>
    public bool UseGpu()
    {
        var speed = Read();
        return Plugin.Instance?.Configuration.Processor switch
        {
            "cpu" => false,
            _ when speed.Waiting() => false,
            "gpu" => true,
            _ => speed.Gpu is null || (speed.Cpu is not null && speed.Gpu < speed.Cpu)
        };
    }

    /// <summary>Whether both haven't been timed yet.</summary>
    public bool ShouldCompare() => Plugin.Instance?.Configuration.Processor is not ("cpu" or "gpu") && Read() is var speed && !speed.Waiting() && (speed.Gpu is null || speed.Cpu is null);

    /// <summary>Whether the graphics drivers may be loaded. Where only using them went wrong, they may.</summary>
    public bool MayLoad() => Plugin.Instance?.Configuration.Processor != "cpu" && Read() is var speed && !(speed.AtLoading && speed.Waiting());

    /// <summary>When the graphics card is tried again, for the settings page, or null when nothing is wrong or it isn't wanted.</summary>
    public object? Retry()
    {
        var speed = Read();
        return speed.GpuProblem is null || Plugin.Instance?.Configuration.Processor == "cpu"
            ? null
            : new { At = speed.Waiting() ? speed.RetryAt : null, Restart = SpeechEngine.NoGpu || (speed.AtLoading && speed.Waiting()) };
    }

    public void Measured(double card, double processor)
    {
        lock (_lock)
        {
            Write(Read() with { Gpu = card, Cpu = processor });
        }
    }

    /// <summary>The graphics card gave an error, so the processor is used for a while.</summary>
    public void Failed(Exception ex) => Failed("The graphics card couldn't be used: " + ex.Message, AfterError, false);

    /// <summary>The graphics card did its work, so an earlier problem is over. How often it failed is still remembered.</summary>
    public void Worked()
    {
        lock (_lock)
        {
            if (Read() is { GpuProblem: not null } speed && !speed.Waiting())
            {
                Write(speed with { GpuProblem = null, Failures = speed.Failures ?? 1, RetryAt = null, AtLoading = false });
                _logger.LogInformation("The graphics card works again");
            }
        }
    }

    /// <summary>Forgets what was measured and how often the graphics card failed, to try it again right away.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            Write(new Speed(ModelStore.Chosen.Id, null, null, Read().GpuProblem, 0));
        }
    }

    public static void MarkBusy(bool loading)
    {
        lock (BusyLock)
        {
            if (_stopping)
            {
                return; // Jellyfin may be ended at any moment now, which says nothing about the card
            }

            _busySince = DateTime.UtcNow;
            Directory.CreateDirectory(Plugin.DataFolder);
            File.WriteAllText(BusyPath, loading ? Loading : string.Empty);
        }
    }

    public static void ClearBusy()
    {
        lock (BusyLock)
        {
            _busySince = null;
            File.Delete(BusyPath);
        }
    }

    /// <summary>Jellyfin is being stopped or restarted. That's no crash, unless the card already hangs, which can be why.</summary>
    private static void Stopping()
    {
        lock (BusyLock)
        {
            _stopping = true;
            if (_busySince is { } since && DateTime.UtcNow - since < Hanging)
            {
                File.Delete(BusyPath);
            }
        }
    }

    private void Failed(string problem, TimeSpan[] waits, bool loading)
    {
        lock (_lock)
        {
            var speed = Read();
            if (speed.Waiting())
            {
                return; // something that was started before the problem
            }

            var now = DateTime.UtcNow;
            var before = speed.Failures ?? (speed.GpuProblem is null ? 0 : 1);
            var failures = speed.FailedAt is { } last && (now - last).Duration() > Forgotten ? 1 : before + 1;
            var wait = waits[Math.Min(failures, waits.Length) - 1];
            Write(new Speed(speed.Model, null, null, problem, failures, now, now + wait, loading));
            _logger.LogWarning("{Problem} Tried again in {Wait}", problem, wait);
        }
    }

    private void Write(Speed speed)
    {
        Directory.CreateDirectory(Plugin.DataFolder);
        File.WriteAllText(TimesPath + ".tmp", JsonSerializer.Serialize(speed));
        File.Move(TimesPath + ".tmp", TimesPath, true);
    }
}
