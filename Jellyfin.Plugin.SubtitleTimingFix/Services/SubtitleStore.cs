using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.SubtitleTimingFix.Timing;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>One subtitle track of a video.</summary>
public sealed record Track(Video Item, MediaSourceInfo Source, MediaStream Stream)
{
    public string Title => Item is MediaBrowser.Controller.Entities.TV.Episode e
        ? $"{e.SeriesName} {(e.ParentIndexNumber is { } s ? $"S{s:00}" : string.Empty)}{(e.IndexNumber is { } n ? $"E{n:00}" : string.Empty)} {e.Name}".Replace("  ", " ", StringComparison.Ordinal)
        : Item.Name;

    public string Name => Stream.DisplayTitle ?? Stream.Language ?? "Subtitles";

    /// <summary>Gets a key that stays the same when other subtitles are added.</summary>
    public string Key => $"{Item.Id:N}/{Source.Id}/{(Stream.IsExternal ? Stream.Path : IndexInFile(Stream))}";

    /// <summary>Gets the same without the file's path, for people who aren't administrators.</summary>
    public string Id => IdOf(Key);

    /// <summary>Gets what is worked on: a subtitle file, which several versions of a video can share, or one track inside a video.</summary>
    public string File => Stream.IsExternal ? Stream.Path : $"{Source.Path}#{IndexInFile(Stream)}";

    /// <summary>The id of the track that a change to this one ends up in: itself, or a new file for subtitles inside the video.</summary>
    public string IdAfter(Change change) => IdOf($"{Item.Id:N}/{Source.Id}/{change.Path}");

    private static string IdOf(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];

    /// <summary>
    /// The number ffmpeg knows a stream of the video file by. Jellyfin's own numbers count external subtitles first, so they
    /// change when one is added.
    /// </summary>
    public int IndexInFile(MediaStream stream) => Source.MediaStreams.Count(s => !s.IsExternal && s.Index < stream.Index);
}

/// <summary>A subtitle file this plugin changed.</summary>
public sealed record Change(
    Guid Id, Guid ItemId, string Title, string TrackName, string Path, bool Created, string? LinkTarget, string Written,
    double Scale, double Offset, bool ByWords, bool ByHand, Guid UserId, DateTime When, Guid? SyncId = null, string? SyncName = null,
    double? OffsetEnd = null, bool Deleted = false);

/// <summary>A track that couldn't be matched, for an administrator to do by hand. Wrong means it belongs to another video.</summary>
public sealed record Failure(string Key, Guid ItemId, string Title, string TrackName, string Reason, DateTime When, bool Wrong = false);

/// <summary>Finds, reads and writes subtitle files, and keeps every original so a change can be undone.</summary>
public sealed class SubtitleStore(
    ILibraryManager library,
    IMediaSourceManager sources,
    AudioReader reader,
    IPathManager paths,
    ILibraryMonitor monitor,
    IProviderManager providers,
    IFileSystem fileSystem,
    ILogger<SubtitleStore> logger)
{
    private const int Kept = 1000;
    private const int KeptChanges = 2000;
    private DateTime _lookedForDeleted;
    private Task _looking = Task.CompletedTask;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private State? _state;

    /// <param name="ByHand">Files matched by hand whose change is too old to be kept. They still may not be overruled.</param>
    private sealed record State(List<Change> Changes, List<Failure> Failures, HashSet<string>? ByHand = null);

    private static string StatePath => Path.Combine(Plugin.DataFolder, "history.json");

    private static string BackupPath(Guid id) => Path.Combine(Plugin.DataFolder, "originals", id.ToString("N"));

    /// <summary>The video, when it's a file on this server that the user may see. No user means no restriction.</summary>
    public Video? FindVideo(Guid itemId, Guid? userId)
    {
        var item = userId is { } user ? library.GetItemById<BaseItem>(itemId, user) : library.GetItemById(itemId);
        return item is Video { IsFileProtocol: true, IsShortcut: false, VideoType: VideoType.VideoFile } video ? video : null;
    }

    /// <summary>The subtitles that can be moved. Picture subtitles (Blu-ray, DVD) have no times in a form that can be rewritten.</summary>
    public IReadOnlyList<Track> Tracks(Video video)
        => sources.GetStaticMediaSources(video, false)
            .Where(s => s.Protocol == MediaProtocol.File && !string.IsNullOrEmpty(s.Path))
            .SelectMany(s => s.MediaStreams.Where(m => m.Type == MediaStreamType.Subtitle && CanMove(m)).Select(m => new Track(video, s, m)))
            .ToList();

    /// <summary>The other episodes of the same season, the closest numbers first.</summary>
    public IEnumerable<Video> Neighbors(Episode episode)
        => library.GetItemList(new InternalItemsQuery { ParentId = episode.SeasonId, IncludeItemTypes = [BaseItemKind.Episode], IsVirtualItem = false, Recursive = true })
            .OfType<Episode>()
            .Where(e => e.Id != episode.Id && episode.SeasonId != Guid.Empty && e is { IsFileProtocol: true, IsShortcut: false })
            .OrderBy(e => Math.Abs((e.IndexNumber ?? 9999) - (episode.IndexNumber ?? 0)));

    /// <summary>Whether Jellyfin has looked inside the file yet.</summary>
    public bool IsRead(Video video) => sources.GetStaticMediaSources(video, false).Any(s => s.MediaStreams.Any(m => m.Type is MediaStreamType.Video or MediaStreamType.Audio));

    public Track? FindTrack(Video video, string id) => Tracks(video).FirstOrDefault(t => t.Id == id);

    private static bool CanMove(MediaStream stream)
    {
        if (stream.IsExternal)
        {
            return System.IO.Path.GetExtension(stream.Path)?.ToLowerInvariant() is ".srt" or ".vtt" or ".ass" or ".ssa";
        }

        return stream.IsTextSubtitleStream && stream.Codec?.ToLowerInvariant() is not ("dvb_teletext" or "eia_608" or "eia_708");
    }

    /// <summary>The file that a fix of this track writes.</summary>
    public string Target(Track track) => track.Stream.IsExternal ? track.Stream.Path : NewFilePath(track);

    /// <summary>The subtitles as a file. Embedded ones are taken out of the video.</summary>
    public Task<byte[]> ReadAsync(Track track, CancellationToken cancellationToken)
        => track.Stream.IsExternal
            ? File.ReadAllBytesAsync(track.Stream.Path, cancellationToken)
            : reader.SubtitlesAsync(
                track.Source.Path,
                track.IndexInFile(track.Stream),
                Extension(track.Stream) == "ass",
                track.Stream.Codec?.ToLowerInvariant() is not ("ass" or "ssa" or "subrip" or "srt"),
                cancellationToken);

    private static string Extension(MediaStream stream) => stream.Codec?.ToLowerInvariant() is "ass" or "ssa" ? "ass" : "srt";

    /// <summary>Writes the moved subtitles. An external file is replaced; embedded ones get a new file, since the video isn't touched.</summary>
    public async Task<Change> SaveAsync(Track track, byte[] original, Alignment alignment, bool byHand, Guid userId, CancellationToken cancellationToken, SyncRequest? sync = null)
    {
        if (track.Stream.IsExternal && !File.Exists(track.Stream.Path))
        {
            throw new IOException("These subtitles were deleted meanwhile.");
        }

        var document = SubtitleDocument.Parse(original);
        var moved = document.Retime(alignment.Apply);
        var path = Target(track);
        var id = Guid.NewGuid();
        var created = !File.Exists(path);
        string? link = null;
        if (!created)
        {
            link = new FileInfo(path).LinkTarget;
            Directory.CreateDirectory(Path.GetDirectoryName(BackupPath(id))!);
            await File.WriteAllBytesAsync(BackupPath(id), await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }

        var change = new Change(
            id, track.Item.Id, track.Title, track.Name, path, created, link, Hash(moved), alignment.Scale, alignment.Points is null ? alignment.Offset : alignment.Off(document.Cues[0].Start), alignment.ByWords, byHand, userId, DateTime.UtcNow, sync is null || sync.Id == Guid.Empty ? null : sync.Id, sync?.Name,
            alignment.Points is null ? null : alignment.Off(document.Cues[^1].Start));
        try
        {
            Replace(path, moved);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            File.Delete(BackupPath(id));
            logger.LogError(ex, "Couldn't write {Path}", path);
            throw new IOException("Jellyfin isn't allowed to write in this video's folder, so the subtitles couldn't be saved.", ex);
        }

        lock (_lock)
        {
            var state = Load();
            state.Changes.Add(change);
            state.ByHand!.Remove(path);
            state.Failures.RemoveAll(f => f.Key == track.Key);
            Forget(state);
            Save(state);
        }

        Written?.Invoke(path);
        Refresh(track.Item, created);
        logger.LogInformation("Moved subtitles of {Title} ({Track}) by {Offset:0.00} s, speed x{Scale:0.#####}, {Points} points: {Path}", track.Title, track.Name, change.Offset, alignment.Scale, alignment.Points?.Count ?? 1, path);
        return change;
    }

    /// <summary>Deletes a subtitle file. A copy is kept for as long as fixes are, so it can be undone. Returns why not, or null when it worked.</summary>
    public string? Delete(Track track, Guid userId)
    {
        if (!track.Stream.IsExternal)
        {
            return "These subtitles are inside the video file, so they can't be deleted here.";
        }

        var path = track.Stream.Path;
        var id = Guid.NewGuid();
        lock (_lock)
        {
            var state = Load();
            try
            {
                if (File.Exists(path))
                {
                    var link = new FileInfo(path).LinkTarget;
                    Directory.CreateDirectory(Path.GetDirectoryName(BackupPath(id))!);
                    File.WriteAllBytes(BackupPath(id), File.ReadAllBytes(path));
                    monitor.ReportFileSystemChangeBeginning(path);
                    try
                    {
                        File.Delete(path);
                    }
                    finally
                    {
                        monitor.ReportFileSystemChangeComplete(path, false);
                    }

                    state.Changes.Add(new Change(id, track.Item.Id, track.Title, track.Name, path, false, link, string.Empty, 1, 0, false, false, userId, DateTime.UtcNow, Deleted: true));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                File.Delete(BackupPath(id));
                logger.LogError(ex, "Couldn't delete {Path}", path);
                return "Jellyfin isn't allowed to delete files in this video's folder.";
            }

            // Several versions of a video can share a file.
            state.Failures.RemoveAll(f => f.Key.EndsWith("/" + path, StringComparison.Ordinal));
            state.ByHand!.Remove(path);
            Forget(state);
            Save(state);
        }

        Refresh(track.Item, true);
        logger.LogInformation("Deleted the subtitles of {Title} ({Track}): {Path}", track.Title, track.Name, path);
        return null;
    }

    /// <summary>Raised with the path of a subtitle file that this plugin wrote or put back.</summary>
    public event Action<string>? Written;

    /// <summary>Puts the original back. Returns why not, or null when it worked.</summary>
    public string? Undo(Change change)
    {
        lock (_lock)
        {
            var state = Load();
            if (!state.Changes.Any(c => c.Id == change.Id))
            {
                return "This change was already undone, or it's too old to be undone.";
            }

            if (state.Changes.Last(c => c.Path == change.Path).Id != change.Id)
            {
                return "These subtitles were changed again later. Undo the later change first.";
            }

            if (change.Deleted && File.Exists(change.Path))
            {
                return "There are new subtitles with the same file name, so the deleted ones weren't put back.";
            }

            if (File.Exists(change.Path) && Hash(File.ReadAllBytes(change.Path)) != change.Written)
            {
                return "The subtitle file was changed by something else since, so it was left alone.";
            }

            try
            {
                if (change.Created)
                {
                    monitor.ReportFileSystemChangeBeginning(change.Path);
                    File.Delete(change.Path);
                    monitor.ReportFileSystemChangeComplete(change.Path, false);
                }
                else if (change.LinkTarget is not null && File.Exists(Path.Combine(Path.GetDirectoryName(change.Path)!, change.LinkTarget)))
                {
                    File.Delete(change.Path);
                    File.CreateSymbolicLink(change.Path, change.LinkTarget);
                }
                else
                {
                    Replace(change.Path, File.ReadAllBytes(BackupPath(change.Id)));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                logger.LogError(ex, "Couldn't put back {Path}", change.Path);
                return "The original subtitles couldn't be put back. See Jellyfin's log.";
            }

            state.Changes.RemoveAll(c => c.Id == change.Id);
            Save(state);
            File.Delete(BackupPath(change.Id));
        }

        if (library.GetItemById(change.ItemId) is { } item)
        {
            Refresh(item, change.Created || change.Deleted);
        }

        if (File.Exists(change.Path))
        {
            Written?.Invoke(change.Path);
        }

        logger.LogInformation("Put back the original subtitles of {Title}: {Path}", change.Title, change.Path);
        return null;
    }

    /// <summary>Forgets fixes that are older than the settings say, with their originals. The subtitles stay as they are.</summary>
    public void Forget()
    {
        lock (_lock)
        {
            var state = Load();
            if (Forget(state))
            {
                Save(state);
            }
        }
    }

    private bool Forget(State state)
    {
        var days = Plugin.Instance?.Configuration.KeepDays ?? 0;
        var oldest = days > 0 ? DateTime.UtcNow.AddDays(-Math.Min(days, 36500)) : DateTime.MinValue;
        var most = state.Changes.Count - KeptChanges;
        var old = state.Changes.Where((c, i) => i < most || c.When < oldest).ToList();
        if (old.Count == 0)
        {
            return false;
        }

        foreach (var change in old)
        {
            try
            {
                File.Delete(BackupPath(change.Id));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                logger.LogWarning(ex, "Couldn't delete the original of {Path}", change.Path);
            }
        }

        var gone = old.Select(c => c.Id).ToHashSet();
        state.Changes.RemoveAll(c => gone.Contains(c.Id));
        var kept = state.Changes.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var file in old.GroupBy(c => c.Path).Where(g => g.Last().ByHand && !kept.Contains(g.Key)))
        {
            state.ByHand!.Add(file.Key);
        }

        logger.LogInformation("Forgot {Count} old fixes and their originals", old.Count);
        return true;
    }

    /// <summary>The space that the originals take, in bytes.</summary>
    public long OriginalsSize()
    {
        var folder = new DirectoryInfo(Path.GetDirectoryName(BackupPath(Guid.Empty))!);
        return folder.Exists ? folder.EnumerateFiles().Sum(f => f.Exists ? f.Length : 0) : 0;
    }

    public IReadOnlyList<Change> Changes()
    {
        lock (_lock)
        {
            return Load().Changes.AsEnumerable().Reverse().ToList();
        }
    }

    /// <summary>Whether an administrator matched these subtitles by hand, which nothing automatic may overrule.</summary>
    public bool IsByHand(Track track)
    {
        lock (_lock)
        {
            var state = Load();
            if (state.ByHand!.Count == 0 && !state.Changes.Any(c => c.ByHand && c.ItemId == track.Item.Id))
            {
                return false;
            }

            var path = Target(track);
            return state.Changes.LastOrDefault(c => c.Path == path)?.ByHand ?? state.ByHand.Contains(path);
        }
    }

    public IReadOnlyList<Failure> Failures()
    {
        lock (_lock)
        {
            return Load().Failures.AsEnumerable().Reverse().ToList();
        }
    }

    /// <summary>Takes subtitles off the list that were deleted since, or whose video was.</summary>
    /// <returns>Ends when done. In the background, because a slow or sleeping drive can take seconds.</returns>
    public Task ForgetDeleted()
    {
        lock (_lock)
        {
            if (_looking.IsCompleted && DateTime.UtcNow - _lookedForDeleted > TimeSpan.FromMinutes(1))
            {
                _lookedForDeleted = DateTime.UtcNow; // the settings page asks every second or so
                _looking = Task.Run(LookForDeleted);
            }

            return _looking;
        }
    }

    private void LookForDeleted()
    {
        var gone = Failures().Where(f =>
        {
            if (library.GetItemById(f.ItemId) is null)
            {
                return true;
            }

            // Not when the folder is missing too: then the drive may only be away for a moment.
            var file = f.Key.Split('/', 3)[^1];
            return System.IO.Path.IsPathRooted(file) && !File.Exists(file) && Directory.Exists(System.IO.Path.GetDirectoryName(file));
        }).Select(f => f.Key).ToHashSet();
        if (gone.Count > 0)
        {
            lock (_lock)
            {
                var state = Load();
                state.Failures.RemoveAll(f => gone.Contains(f.Key));
                Save(state);
            }
        }
    }

    public void AddFailure(Track track, string reason, bool wrong = false)
    {
        lock (_lock)
        {
            var state = Load();
            state.Failures.RemoveAll(f => f.Key == track.Key);
            state.Failures.Add(new Failure(track.Key, track.Item.Id, track.Title, track.Name, reason, DateTime.UtcNow, wrong));
            if (state.Failures.Count > Kept)
            {
                state.Failures.RemoveAt(0);
            }

            Save(state);
        }
    }

    public void ClearFailures()
    {
        lock (_lock)
        {
            var state = Load();
            state.Failures.Clear();
            Save(state);
        }
    }

    public void RemoveFailure(string key)
    {
        lock (_lock)
        {
            var state = Load();
            if (state.Failures.RemoveAll(f => f.Key == key) > 0)
            {
                Save(state);
            }
        }
    }

    /// <summary>Name.eng.Timing fixed.srt next to the video, or in Jellyfin's metadata folder when the library doesn't save subtitles with the media.</summary>
    private string NewFilePath(Track track)
    {
        var s = track.Stream;
        var name = Path.GetFileNameWithoutExtension(track.Source.Path)
            + (string.IsNullOrEmpty(s.Language) ? string.Empty : "." + s.Language.ToLowerInvariant())
            + (s.IsForced ? ".forced" : string.Empty)
            + (s.IsHearingImpaired ? ".sdh" : string.Empty)
            + ".Timing fixed"
            + (track.Source.MediaStreams.Count(o => !o.IsExternal && o.Type == MediaStreamType.Subtitle && o.Language == s.Language && o.IsForced == s.IsForced && o.IsHearingImpaired == s.IsHearingImpaired) > 1 ? $" {track.IndexInFile(s)}" : string.Empty)
            + "." + Extension(s);
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '-');
        }

        var folder = library.GetLibraryOptions(track.Item).SaveSubtitlesWithMedia ? Path.GetDirectoryName(track.Source.Path)! : track.Item.GetInternalMetadataPath();
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, name);
    }

    /// <summary>
    /// Writes a new file and moves it into place, so a crash never leaves half a file, and a hard link (as torrent clients
    /// use) keeps its own unchanged copy.
    /// </summary>
    private void Replace(string path, byte[] content)
    {
        var temporary = path + ".timing-fix.tmp";
        monitor.ReportFileSystemChangeBeginning(path);
        try
        {
            File.WriteAllBytes(temporary, content);
            if (!OperatingSystem.IsWindows() && File.Exists(path))
            {
                try
                {
                    File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    logger.LogDebug(ex, "Couldn't copy the permissions of {Path}", path);
                }
            }

            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }

            monitor.ReportFileSystemChangeComplete(path, false);
        }
    }

    /// <summary>
    /// Lets Jellyfin look at the video's files again. A file more or less renumbers the subtitles inside the video, while Jellyfin
    /// keeps what it took out of the video under the old numbers, and would show the wrong language. So that is thrown away.
    /// </summary>
    private void Refresh(BaseItem item, bool renumbered)
    {
        var options = new MetadataRefreshOptions(new DirectoryService(fileSystem));
        if (!renumbered)
        {
            providers.QueueRefresh(item.Id, options, RefreshPriority.High);
            return;
        }

        _ = Task.Run(async () =>
        {
            await _refresh.WaitAsync().ConfigureAwait(false);
            try
            {
                await providers.RefreshFullItem(item, options, CancellationToken.None).ConfigureAwait(false);
                foreach (var source in sources.GetStaticMediaSources(item, false))
                {
                    if (paths.GetSubtitleFolderPath(source.Id) is { } folder && Directory.Exists(folder))
                    {
                        Directory.Delete(folder, true);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Couldn't refresh {Title}", item.Name);
            }
            finally
            {
                _refresh.Release();
            }
        });
    }

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    private State Load()
    {
        if (_state is not null)
        {
            return _state;
        }

        try
        {
            _state = File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) : null;
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "The list of changes is damaged; a copy is kept as history.json.bad");
            File.Copy(StatePath, StatePath + ".bad", true);
        }

        _state ??= new State(new(), new());
        return _state = _state with { ByHand = _state.ByHand ?? new(StringComparer.Ordinal) };
    }

    private static void Save(State state)
    {
        Directory.CreateDirectory(Plugin.DataFolder);
        File.WriteAllText(StatePath + ".tmp", JsonSerializer.Serialize(state));
        File.Move(StatePath + ".tmp", StatePath, true);
    }
}
