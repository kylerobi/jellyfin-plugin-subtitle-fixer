using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>An administrator's request to check many videos.</summary>
/// <param name="Id">Marks the changes it makes, so they can be undone together.</param>
/// <param name="ItemId">A series or season, or null for everything.</param>
/// <param name="Name">What the administrator sees.</param>
/// <param name="Embedded">Also check subtitles inside the videos.</param>
/// <param name="Again">Also check subtitles that were checked before and haven't changed since.</param>
/// <param name="Wait">Wait while someone is watching.</param>
/// <param name="UserId">Who asked.</param>
public sealed record SyncRequest(Guid Id, Guid? ItemId, string Name, bool Embedded, bool Again, bool Wait, Guid UserId);

/// <summary>How far a sync is. Counts are subtitles, Position and Total are videos.</summary>
public sealed class SyncProgress
{
    public required SyncRequest Request { get; init; }

    public int Total { get; set; }

    /// <summary>Gets or sets how many from the start of the list are done.</summary>
    public int Position { get; set; }

    /// <summary>Gets or sets the ones after that which are done too, because several are checked at the same time.</summary>
    public HashSet<int> Ahead { get; set; } = [];

    public int Moved { get; set; }

    public int OnTime { get; set; }

    public int NoMatch { get; set; }

    public int Skipped { get; set; }

    public int Problems { get; set; }

    /// <summary>Gets or sets the time spent on videos, without waiting.</summary>
    public double Seconds { get; set; }

    /// <summary>Gets or sets how many videos really had to be listened to.</summary>
    public int Listened { get; set; }

    public DateTime? Finished { get; set; }

    public bool Stopped { get; set; }
}

/// <summary>
/// Checks all episodes of a season or show, or everything, a few subtitles at a time, and new videos when that's turned on. Carries on after a restart of Jellyfin.
/// Single fixes that people ask for meanwhile are done in between.
/// </summary>
public sealed class BulkSync(
    SubtitleStore store,
    FixQueue queue,
    ModelStore models,
    ILibraryManager library,
    ISessionManager sessions,
    ILogger<BulkSync> logger) : BackgroundService
{
    /// <summary>
    /// Subtitles closer than this are left alone. Nobody complained about them, and measuring isn't exact: moving a file
    /// that is fine would only make it worse.
    /// </summary>
    public const double Least = 1;

    private const int MostWaiting = 100;

    /// <summary>New videos wait this long after the last change to them, so that copying and reading them has finished.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(int.TryParse(Environment.GetEnvironmentVariable("SUBTITLETIMINGFIX_TEST_SETTLE"), out var minutes) ? minutes : 2);

    /// <summary>A subtitle file that shows up later counts as new when it was written this recently.</summary>
    private static readonly TimeSpan Recent = TimeSpan.FromDays(3);

    private static readonly JsonSerializerOptions Json = new();
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _signal = new(0);
    private bool _modelFailed;
    private Saved _saved = new(null, [], null);
    private List<Guid> _items = [];
    private Dictionary<string, long> _checked = [];
    private Dictionary<Guid, NewVideo> _new = [];
    private bool _newChanged;
    private List<SyncRequest> _dropped = [];
    private CancellationTokenSource? _stop;
    private string? _doing;
    private readonly List<Active> _active = [];

    /// <summary>A video that is being checked.</summary>
    private sealed class Active(bool isNew)
    {
        public bool IsNew { get; } = isNew;

        public string? Doing { get; set; }
    }

    /// <param name="Stopped">The last sync that was stopped and can be resumed.</param>
    private sealed record Saved(SyncProgress? Current, List<SyncRequest> Waiting, SyncProgress? Last, StoppedSync? Stopped = null);

    /// <param name="Progress">How far it was.</param>
    /// <param name="Waiting">The ones that were waiting behind it.</param>
    private sealed record StoppedSync(SyncProgress Progress, List<SyncRequest> Waiting);

    /// <summary>A video to check.</summary>
    /// <param name="Due">When.</param>
    /// <param name="Added">The video itself is new. Otherwise only subtitles that were just written are checked.</param>
    /// <param name="Unread">Jellyfin hadn't read the file when its turn came. In a large scan that can take long.</param>
    private sealed record NewVideo(DateTime Due, bool Added, bool Unread = false);

    private static bool CheckNew => Plugin.Instance?.Configuration.CheckNew == true && SpeechEngine.Supported;

    private static string NewPath => Path.Combine(Plugin.DataFolder, "new.json");

    private static string StatePath => Path.Combine(Plugin.DataFolder, "sync.json");

    private static string StoppedItemsPath => Path.Combine(Plugin.DataFolder, "sync-items-stopped.json");

    private static string ItemsPath => Path.Combine(Plugin.DataFolder, "sync-items.json");

    private static string CheckedPath => Path.Combine(Plugin.DataFolder, "checked.json");

    /// <summary>Gets a value indicating whether a sync is running or waiting for its turn.</summary>
    public bool Busy
    {
        get
        {
            lock (_lock)
            {
                return _saved.Current is not null || _saved.Waiting.Count > 0;
            }
        }
    }

    /// <summary>Gets how far the running sync is, from 0 to 100.</summary>
    public double Percent
    {
        get
        {
            lock (_lock)
            {
                return _saved.Current is { Total: > 0 } c ? 100.0 * (c.Position + c.Ahead.Count) / c.Total : 0;
            }
        }
    }

    /// <summary>Gets a value indicating whether the last sync was stopped.</summary>
    public bool WasStopped
    {
        get
        {
            lock (_lock)
            {
                return _saved.Last is { Stopped: true };
            }
        }
    }

    /// <summary>Whether any of these videos is being checked or still has its turn coming, so more can become known about it soon.</summary>
    public bool Expects(IReadOnlySet<Guid> videos)
    {
        lock (_lock)
        {
            if (_new.Any(n => !n.Value.Unread && videos.Contains(n.Key)))
            {
                return true;
            }

            return _saved.Current is { } sync && (_items.Count == 0 || Enumerable.Range(sync.Position, Math.Max(0, _items.Count - sync.Position)).Any(i => !sync.Ahead.Contains(i) && videos.Contains(_items[i])));
        }
    }

    /// <summary>What the settings page shows.</summary>
    public object Status()
    {
        lock (_lock)
        {
            var c = _saved.Current;
            string[] Now(bool isNew) => _active.Where(a => a.IsNew == isNew).Select(a => a.Doing).OfType<string>().Distinct().ToArray();
            var doing = Now(false);
            return new
            {
                Current = c is null ? null : new
                {
                    c.Request.Name, c.Total, Position = c.Position + c.Ahead.Count, c.Moved, c.OnTime, c.NoMatch, c.Skipped, c.Problems,
                    Doing = doing.Length == 0 && _doing is { } step ? [step] : doing,
                    SecondsLeft = c.Listened >= 5 && c.Position > 0 ? (double?)(c.Seconds / (c.Position + c.Ahead.Count) * (c.Total - c.Position - c.Ahead.Count)) : null
                },
                Waiting = _saved.Waiting.Select(w => w.Name),
                Using = queue.Using(),
                New = _new.Count,
                NewDoing = Now(true),
                Resumable = c is null && _saved.Waiting.Count == 0 && _saved.Stopped is { } s ? new { s.Progress.Request.Name, Position = s.Progress.Position + s.Progress.Ahead.Count, s.Progress.Total, s.Progress.Moved, s.Progress.OnTime, s.Progress.NoMatch, s.Progress.Skipped, s.Progress.Problems, Waiting = s.Waiting.Select(w => w.Name) } : null,
                Last = _saved.Last is not { } l ? null : new { l.Request.Name, l.Total, Position = l.Position + l.Ahead.Count, l.Moved, l.OnTime, l.NoMatch, l.Skipped, l.Problems, l.Finished, l.Stopped }
            };
        }
    }

    /// <summary>Adds a sync. Returns why not, or null when it was added.</summary>
    public string? Start(Guid? itemId, bool embedded, bool again, bool wait, Guid userId)
    {
        var name = "Everything";
        if (itemId is { } id)
        {
            switch (library.GetItemById(id))
            {
                case Series series:
                    name = series.Name;
                    break;
                case Season season:
                    name = $"{season.SeriesName} · {season.Name}";
                    break;
                default:
                    return "This show or season isn't there any more.";
            }
        }

        lock (_lock)
        {
            if (_saved.Waiting.Append(_saved.Current?.Request).Any(r => r is not null && r.ItemId == itemId))
            {
                return $"{name} is already being synced or waiting for its turn.";
            }

            if (_saved.Waiting.Count >= MostWaiting)
            {
                return "Too many syncs are waiting already.";
            }

            if (_saved.Stopped?.Progress.Request.ItemId == itemId && _saved.Stopped is not null)
            {
                _saved = _saved with { Stopped = null }; // this starts it over
            }

            _saved.Waiting.Add(new SyncRequest(Guid.NewGuid(), itemId, name, embedded, again, wait, userId));
            Save();
        }

        _signal.Release();
        return null;
    }

    /// <summary>Carries on with the sync that was stopped, and the ones that waited behind it. Returns why not, or null.</summary>
    public string? Resume()
    {
        lock (_lock)
        {
            if (_saved.Current is not null || _saved.Waiting.Count > 0)
            {
                return "Another sync is running. Resume this one when it's done.";
            }

            if (_saved.Stopped is not { } stopped)
            {
                return "There is no stopped sync to resume.";
            }

            stopped.Progress.Stopped = false;
            stopped.Progress.Finished = null;
            _items = Read<List<Guid>>(StoppedItemsPath) ?? [];
            if (_items.Count != stopped.Progress.Total)
            {
                _items = []; // look for the videos again; the ones that were checked are skipped
            }

            Write(ItemsPath, _items);
            var last = _saved.Last == stopped.Progress ? null : _saved.Last;
            _saved = new Saved(stopped.Progress, stopped.Waiting.ToList(), last);
            Save();
        }

        _signal.Release();
        return null;
    }

    private void KeepForLater(SyncProgress sync)
    {
        _saved = _saved with { Stopped = new StoppedSync(sync, _dropped) };
        _dropped = [];
        Write(StoppedItemsPath, _items);
    }

    /// <summary>Stops the running sync and forgets the ones that are waiting. What was already moved stays moved.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _dropped = _saved.Waiting.ToList();
            _saved.Waiting.Clear();
            if (_stop is not null)
            {
                _stop.Cancel();
            }
            else if (_saved.Current is { } resting)
            {
                // It would only continue in a minute, after a restart.
                resting.Stopped = true;
                resting.Finished = DateTime.UtcNow;
                _saved = _saved with { Current = null, Last = resting };
                KeepForLater(resting);
                _doing = null;
            }

            Save();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        Load();
        store.Written += Remember;
        library.ItemAdded += OnAdded;
        library.ItemUpdated += OnUpdated;
        try
        {
            if (_saved.Current is not null || _saved.Waiting.Count > 0)
            {
                // Jellyfin just started; let it finish that first.
                lock (_lock)
                {
                    _doing = "Continuing in a minute, after Jellyfin has started";
                }

                await _signal.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
            }

            _ = ForgetDailyAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await CheckNewAsync(stoppingToken).ConfigureAwait(false);
                if (Next() is not { } sync)
                {
                    SaveNew();
                    _modelFailed = false;
                    await _signal.WaitAsync(UntilNew(), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                await RunAsync(sync, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is stopping. The place is saved.
        }
        finally
        {
            store.Written -= Remember;
            library.ItemAdded -= OnAdded;
            library.ItemUpdated -= OnUpdated;
            SaveChecked();
            SaveNew();
        }
    }

    /// <summary>What this plugin just wrote is as someone wanted it, the original too, so the next sync shouldn't move it again.</summary>
    private async Task ForgetDailyAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        try
        {
            do
            {
                try
                {
                    store.Forget();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Couldn't delete old originals");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is stopping.
        }
    }

    private void Remember(string file)
    {
        lock (_lock)
        {
            _checked[file] = Stamp(file);
        }
    }

    private void OnAdded(object? sender, ItemChangeEventArgs e) => Expect(e.Item, true);

    private void OnUpdated(object? sender, ItemChangeEventArgs e) => Expect(e.Item, false);

    private void Expect(BaseItem item, bool added)
    {
        if (!CheckNew || item is not (Movie or Episode) || item.IsVirtualItem)
        {
            return;
        }

        lock (_lock)
        {
            _new[item.Id] = new NewVideo(DateTime.UtcNow + Settle, added || (_new.TryGetValue(item.Id, out var before) && before.Added));
            _newChanged = true;
            if (_signal.CurrentCount == 0)
            {
                _signal.Release(); // so the wait is for the right time
            }
        }
    }

    private TimeSpan UntilNew()
    {
        lock (_lock)
        {
            if (_new.Count == 0)
            {
                return Timeout.InfiniteTimeSpan;
            }

            var left = _new.Values.Min(n => n.Due) - DateTime.UtcNow;
            return left < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : left;
        }
    }

    /// <summary>Checks the new videos whose turn it is. Goes before the rest of a sync, because people watch new videos first.</summary>
    private async Task CheckNewAsync(CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var running = new Dictionary<Guid, Task>();
        try
        {
            while (true)
            {
                if (running.Count < queue.Together && NextNew(running.Keys) is { } next)
                {
                    running[next.Key] = CheckNewAsync(next.Key, next.Value, files, cancellationToken);
                    continue;
                }

                if (running.Count == 0)
                {
                    return;
                }

                await Task.WhenAny(running.Values).ConfigureAwait(false);
                foreach (var done in running.Where(r => r.Value.IsCompleted).ToList())
                {
                    running.Remove(done.Key);
                    await done.Value.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await EndAsync(running.Values).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until all have ended, however they end.</summary>
    private static Task EndAsync(IEnumerable<Task> tasks) => Task.WhenAll(tasks).ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    private KeyValuePair<Guid, NewVideo>? NextNew(ICollection<Guid> running)
    {
        while (true)
        {
            KeyValuePair<Guid, NewVideo> next;
            lock (_lock)
            {
                if (!CheckNew)
                {
                    _newChanged |= _new.Count > 0;
                    _new.Clear();
                }

                next = _new.Where(n => n.Value.Due <= DateTime.UtcNow && !running.Contains(n.Key)).OrderBy(n => n.Value.Due).FirstOrDefault();
            }

            if (next.Value is null)
            {
                return null;
            }

            if (next.Value.Unread || store.FindVideo(next.Key, null) is not { } video || store.IsRead(video))
            {
                return next;
            }

            // Its turn comes when Jellyfin reports that it has read it, or after a day.
            lock (_lock)
            {
                if (_new.TryGetValue(next.Key, out var same) && same == next.Value)
                {
                    _new[next.Key] = same with { Due = DateTime.UtcNow.AddDays(1), Unread = true };
                    _newChanged = true;
                }
            }
        }
    }

    private async Task CheckNewAsync(Guid id, NewVideo video, HashSet<string> files, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var request = new SyncRequest(Guid.Empty, id, "New videos", false, false, false, Guid.Empty);
        var count = new SyncProgress { Request = request };
        try
        {
            await CheckVideoAsync(count, id, files, cancellationToken, true, video.Added ? null : DateTime.UtcNow - Recent).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't check the new video {Id}", id);
        }

        lock (_lock)
        {
            // Unless it changed again meanwhile.
            if (_new.TryGetValue(id, out var now) && now == video)
            {
                _new.Remove(id);
                _newChanged = true;
            }
        }

        if (count.Listened > 0)
        {
            SaveChecked();
            SaveNew();
        }
    }

    private void SaveNew()
    {
        lock (_lock)
        {
            if (_newChanged)
            {
                Write(NewPath, _new);
                _newChanged = false;
            }
        }
    }

    private SyncProgress? Next()
    {
        lock (_lock)
        {
            if (_saved.Current is { } unfinished)
            {
                return unfinished;
            }

            if (_saved.Waiting.Count == 0)
            {
                return null;
            }

            var request = _saved.Waiting[0];
            _saved.Waiting.RemoveAt(0);
            _saved = _saved with { Current = new SyncProgress { Request = request } };
            _items = [];
            _doing = "Looking for videos";
            Save();
            return _saved.Current;
        }
    }

    private async Task RunAsync(SyncProgress sync, CancellationToken stopping)
    {
        _modelFailed = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lock (_lock)
        {
            if (_saved.Current != sync)
            {
                return; // stopped just now
            }

            _stop = stop;
        }

        try
        {
            if (_items.Count == 0)
            {
                _items = Videos(sync.Request);
                sync.Total = _items.Count;
                sync.Position = 0;
                sync.Ahead.Clear();
                File.WriteAllText(ItemsPath, JsonSerializer.Serialize(_items));
                Save();
            }

            var files = new HashSet<string>(StringComparer.Ordinal); // several versions of a video can share a subtitle file
            var running = new List<Task>();
            var next = sync.Position;
            try
            {
                while (true)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    await CheckNewAsync(stop.Token).ConfigureAwait(false);
                    while (next < _items.Count && running.Count < queue.Together)
                    {
                        var index = next++;
                        if (!IsDone(sync, index))
                        {
                            running.Add(CheckOneAsync(sync, index, files, stop.Token));
                        }
                    }

                    if (running.Count == 0)
                    {
                        break;
                    }

                    // Looks for new videos now and then, also while all of these are waiting for people to stop watching.
                    using var enough = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    await Task.WhenAny([.. running, Task.Delay(TimeSpan.FromSeconds(15), enough.Token)]).ConfigureAwait(false);
                    await enough.CancelAsync().ConfigureAwait(false);
                    foreach (var done in running.Where(r => r.IsCompleted).ToList())
                    {
                        running.Remove(done);
                        await done.ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                await EndAsync(running).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sync.Stopped = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The sync of {Name} ended early", sync.Request.Name);
            sync.Stopped = true;
            sync.Problems++;
        }
        finally
        {
            lock (_lock)
            {
                _stop = null;
                _doing = null;
                if (!stopping.IsCancellationRequested)
                {
                    sync.Finished = DateTime.UtcNow;
                    _saved = _saved with { Current = null, Last = sync };
                    if (sync.Stopped)
                    {
                        KeepForLater(sync);
                    }

                    Save();
                }
            }

            SaveChecked();
        }

        logger.LogInformation(
            "Sync of {Name} {Ended}: {Moved} subtitles moved, {OnTime} on time, {NoMatch} without a match, {Skipped} skipped, {Problems} problems",
            sync.Request.Name, sync.Stopped ? "stopped" : "finished", sync.Moved, sync.OnTime, sync.NoMatch, sync.Skipped, sync.Problems);
    }

    private bool IsDone(SyncProgress sync, int index)
    {
        lock (_lock)
        {
            return index < sync.Position || sync.Ahead.Contains(index);
        }
    }

    private async Task CheckOneAsync(SyncProgress sync, int index, HashSet<string> files, CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            await CheckVideoAsync(sync, _items[index], files, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One odd video shouldn't end the whole sync.
            logger.LogWarning(ex, "Couldn't check video {Id}", _items[index]);
            Count(sync, s => s.Problems++);
        }

        bool save;
        lock (_lock)
        {
            sync.Ahead.Add(index);
            while (sync.Ahead.Remove(sync.Position))
            {
                sync.Position++;
            }

            save = (sync.Position + sync.Ahead.Count) % 25 == 0;
            Save();
        }

        if (save)
        {
            SaveChecked();
        }
    }

    private List<Guid> Videos(SyncRequest request)
    {
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IsVirtualItem = false,
            IncludeItemTypes = request.ItemId is null ? [BaseItemKind.Movie, BaseItemKind.Episode] : [BaseItemKind.Episode],
            OrderBy = [(ItemSortBy.SeriesSortName, SortOrder.Ascending), (ItemSortBy.ParentIndexNumber, SortOrder.Ascending), (ItemSortBy.IndexNumber, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending)]
        };
        if (request.ItemId is not { } id)
        {
            return library.GetItemList(query).Select(i => i.Id).ToList();
        }

        var season = library.GetItemById(id) as Season;
        query.AncestorIds = [season?.SeriesId ?? id];
        return library.GetItemList(query).Where(i => season is null || (i is Episode e && (e.SeasonId == id || e.ParentId == id))).Select(i => i.Id).ToList();
    }

    /// <summary>Gets the speech model before starting, so most subtitles can be done in one go. Goes on without it if that fails.</summary>
    private async Task ModelAsync(Active active, CancellationToken cancellationToken)
    {
        if (_modelFailed || ModelStore.Find(ModelStore.Chosen) is not null)
        {
            return;
        }

        lock (_lock)
        {
            active.Doing = $"Downloading the speech model ({ModelStore.Chosen.Megabytes} MB, only the first time)";
        }

        try
        {
            await models.Start(ModelStore.Chosen).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // ModelStore has logged why, and the settings page shows it. Don't ask again for every video.
            _modelFailed = true;
        }
    }

    private async Task CheckVideoAsync(SyncProgress sync, Guid itemId, HashSet<string> files, CancellationToken cancellationToken, bool isNew = false, DateTime? writtenAfter = null)
    {
        if (store.FindVideo(itemId, null) is not { } video)
        {
            return;
        }

        var active = new Active(isNew);
        lock (_lock)
        {
            _doing = null;
            _active.Add(active);
        }

        try
        {
            await CheckTracksAsync(sync, video, files, active, writtenAfter, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _active.Remove(active);
            }
        }
    }

    private async Task CheckTracksAsync(SyncProgress sync, Video video, HashSet<string> files, Active active, DateTime? writtenAfter, CancellationToken cancellationToken)
    {
        var listened = false;
        var watch = new System.Diagnostics.Stopwatch();
        foreach (var track in store.Tracks(video).Where(t => (t.Stream.IsExternal || sync.Request.Embedded) && queue.IsWanted(t)).ToList())
        {
            lock (files)
            {
                if (track.Stream.IsExternal && !files.Add(track.Stream.Path))
                {
                    continue;
                }
            }

            var file = track.Stream.IsExternal ? track.Stream.Path : track.Source.Path;
            if (!File.Exists(file) || File.GetLastWriteTimeUtc(file) < writtenAfter)
            {
                continue;
            }

            // A subtitle file by its path, one inside a video by its number there. A new file has a new time.
            var key = track.File;
            if ((!sync.Request.Again && WasChecked(key, file)) || store.IsByHand(track))
            {
                Count(sync, s => s.Skipped++);
                continue;
            }

            await WaitForViewersAsync(sync.Request, active, cancellationToken).ConfigureAwait(false);
            await ModelAsync(active, cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                active.Doing = $"{track.Title} · {track.Name}";
            }

            listened = true;
            watch.Start();
            var outcome = await queue.CheckAsync(track, sync.Request, cancellationToken).ConfigureAwait(false);
            watch.Stop();
            Count(sync, s =>
            {
                switch (outcome)
                {
                    case FixOutcome.Moved: s.Moved++; break;
                    case FixOutcome.OnTime: s.OnTime++; break;
                    case FixOutcome.NoMatch: s.NoMatch++; break;
                    default: s.Problems++; break;
                }
            });
            // Forced ones can be matched as soon as there are full subtitles, so those are tried again.
            if (outcome != FixOutcome.Problem && !(outcome == FixOutcome.NoMatch && track.Stream.IsForced))
            {
                lock (_lock)
                {
                    _checked[key] = Stamp(file);
                }
            }
        }

        Count(sync, s =>
        {
            s.Seconds += watch.Elapsed.TotalSeconds / queue.Together; // so it's about how long the whole sync takes
            s.Listened += listened ? 1 : 0;
        });
    }

    private bool WasChecked(string key, string file)
    {
        lock (_lock)
        {
            return _checked.TryGetValue(key, out var before) && before == Stamp(file);
        }
    }

    private static long Stamp(string file) => File.GetLastWriteTimeUtc(file).Ticks;

    private void Count(SyncProgress sync, Action<SyncProgress> change)
    {
        lock (_lock)
        {
            change(sync);
        }
    }

    private async Task WaitForViewersAsync(SyncRequest request, Active active, CancellationToken cancellationToken)
    {
        while (request.Wait && sessions.Sessions.Any(s => s.NowPlayingItem is not null && s.PlayState?.IsPaused != true))
        {
            lock (_lock)
            {
                active.Doing = "Waiting, because someone is watching";
            }

            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        }
    }

    private void Load()
    {
        lock (_lock)
        {
            _saved = Read<Saved>(StatePath) is { } saved ? new Saved(saved.Current, (saved.Waiting ?? []).Concat(_saved.Waiting).ToList(), saved.Last, saved.Stopped) : _saved;
            _items = _saved.Current is null ? [] : Read<List<Guid>>(ItemsPath) ?? [];
            _checked = Read<Dictionary<string, long>>(CheckedPath) ?? [];
            foreach (var (id, video) in Read<Dictionary<Guid, NewVideo>>(NewPath) ?? [])
            {
                _new.TryAdd(id, video);
            }

            if (_saved.Current is { } current && _items.Count != current.Total)
            {
                _items = []; // look for the videos again
            }
        }
    }

    private T? Read<T>(string path)
        where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning(ex, "Couldn't read {Path}; starting afresh", path);
            return null;
        }
    }

    private void Save()
    {
        lock (_lock)
        {
            Write(StatePath, _saved);
        }
    }

    private void SaveChecked()
    {
        lock (_lock)
        {
            Write(CheckedPath, _checked);
        }
    }

    private void Write<T>(string path, T value)
    {
        try
        {
            Directory.CreateDirectory(Plugin.DataFolder);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Json));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only needed to carry on after a restart.
            logger.LogWarning(ex, "Couldn't write {Path}", path);
        }
    }
}
