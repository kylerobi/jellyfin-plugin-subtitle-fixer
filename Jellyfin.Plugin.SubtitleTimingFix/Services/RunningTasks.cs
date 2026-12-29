using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>
/// Shows work that this plugin does by itself under Jellyfin's running tasks: the task runs as long as the work does, with
/// its progress, and stopping one stops the other. Started from Jellyfin's list of tasks, it starts the work.
/// </summary>
public abstract class RunningTask(IHostApplicationLifetime lifetime) : IScheduledTask
{
    private volatile bool _follow;

    public abstract string Name { get; }

    public abstract string Key { get; }

    public abstract string Description { get; }

    public string Category => "Subtitle Timing Fix";

    /// <summary>Gets a value indicating whether there is work to show.</summary>
    internal abstract bool Busy { get; }

    /// <summary>Gets how far it is, from 0 to 100.</summary>
    protected abstract double Percent { get; }

    /// <summary>Gets a value indicating whether the last work was stopped before it was done.</summary>
    protected abstract bool Stopped { get; }

    /// <summary>None: an administrator can add a schedule.</summary>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    /// <summary>The next run only shows work that is already going on, and starts none.</summary>
    internal void Follow() => _follow = true;

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var follow = _follow;
        _follow = false;
        if (!Busy)
        {
            if (follow)
            {
                return; // it was done before this got its turn
            }

            if (!SpeechEngine.Supported)
            {
                throw new PlatformNotSupportedException("This plugin can only listen to audio when Jellyfin runs on Linux (x64 or arm64).");
            }

            Start();
        }

        var told = false;
        while (Busy)
        {
            progress.Report(Percent);
            if (cancellationToken.IsCancellationRequested && !told)
            {
                if (lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    break; // not stopped by a person, so it carries on after the restart
                }

                told = true;
                Stop();
            }

            // Also waits for the last ones to end after a stop.
            await Task.Delay(told ? 200 : 1000, told ? CancellationToken.None : cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (Stopped)
        {
            throw new OperationCanceledException(); // on the plugin's own page
        }
    }

    protected abstract void Start();

    protected abstract void Stop();
}

/// <summary>Shows a sync of a season, a show or everything.</summary>
public sealed class SyncTask(BulkSync sync, IHostApplicationLifetime lifetime) : RunningTask(lifetime)
{
    public override string Name => "Sync subtitles";

    public override string Key => "SubtitleTimingFixSync";

    public override string Description => "Runs while Subtitle Timing Fix syncs a season, a show or everything. When you start it here, it carries on with a stopped sync, or checks all new and changed subtitles in the library.";

    internal override bool Busy => sync.Busy;

    protected override double Percent => sync.Percent;

    protected override bool Stopped => sync.WasStopped;

    protected override void Start()
    {
        if (sync.Resume() is not null)
        {
            sync.Start(null, false, false, true, Guid.Empty);
        }
    }

    protected override void Stop() => sync.Stop();
}

/// <summary>Shows Try all again.</summary>
public sealed class RetryTask(FixQueue queue, IHostApplicationLifetime lifetime) : RunningTask(lifetime)
{
    public override string Name => "Try unmatched subtitles again";

    public override string Key => "SubtitleTimingFixRetry";

    public override string Description => "Tries all subtitles again that Subtitle Timing Fix couldn't match. The same as Try all again on its settings page.";

    internal override bool Busy => queue.Retry is { Running: true };

    protected override double Percent => queue.Retry is { Total: > 0 } run ? 100.0 * run.Done / run.Total : 0;

    protected override bool Stopped => queue.Retry is { Stopped: true };

    protected override void Start() => queue.RetryAll(Guid.Empty);

    protected override void Stop() => queue.StopRetry();
}

/// <summary>Starts those tasks when there is something to show.</summary>
public sealed class TaskStarter(ITaskManager tasks) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                foreach (var worker in tasks.ScheduledTasks) // empty until Jellyfin has started
                {
                    if (worker.State == TaskState.Idle && worker.ScheduledTask is RunningTask { Busy: true } task)
                    {
                        task.Follow();
                        _ = tasks.Execute(worker, new TaskOptions());
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is stopping.
        }
    }
}
