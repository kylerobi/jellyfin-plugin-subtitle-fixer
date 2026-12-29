using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>How moving subtitles to their episodes goes.</summary>
public sealed record MoveState(bool Running, string Message, bool ByItself);

/// <summary>
/// Moves subtitle files that turned out to be another episode's to that episode, when an administrator asks or by itself when that's
/// turned on, and then corrects their timing there.
/// </summary>
public sealed class EpisodeMover(SubtitleStore store, FixQueue queue, BulkSync sync, ILogger<EpisodeMover> logger) : BackgroundService
{
    private static readonly TimeSpan Look = TimeSpan.FromSeconds(20);
    private const string Nothing = "Nothing was moved: for these files, the right episode isn't known or they were changed since. Press Try again to check them again.";

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly HashSet<string> _tried = new(StringComparer.Ordinal);
    private CancellationToken _stopping;

    /// <summary>Gets what the settings page shows, or null when nothing was moved since Jellyfin started.</summary>
    public MoveState? State { get; private set; }

    /// <param name="Failure">What was found out about the file.</param>
    /// <param name="Track">The file, at the wrong episode.</param>
    /// <param name="Home">The episode it's for, or null when that wasn't found.</param>
    /// <param name="Content">What is in it.</param>
    private sealed record Wrong(Failure Failure, Track Track, Episode? Home, byte[] Content)
    {
        public string Path => Track.Stream.Path;
    }

    /// <summary>Moves one file from the list, or all whose episode is known, in the background. Returns false when that's going on already.</summary>
    public bool Start(string? key, Guid userId)
    {
        if (!_turn.Wait(0))
        {
            return false;
        }

        State = new MoveState(true, "Waiting for other subtitles to finish…", false);
        _ = Task.Run(() => RunAsync(f => key is null || f.Key == key, userId, false), CancellationToken.None);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        using var timer = new PeriodicTimer(Look);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await LookAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Couldn't look for subtitles to move");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is stopping.
        }
    }

    /// <summary>
    /// Waits until the whole season was checked: files are often off by one episode all along, and then each has to make room
    /// for the next.
    /// </summary>
    private async Task LookAsync()
    {
        var when = Plugin.Instance?.Configuration.MoveWrong;
        if (when is not ("new" or "all") || queue.Retry is { Running: true })
        {
            return;
        }

        var ready = new HashSet<string>(StringComparer.Ordinal);
        foreach (var season in store.Failures().Where(f => f.CanMove && (when == "all" || f.New) && !_tried.Contains(TriedKey(f)) && !store.WasMovedHere(f.File)).GroupBy(f => (store.FindVideo(f.ItemId, null) as Episode)?.SeasonId))
        {
            if (season.Key is null || store.FindVideo(season.First().ItemId, null) is not Episode one)
            {
                continue;
            }

            var episodes = store.Neighbors(one).Select(e => e.Id).Append(one.Id).ToHashSet();
            if (!sync.Expects(episodes))
            {
                ready.UnionWith(season.Select(f => f.Key));
                _tried.UnionWith(season.Select(TriedKey)); // once, also when it doesn't work
            }
        }

        if (ready.Count > 0)
        {
            await _turn.WaitAsync(_stopping).ConfigureAwait(false);
            State = new MoveState(true, "Waiting for other subtitles to finish…", true);
            await RunAsync(f => ready.Contains(f.Key), Guid.Empty, true).ConfigureAwait(false);
        }
    }

    private static string TriedKey(Failure failure) => $"{failure.Key}|{failure.Content}|{failure.HomeId}";

    private async Task RunAsync(Func<Failure, bool> chosen, Guid userId, bool byItself)
    {
        var message = "This couldn't be done. The details are in Jellyfin's log.";
        try
        {
            message = await MoveAsync(chosen, userId, byItself).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            message = "This was stopped.";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't move subtitles to their episodes");
        }
        finally
        {
            State = byItself && message == Nothing ? null : new MoveState(false, message, byItself);
            _turn.Release();
        }
    }

    private async Task<string> MoveAsync(Func<Failure, bool> chosen, Guid userId, bool byItself)
    {
        // The right file for this episode is with another one, whose own subtitles are then wrong too, and so on.
        var name = store.Failures().Where(f => f.Wrong && chosen(f)).Select(f => (store.FindVideo(f.ItemId, null) as Episode)?.SeriesName).Distinct().ToList();
        var request = new SyncRequest(Guid.NewGuid(), null, name.Count == 1 ? name[0] ?? "episodes" : $"{name.Count} shows", false, true, false, userId);
        var keys = await FollowAsync(store.Failures().Where(f => f.Wrong && chosen(f)).ToList(), request, byItself).ConfigureAwait(false);

        List<FileMove> files = [];
        List<(Episode Home, string Path)> arrived = [];
        using (await queue.AloneAsync(_stopping).ConfigureAwait(false))
        {
            State = new MoveState(true, "Moving…", byItself);
            var wrong = Known();
            var going = wrong.Values.Where(w => w.Home is not null && keys.Contains(w.Failure.Key)).ToList();
            if (going.Count == 0)
            {
                return Nothing;
            }

            Plan(wrong, going, files, arrived);
            if (store.Move(files, request) is { } problem)
            {
                return problem;
            }
        }

        foreach (var item in files.Select(f => f.Item).DistinctBy(i => i.Id))
        {
            _stopping.ThrowIfCancellationRequested();
            await store.RefreshAsync(item).ConfigureAwait(false);
        }

        var (moved, unclear, at) = (0, 0, 0);
        foreach (var (home, path) in arrived)
        {
            State = new MoveState(true, $"Moved. Checking the timing at the new place, {++at} of {arrived.Count}…", byItself);
            if (store.FindVideo(home.Id, null) is not { } video || store.Tracks(video).FirstOrDefault(t => t.Stream.IsExternal && t.Stream.Path == path) is not { } track)
            {
                unclear++;
                continue;
            }

            switch (await queue.CheckAsync(track, request, _stopping, true).ConfigureAwait(false))
            {
                case FixOutcome.Moved: moved++; break;
                case FixOutcome.OnTime: break;
                default: unclear++; break;
            }
        }

        return (arrived.Count == 1 ? $"1 subtitle file was moved to {FixQueue.Label(arrived[0].Home)}." : $"{arrived.Count} subtitle files were moved to their episodes.")
            + (moved == 0 ? string.Empty : $" The timing of {moved} was corrected there.")
            + (unclear == 0 ? string.Empty : $" The timing of {unclear} couldn't be checked there.")
            + " You can undo this in the History tab.";
    }

    /// <summary>
    /// Also checks the files that have what the chosen episodes need, unless that was done, so they are moved along. One that
    /// turns out to be right where it is stays there.
    /// </summary>
    private async Task<HashSet<string>> FollowAsync(List<Failure> start, SyncRequest request, bool byItself)
    {
        var keys = start.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var looked = new HashSet<string>(StringComparer.Ordinal);
        var next = new Queue<Failure>(start);
        while (next.TryDequeue(out var failure))
        {
            // The right file for this episode is somewhere else, and this one's own place may be taken by one that is wrong too.
            Failure? Found(string key) => store.Failures().FirstOrDefault(f => f.Key == key && f.Wrong && SubtitleStore.Unchanged(f) is not null);
            foreach (var track in new[] { Owner(failure), InTheWay(failure) }.OfType<Track>().ToList())
            {
                if (!looked.Add(track.Key) || keys.Contains(track.Key) || store.IsByHand(track))
                {
                    continue;
                }

                if (Found(track.Key) is null)
                {
                    State = new MoveState(true, $"Checking {track.Title}…", byItself);
                    await queue.CheckAsync(track, request, _stopping, true).ConfigureAwait(false);
                }

                if (Found(track.Key) is { } wrong)
                {
                    keys.Add(track.Key);
                    next.Enqueue(wrong);
                }
            }
        }

        return keys;
    }

    private Track? Owner(Failure failure)
        => failure.OwnerKey is { } key && failure.OwnerId is { } id && store.FindVideo(id, null) is { } video ? store.Tracks(video).FirstOrDefault(t => t.Key == key) : null;

    private Track? InTheWay(Failure failure)
        => failure.HomeId is { } id && store.FindVideo(id, null) is Episode home && store.Source(home) is { } source
            && store.FindVideo(failure.ItemId, null) is { } video && store.Tracks(video).FirstOrDefault(t => t.Key == failure.Key) is { } track
                ? store.Tracks(home).FirstOrDefault(t => t.Stream.IsExternal && t.Stream.Path == NameAt(track, home, source))
                : null;

    /// <summary>The files that are for another video and haven't changed since that was found out, by path.</summary>
    private Dictionary<string, Wrong> Known()
    {
        var wrong = new Dictionary<string, Wrong>(StringComparer.Ordinal);
        foreach (var failure in store.Failures().Where(f => f.Wrong && f.Content is not null))
        {
            // Several versions of a video can share a file.
            if (!wrong.ContainsKey(failure.File) && SubtitleStore.Unchanged(failure) is { } content
                && store.FindVideo(failure.ItemId, null) is { } video && store.Tracks(video).FirstOrDefault(t => t.Key == failure.Key) is { } track)
            {
                wrong[failure.File] = new Wrong(failure, track, failure.HomeId is { } home ? store.FindVideo(home, null) as Episode : null, content);
            }
        }

        return wrong;
    }

    /// <summary>
    /// Works out where every file goes. One in the way that is wrong too moves on to its own episode, or gives way when that isn't
    /// known. Any other file stays, and the new one gets another name.
    /// </summary>
    private void Plan(Dictionary<string, Wrong> wrong, List<Wrong> going, List<FileMove> files, List<(Episode Home, string Path)> arrived)
    {
        var leaving = going.Select(w => w.Path).ToHashSet(StringComparer.Ordinal);
        var arriving = new Dictionary<string, (Wrong From, MediaSourceInfo Source)>(StringComparer.Ordinal);
        for (var i = 0; i < going.Count; i++)
        {
            var file = going[i];
            if (store.Source(file.Home!) is not { } source)
            {
                leaving.Remove(file.Path); // chosen by nobody else, as going has every file once
                continue;
            }

            var path = NameAt(file.Track, file.Home!, source);
            if (wrong.TryGetValue(path, out var there) && there.Home is not null && leaving.Add(path))
            {
                going.Add(there);
            }

            for (var n = 1; arriving.ContainsKey(path) || (File.Exists(path) && !wrong.ContainsKey(path)); n++)
            {
                path = Path.ChangeExtension(NameAt(file.Track, file.Home!, source), null) + (n == 1 ? ".Moved" : $".Moved {n}") + Path.GetExtension(file.Path);
            }

            arriving[path] = (file, source);
        }

        foreach (var (path, (from, _)) in arriving)
        {
            var there = wrong.GetValueOrDefault(path);
            files.Add(new FileMove(
                path, from.Home!, new Track(from.Home!, from.Track.Source, from.Track.Stream).Title, from.Track.Name, from.Content, there is null ? null : SubtitleStore.Hash(there.Content),
                $"Moved here from {FixQueue.Label(from.Track.Item as Episode)}." + (there is null ? string.Empty : leaving.Contains(path) ? $" What was here went to {FixQueue.Label(there.Home)}." : " It replaced subtitles of another video.")));
            arrived.Add((from.Home!, path));
        }

        foreach (var file in going.Where(g => leaving.Contains(g.Path) && !arriving.ContainsKey(g.Path)))
        {
            files.Add(new FileMove(file.Path, file.Track.Item, file.Track.Title, file.Track.Name, null, SubtitleStore.Hash(file.Content), $"Moved to {FixQueue.Label(file.Home)}."));
        }
    }

    /// <summary>The same name as now, but with the name of the other video's file in front.</summary>
    private string NameAt(Track track, Episode home, MediaSourceInfo source)
    {
        var name = Path.GetFileName(track.Stream.Path);
        var old = Path.GetFileNameWithoutExtension(track.Source.Path);
        var stream = track.Stream;
        var rest = name.StartsWith(old, StringComparison.OrdinalIgnoreCase) && name.Length > old.Length && name[old.Length] is '.' or '-' or '_' or ' '
            ? name[old.Length..]
            : (string.IsNullOrEmpty(stream.Language) ? string.Empty : "." + stream.Language.ToLowerInvariant()) + (stream.IsHearingImpaired ? ".sdh" : string.Empty) + Path.GetExtension(name);
        return Path.Combine(store.FolderLike(stream.Path, track.Source.Path, home, source), Path.GetFileNameWithoutExtension(source.Path) + rest);
    }
}
