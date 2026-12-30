using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Jellyfin.Plugin.SubtitleTimingFix.Timing;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whisper.net;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>Someone's request to fix one track.</summary>
public sealed class FixJob
{
    public Guid Id { get; } = Guid.NewGuid();

    public required string Key { get; init; }

    public required Guid UserId { get; init; }

    /// <summary>Gets or sets waiting, running, done or failed.</summary>
    public string State { get; set; } = "waiting";

    public string Message { get; set; } = "Waiting for another subtitle fix to finish…";

    public Change? Change { get; set; }

    /// <summary>Gets or sets the track that has the moved subtitles.</summary>
    public string? TrackId { get; set; }

    public DateTime Finished { get; set; } = DateTime.MaxValue;

    /// <summary>Gets or sets a value indicating whether it's one of many, so it lets others go first and shares the processor.</summary>
    public bool OneOfMany { get; set; }

    /// <summary>Gets or sets what ends when the job does.</summary>
    public Task Work { get; set; } = Task.CompletedTask;
}

/// <summary>How far trying all failed ones again is.</summary>
public sealed class RetryRun(int total) : IDisposable
{
    private int _done;
    private int _fixed;

    public int Total => total;

    public int Done => _done;

    /// <summary>Gets how many are right now: moved, or on time after all.</summary>
    public int Fixed => _fixed;

    public bool Running { get; set; } = true;

    public bool Stopped { get; set; }

    internal CancellationTokenSource Stop { get; } = new();

    internal void Add(bool right)
    {
        if (right)
        {
            Interlocked.Increment(ref _fixed);
        }

        Interlocked.Increment(ref _done);
    }

    public void Dispose() => Stop.Dispose();
}

/// <summary>The subtitles belong to another video, so moving them is no use.</summary>
public sealed class WrongVideoException(string message, Episode? home, Track? owner) : NoMatchException(message)
{
    /// <summary>Gets the subtitles for this video that are with another episode, when they were found.</summary>
    public Track? Owner => owner;

    /// <summary>Gets the episode that they are for, when it was found.</summary>
    public Episode? Home => home;
}

/// <summary>How checking one track of many ended.</summary>
public enum FixOutcome
{
    /// <summary>It was off and has been moved.</summary>
    Moved,

    /// <summary>It was fine.</summary>
    OnTime,

    /// <summary>It couldn't be matched and was left alone.</summary>
    NoMatch,

    /// <summary>Something couldn't be read or written.</summary>
    Problem
}

/// <summary>Fixes a few tracks at a time, as many as the settings allow, so listening never takes more than its share of the server.</summary>
public sealed class FixQueue(
    SubtitleStore store,
    AudioReader audio,
    ModelStore models,
    GpuChoice gpu,
    ILocalizationManager languages,
    IHostApplicationLifetime lifetime,
    ILogger<FixQueue> logger)
{
    private const int MostWaiting = 50;
    private const int Most = 8;
    private readonly ConcurrentDictionary<Guid, FixJob> _jobs = new();
    private Lanes? _made;
    private int _comparing;
    private (DateTime When, Specs Specs)? _specs;
    private static readonly Lock First = new();
    private readonly Lock _measure = new();
    private readonly Lock _lock = new();

    private static string LibraryFolder => Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!;

    private Lanes Turns => LazyInitializer.EnsureInitialized(ref _made, () => new Lanes(() => Together));

    /// <summary>Waits until no subtitles are being worked on, and keeps others from starting until the result is disposed.</summary>
    public Task<IDisposable> AloneAsync(CancellationToken cancellationToken) => Turns.EnterAsync(null, true, cancellationToken);

    /// <summary>Gets how many subtitles may be worked on at the same time.</summary>
    public int Together => Plugin.Instance?.Configuration.Together is > 0 and var chosen ? Math.Min(chosen, Most) : Automatic;

    /// <summary>Gets the number that suits this server.</summary>
    private int Automatic => Server().Choose(ModelStore.Chosen.Megabytes);

    /// <summary>What the server has. Measured while nothing runs, because running ones use some of it themselves.</summary>
    private Specs Server()
    {
        var idle = (_made?.Running ?? 0) == 0; // not inside the lock: the turns ask for this number inside theirs
        lock (_measure)
        {
            if (_specs is not { } known || (idle && known.When < DateTime.UtcNow.AddSeconds(-30)))
            {
                _specs = known = (DateTime.UtcNow, Specs.Read());
            }

            return known.Specs;
        }
    }

    /// <summary>What the settings page says about working on several at the same time.</summary>
    public object TogetherInfo()
    {
        var server = Server();
        return new { Now = Together, Automatic, server.Processors, server.FreeMegabytes };
    }

    /// <summary>The processor threads for one subtitle.</summary>
    /// <param name="share">Whether to share them with the others that are worked on now. Not when a person is waiting for it.</param>
    private int Threads(bool share)
    {
        var running = share ? Math.Max(1, Turns.Running) : 1;
        return Plugin.Instance?.Configuration.Threads is > 0 and var chosen
            ? Math.Max(1, Math.Min(chosen, Environment.ProcessorCount) / running)
            : Math.Clamp(Environment.ProcessorCount / 2 / running, 1, 4);
    }

    public FixJob? Find(Guid id) => _jobs.GetValueOrDefault(id);

    /// <summary>Starts fixing a track. The same track asked for twice is one job. Null when too many are waiting.</summary>
    /// <param name="track">The subtitles.</param>
    /// <param name="userId">Who asked.</param>
    /// <param name="many">Set when it's one of many: stops it.</param>
    public FixJob? Start(Track track, Guid userId, CancellationToken? many = null)
    {
        lock (_lock)
        {
            foreach (var old in _jobs.Values.Where(j => j.Finished < DateTime.UtcNow.AddHours(-1)).ToList())
            {
                _jobs.TryRemove(old.Id, out _);
            }

            var active = _jobs.Values.Where(j => j.State is "waiting" or "running").ToList();
            if (active.FirstOrDefault(j => j.Key == track.Key) is { } same)
            {
                same.OneOfMany &= many is not null;
                return same;
            }

            if (active.Count >= MostWaiting)
            {
                return null;
            }

            var job = new FixJob { Key = track.Key, UserId = userId, OneOfMany = many is not null };
            _jobs[job.Id] = job;
            job.Work = Task.Run(() => RunAsync(job, track, many ?? lifetime.ApplicationStopping));
            return job;
        }
    }

    /// <summary>Gets the last time all failed ones were tried again, since Jellyfin started.</summary>
    public RetryRun? Retry { get; private set; }

    /// <summary>Tries everything again that couldn't be matched, in the background.</summary>
    public void RetryAll(Guid userId)
    {
        lock (_lock)
        {
            if (Retry is { Running: true })
            {
                return;
            }

            _ = store.ForgetDeleted();
            var failures = store.Failures();
            Retry?.Dispose();
            Retry = new RetryRun(failures.Count);
            var run = Retry;
            _ = Task.Run(() => RetryAsync(run, failures, userId));
        }
    }

    public void StopRetry()
    {
        lock (_lock)
        {
            if (Retry is { Running: true } run)
            {
                run.Stopped = true;
                run.Stop.Cancel();
            }
        }
    }

    private async Task RetryAsync(RetryRun run, IReadOnlyList<Failure> failures, Guid userId)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token, lifetime.ApplicationStopping);
        try
        {
            await Parallel.ForEachAsync(failures, new ParallelOptions { MaxDegreeOfParallelism = Most, CancellationToken = stop.Token }, async (failure, token) =>
            {
                var right = false;
                try
                {
                    right = await RetryAsync(failure, userId, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Couldn't try the subtitles of {Title} again", failure.Title);
                }

                if (right || !token.IsCancellationRequested)
                {
                    run.Add(right);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped. The rest is still in the list.
        }
        finally
        {
            lock (_lock)
            {
                run.Running = false;
            }
        }
    }

    private async Task<bool> RetryAsync(Failure failure, Guid userId, CancellationToken cancellationToken)
    {
        if (!store.Failures().Any(f => f.Key == failure.Key) || store.FindVideo(failure.ItemId, null) is not { } video)
        {
            return false; // taken off the list meanwhile, or the video is gone
        }

        if (store.Tracks(video).FirstOrDefault(t => t.Key == failure.Key) is not { } track)
        {
            store.RemoveFailure(failure.Key);
            return false;
        }

        FixJob? job;
        while ((job = Start(track, userId, cancellationToken)) is null)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }

        // Its own jobs end by themselves when stopped. Waiting for that keeps the next run from joining one that is ending.
        await (job.OneOfMany ? job.Work : job.Work.WaitAsync(cancellationToken)).ConfigureAwait(false);
        return job.State == "done";
    }

    private async Task RunAsync(FixJob job, Track track, CancellationToken stopping)
    {
        IDisposable turn;
        try
        {
            turn = await Turns.EnterAsync(store.Target(track), !job.OneOfMany, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            job.Message = "This was stopped.";
            job.Finished = DateTime.UtcNow;
            job.State = "failed";
            return;
        }

        try
        {
            job.State = "running";
            job.Message = "Reading the subtitles…";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            limit.CancelAfter(TimeSpan.FromMinutes(20));
            await FixAsync(job, track, limit.Token).ConfigureAwait(false);
            job.State = "done";
        }
        catch (Exception ex)
        {
            job.Message = ex switch
            {
                NoMatchException or IOException or PlatformNotSupportedException => ex.Message,
                FormatException => "This subtitle file has no times that the plugin can read.",
                OperationCanceledException when stopping.IsCancellationRequested => "This was stopped.",
                OperationCanceledException => "This took too long and was stopped.",
                _ => "Something went wrong. The details are in Jellyfin's log."
            };
            if (ex is NoMatchException)
            {
                logger.LogInformation("No match for {Title} ({Track}): {Reason}", track.Title, track.Name, ex.Message);
                store.AddFailure(track, ex.Message, ex as WrongVideoException);
            }
            else if (!stopping.IsCancellationRequested)
            {
                logger.LogError(ex, "Couldn't fix the subtitles of {Title} ({Track})", track.Title, track.Name);
            }

            job.State = "failed";
        }
        finally
        {
            job.Finished = DateTime.UtcNow;
            turn.Dispose();
        }
    }

    private async Task FixAsync(FixJob job, Track track, CancellationToken cancellationToken)
    {
        if (!SpeechEngine.Supported)
        {
            throw new PlatformNotSupportedException("This plugin can only listen to audio when Jellyfin runs on Linux (x64 or arm64). An administrator can still move the subtitles by hand.");
        }

        var (original, cues, request) = await PrepareAsync(track, false, cancellationToken).ConfigureAwait(false);

        // The first time, the speech model still has to come from the internet, which can take long. Try without it meanwhile.
        var download = request.CompareWords ? models.Start(ModelStore.Chosen) : null;
        var model = download is { IsCompletedSuccessfully: true } ? await download.ConfigureAwait(false) : null;

        job.Message = "Listening to the audio…";
        Alignment alignment;
        try
        {
            alignment = await AlignTrackAsync(track, cues, request, model, job.OneOfMany, true, true, cancellationToken).ConfigureAwait(false);
        }
        catch (NoMatchException) when (model is null && download is not null)
        {
            job.Message = $"Downloading the speech model ({ModelStore.Chosen.Megabytes} MB, only the first time)…";
            try
            {
                model = await download.WaitAsync(TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                throw new NoMatchException("The plugin couldn't match these subtitles, and the speech model that could help couldn't be downloaded.");
            }
            catch (TimeoutException)
            {
                throw new NoMatchException("The speech model is still being downloaded. Try again later.");
            }

            job.Message = "Listening to the audio…";
            alignment = await AlignTrackAsync(track, cues, request, model, job.OneOfMany, true, true, cancellationToken).ConfigureAwait(false);
        }

        if (alignment.Points is null && alignment.Scale == 1 && Math.Abs(alignment.Offset) < 0.15)
        {
            job.Message = "These subtitles are already on time, so nothing was changed.";
            store.RemoveFailure(track.Key);
        }
        else
        {
            job.Message = "Saving…";
            job.Change = await store.SaveAsync(track, original, alignment, false, job.UserId, cancellationToken).ConfigureAwait(false);
            job.TrackId = track.IdAfter(job.Change);
            job.Message = Describe(job.Change);
        }

        if (model is not null && gpu.ShouldCompare() && Interlocked.Exchange(ref _comparing, 1) == 0)
        {
            _ = Task.Run(() => CompareAsync(request, cues, model, lifetime.ApplicationStopping), CancellationToken.None);
        }
    }

    /// <summary>
    /// Whether to look for the episode that wrong subtitles are for. It takes up to two minutes a file, so a sync only does it when
    /// they are then moved. When a person asks for one it's always done.
    /// </summary>
    private static bool FindsHome(bool isNew) => Plugin.Instance?.Configuration.MoveWrong is var when && (when == "all" || (isNew && when == "new"));

    /// <summary>Checks one of many tracks, and moves it if it's off by enough to notice.</summary>
    public async Task<FixOutcome> CheckAsync(Track track, SyncRequest sync, CancellationToken cancellationToken, bool? find = null)
    {
        var isNew = sync.Id == Guid.Empty;
        using var turn = await Turns.EnterAsync(store.Target(track), false, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!SpeechEngine.Supported)
            {
                return FixOutcome.Problem;
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromMinutes(20));
            var (original, cues, request) = await PrepareAsync(track, true, limit.Token).ConfigureAwait(false);
            var model = request.CompareWords ? ModelStore.Find(ModelStore.Chosen) : null;
            var alignment = await AlignTrackAsync(track, cues, request, model, true, sync.Embedded, find ?? FindsHome(isNew), limit.Token).ConfigureAwait(false);
            if (model is not null && gpu.ShouldCompare() && Interlocked.Exchange(ref _comparing, 1) == 0)
            {
                _ = Task.Run(() => CompareAsync(request, cues, model, lifetime.ApplicationStopping), CancellationToken.None);
            }

            // The biggest difference anywhere in the video, because another speed can be right in one place.
            var most = cues.Max(c => Math.Abs(alignment.Off(c.Start)));
            if (most < BulkSync.Least)
            {
                store.RemoveFailure(track.Key);
                return FixOutcome.OnTime;
            }

            await store.SaveAsync(track, original, alignment, false, sync.UserId, limit.Token, sync).ConfigureAwait(false);
            return FixOutcome.Moved;
        }
        catch (TooFewLinesException)
        {
            return FixOutcome.NoMatch; // signs or a few words; nothing to do by hand either
        }
        catch (NoMatchException ex)
        {
            logger.LogInformation("No match for {Title} ({Track}): {Reason}", track.Title, track.Name, ex.Message);
            if (!track.Stream.IsForced)
            {
                store.AddFailure(track, ex.Message, ex as WrongVideoException, isNew); // forced ones would fill the list, and are rarely worth the work
            }

            return FixOutcome.NoMatch;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't check the subtitles of {Title} ({Track})", track.Title, track.Name);
            return FixOutcome.Problem;
        }
    }

    private readonly ConcurrentDictionary<string, string> _spoken = new();

    private async Task<(byte[] Original, IReadOnlyList<Cue> Cues, AlignRequest Request)> PrepareAsync(Track track, bool many, CancellationToken cancellationToken)
    {
        var original = await store.ReadAsync(track, cancellationToken).ConfigureAwait(false);
        var cues = SubtitleDocument.Parse(original).Cues;
        var voice = PickAudio(track) ?? throw new NoMatchException("This video has no audio.");
        var written = Code(track.Stream.Language);

        // Many files don't say which language is spoken. Once heard, it's known for the video's other subtitles too.
        var untold = $"{track.Source.Path}|{track.Source.Size}|{track.IndexInFile(voice)}";
        var spoken = Code(voice.Language) ?? _spoken.GetValueOrDefault(untold);
        var request = new AlignRequest(
            (track.Source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond,
            spoken ?? "auto",
            spoken is null || written is null || spoken == written,
            (start, length, token) => audio.SamplesAsync(track.Source.Path, track.IndexInFile(voice), start, length, token),
            many,
            spoken is not null && spoken == written,
            written,
            language =>
            {
                if (_spoken.Count > 5000)
                {
                    _spoken.Clear();
                }

                _spoken[untold] = language;
            });
        return (original, cues, request);
    }

    /// <summary>What turns speech into text, and what is busy right now, for the settings page.</summary>
    public object Using()
    {
        var setting = Plugin.Instance?.Configuration.Processor;
        var speed = gpu.Read();
        var known = SpeechEngine.GpuFound || SpeechEngine.NoGpu || setting == "cpu" || speed.Waiting();
        bool? card = known ? SpeechEngine.GpuFound && gpu.UseGpu() : null;
        return new
        {
            Gpu = card,
            Why = card switch
            {
                null => "Which one is known after the first check since Jellyfin started.",
                true => setting == "gpu" ? "As chosen in Settings." : speed.Cpu is null ? "It's compared with the processor after the first fix." : "It's the faster one on this server.",
                false => setting == "cpu" ? "As chosen in Settings."
                    : speed.GpuProblem ?? (SpeechEngine.Skipped ? "The graphics card can be used once Jellyfin has restarted." : SpeechEngine.NoGpu ? "No graphics card that can do this was found." : "It's the faster one on this server.")
            },
            Retry = card == false ? gpu.Retry() : null,
            SpeechEngine.Doing
        };
    }

    /// <summary>Forced subtitles only have the lines in another language. Those are too few to go by, so the full subtitles help.</summary>
    /// <param name="track">The subtitles to move.</param>
    /// <param name="cues">Their lines.</param>
    /// <param name="request">About the video.</param>
    /// <param name="model">The speech model, or null when it isn't there or can't help.</param>
    /// <param name="share">Whether to share the processor with other checks.</param>
    /// <param name="embedded">Whether full subtitles inside the video may be used, which means reading the whole video.</param>
    /// <param name="find">Whether to listen to other episodes when these subtitles are for one of those.</param>
    /// <param name="cancellationToken">Stops it.</param>
    private async Task<Alignment> AlignTrackAsync(Track track, IReadOnlyList<Cue> cues, AlignRequest request, string? model, bool share, bool embedded, bool find, CancellationToken cancellationToken)
    {
        if (!track.Stream.IsForced)
        {
            try
            {
                return await AlignAsync(cues, request, model, share, cancellationToken).ConfigureAwait(false);
            }
            catch (NoMatchException ex)
            {
                if (await FollowInsideAsync(track, cues, cancellationToken).ConfigureAwait(false) is { } inside)
                {
                    return inside;
                }

                if (ex is OtherVideoException other)
                {
                    var home = await HomeAsync(track, cues, request, other.Heard, model, share, find ? 12 : 0, cancellationToken).ConfigureAwait(false);
                    var owner = await OwnerAsync(track, other.Heard, cancellationToken).ConfigureAwait(false);
                    var message = (home, owner) switch
                    {
                        (null, null) => ex.Message,
                        (null, _) => $"These subtitles are for another episode. The ones for this episode are with {Label(owner!.Item as Episode)}.",
                        (_, null) => $"These subtitles are for {Label(home)}.",
                        _ => $"These subtitles are for {Label(home)}. The ones for this episode are with {Label(owner.Item as Episode)}."
                    };
                    throw new WrongVideoException(message, home, owner);
                }

                throw;
            }
        }

        var language = Code(track.Stream.Language);
        var full = store.Tracks(track.Item)
            .Where(t => t.Source.Id == track.Source.Id && t.Id != track.Id && !t.Stream.IsForced && Code(t.Stream.Language) == language && (t.Stream.IsExternal || embedded))
            .OrderByDescending(t => t.Stream.IsExternal)
            .ThenBy(t => t.Stream.IsHearingImpaired)
            .Take(3).ToList();
        foreach (var other in full)
        {
            Alignment? found;
            try
            {
                var lines = SubtitleDocument.Parse(await store.ReadAsync(other, cancellationToken).ConfigureAwait(false)).Cues;
                if (lines.Count <= cues.Count || LineMatcher.Find(cues, lines, t => t) is null)
                {
                    continue; // costs nothing, unlike listening
                }

                // The full subtitles can be off themselves.
                var right = await AlignAsync(lines, request, model, share, cancellationToken).ConfigureAwait(false);
                found = LineMatcher.Find(cues, lines, right.Apply);
            }
            catch (Exception ex) when (ex is NoMatchException or FormatException or IOException)
            {
                logger.LogInformation("{Name} can't help with the forced subtitles of {Title}: {Reason}", other.Name, track.Title, ex.Message);
                continue;
            }

            if (found is not null)
            {
                logger.LogInformation("The forced subtitles of {Title} follow {Name}", track.Title, other.Name);
                return found;
            }
        }

        try
        {
            return await AlignAsync(cues, request, model, share, cancellationToken).ConfigureAwait(false);
        }
        catch (NoMatchException)
        {
            throw new NoMatchException(full.Count == 0
                ? "Forced subtitles have too few lines to match by listening. Add full subtitles in the same language, and try again: the plugin then uses those."
                : "These forced subtitles have too few lines to match by listening, and the full subtitles of this video don't have the same lines or couldn't be matched either.");
        }
    }

    /// <summary>
    /// When listening isn't enough, as with a translation: subtitles inside the video are nearly always on time, so the lines can
    /// follow those, whatever their language. It takes reading the whole video, so it's only done then.
    /// </summary>
    private async Task<Alignment?> FollowInsideAsync(Track track, IReadOnlyList<Cue> cues, CancellationToken cancellationToken)
    {
        if (!track.Stream.IsExternal)
        {
            return null;
        }

        var language = Code(track.Stream.Language);
        var inside = track.Source.MediaStreams
            .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal && !s.IsForced && s.Codec?.ToLowerInvariant() is not ("dvb_teletext" or "eia_608" or "eia_708"))
            .OrderByDescending(s => language is not null && Code(s.Language) == language && s.IsTextSubtitleStream)
            .ThenByDescending(s => s.IsTextSubtitleStream)
            .ThenBy(s => s.Title?.Contains("sign", StringComparison.OrdinalIgnoreCase) == true || s.Title?.Contains("song", StringComparison.OrdinalIgnoreCase) == true)
            .Take(3).ToList();
        foreach (var stream in inside)
        {
            try
            {
                var same = stream.IsTextSubtitleStream && language is not null && Code(stream.Language) == language;
                var lines = stream.IsTextSubtitleStream
                    ? SubtitleDocument.Parse(await store.ReadAsync(new Track(track.Item, track.Source, stream), cancellationToken).ConfigureAwait(false)).Cues
                    : await audio.PictureTimesAsync(track.Source.Path, track.IndexInFile(stream), cancellationToken).ConfigureAwait(false);
                var found = OtherSubtitles.Find(cues, lines, same);
                logger.LogInformation("{Name} inside the video {Result} the subtitles of {Title}", stream.DisplayTitle ?? "Subtitles", found is null ? "can't help with" : "match", track.Title);
                if (found is not null)
                {
                    return found;
                }
            }
            catch (Exception ex) when (ex is FormatException or IOException)
            {
                logger.LogInformation("{Name} inside the video can't help with the subtitles of {Title}: {Reason}", stream.DisplayTitle ?? "Subtitles", track.Title, ex.Message);
            }
        }

        return null;
    }

    /// <summary>The subtitles of another episode of the same season that have what was heard, when there are any.</summary>
    private async Task<Track?> OwnerAsync(Track track, IReadOnlyList<IReadOnlyList<HeardWord>> heard, CancellationToken cancellationToken)
    {
        if (track.Item is not Episode episode)
        {
            return null;
        }

        var language = Code(track.Stream.Language);
        foreach (var other in store.Neighbors(episode).Take(40))
        {
            foreach (var candidate in store.Tracks(other).Where(t => t.Stream.IsExternal && !t.Stream.IsForced && Code(t.Stream.Language) == language).Take(4))
            {
                try
                {
                    var lines = SubtitleDocument.Parse(await store.ReadAsync(candidate, cancellationToken).ConfigureAwait(false)).Cues;
                    if (heard.Count(h => IsIn(h, lines)) >= 2)
                    {
                        return candidate;
                    }
                }
                catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Couldn't read the subtitles of {Title}", other.Name);
                }
            }
        }

        return null;
    }

    private static bool IsIn(IReadOnlyList<HeardWord> heard, IReadOnlyList<Cue> lines) => TextMatcher.Find(heard, lines) is { } match && Math.Abs(match.Offset) < 300;

    /// <summary>What was heard in an episode, so a season with many wrong files is only listened to once.</summary>
    private sealed class Listened
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);

        public List<IReadOnlyList<HeardWord>> Clips { get; } = [];

        public int Places { get; set; }

        public DateTime Used { get; set; }
    }

    private readonly ConcurrentDictionary<string, Listened> _listened = new();

    /// <summary>The episode of the same season that these subtitles are for, found by listening to the closest ones.</summary>
    private async Task<Episode?> HomeAsync(Track track, IReadOnlyList<Cue> cues, AlignRequest request, IReadOnlyList<IReadOnlyList<HeardWord>> heard, string? model, bool share, int closest, CancellationToken stopping)
    {
        double[] places = [0.2, 0.4, 0.6, 0.8];
        if (track.Item is not Episode episode || model is null || !track.Stream.IsExternal)
        {
            return null;
        }

        if (_listened.Count > 400)
        {
            foreach (var old in _listened.OrderBy(l => l.Value.Used).Take(200).ToList())
            {
                _listened.TryRemove(old.Key, out _);
            }
        }

        string KeyOf(Track t, MediaStream voice) => $"{t.Source.Path}|{voice.Index}|{ModelStore.Chosen.Id}";
        if (PickAudio(track) is { } own)
        {
            // What was just heard here tells whether the next wrong file belongs here.
            var here = new Listened { Places = places.Length, Used = DateTime.UtcNow };
            here.Clips.AddRange(heard);
            _listened.TryAdd(KeyOf(track, own), here);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(TimeSpan.FromMinutes(6));
        var cancellationToken = limit.Token;
        var nearby = 0;
        foreach (var other in store.Neighbors(episode).Take(200))
        {
            nearby++;
            if (store.Source(other) is not { } source)
            {
                continue;
            }

            var there = new Track(other, source, track.Stream);
            if (PickAudio(there) is not { } voice || Code(voice.Language) != request.SpeechLanguage)
            {
                continue;
            }

            // Further away only what was heard already, which costs nothing.
            if (nearby > closest && !_listened.ContainsKey(KeyOf(there, voice)))
            {
                continue;
            }

            var known = _listened.GetOrAdd(KeyOf(there, voice), _ => new Listened());
            var entered = false;
            try
            {
                await known.Turn.WaitAsync(cancellationToken).ConfigureAwait(false);
                entered = true;
                known.Used = DateTime.UtcNow;
                var matches = known.Clips.Count(c => IsIn(c, cues));
                var length = (source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
                var about = request with
                {
                    Duration = length,
                    ReadAudio = (start, seconds, token) => audio.SamplesAsync(source.Path, there.IndexInFile(voice), start, seconds, token)
                };

                // Two places have to match. After two that don't, more listening is no use.
                while (nearby <= closest && matches < 2 && known.Clips.Count - matches < 2 && known.Places < places.Length)
                {
                    var words = await WithEngineAsync(model, share, engine => Aligner.HearAsync(engine, about, length * places[known.Places], cancellationToken)).ConfigureAwait(false);
                    known.Places++;
                    if (words.Count > 0)
                    {
                        known.Clips.Add(words);
                        matches += IsIn(words, cues) ? 1 : 0;
                    }
                }

                if (matches >= 2)
                {
                    logger.LogInformation("The subtitles of {Title} are for {Other}", track.Title, there.Title);
                    return other as Episode;
                }
            }
            catch (IOException ex)
            {
                logger.LogDebug(ex, "Couldn't listen to {Title}", there.Title);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                return null; // took too long; that they are wrong is known anyway
            }
            finally
            {
                if (entered)
                {
                    known.Turn.Release();
                }
            }
        }

        return null;
    }

    /// <summary>An episode of the same show in a few words.</summary>
    public static string Label(Episode? episode)
        => episode is null ? string.Empty
            : $"{(episode.ParentIndexNumber is { } s ? $"S{s:00}" : string.Empty)}{(episode.IndexNumber is { } n ? $"E{n:00}" : string.Empty)} {episode.Name}".Trim();

    private Task<Alignment> AlignAsync(IReadOnlyList<Cue> cues, AlignRequest request, string? model, bool share, CancellationToken cancellationToken)
    {
        void Log(string line) => logger.LogInformation("{Line}", line);
        return WithEngineAsync(model, share, engine => new Aligner(engine, Log).AlignAsync(cues, request, cancellationToken));
    }

    /// <summary>What is said in a piece of the video, for an administrator to compare with the subtitles. Null without a speech model.</summary>
    public async Task<string?> HeardAsync(Track track, double start, double length, CancellationToken cancellationToken)
    {
        if (!SpeechEngine.Supported || ModelStore.Find(ModelStore.Chosen) is not { } path || PickAudio(track) is not { } voice)
        {
            return null;
        }

        var samples = await audio.SamplesAsync(track.Source.Path, track.IndexInFile(voice), start, length, cancellationToken).ConfigureAwait(false);
        var words = await WithEngineAsync(path, false, async engine => engine.FindSpeech(samples).Count == 0 ? [] : await engine.ReadAsync(samples, Code(voice.Language) ?? "auto", cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        var text = new System.Text.StringBuilder();
        foreach (var word in words)
        {
            text.Append(text.Length > 0 && !TextMatcher.WithoutSpaces(word.Text[0]) ? " " : string.Empty).Append(word.Text);
        }

        return text.ToString();
    }

    /// <summary>Does something with the graphics card or the processor, whichever is right here.</summary>
    private async Task<T> WithEngineAsync<T>(string? model, bool share, Func<SpeechEngine, Task<T>> work)
    {
        using (var engine = FirstEngine())
        {
            if (model is null)
            {
                return await work(engine).ConfigureAwait(false);
            }
        }

        if (SpeechEngine.GpuFound && gpu.UseGpu())
        {
            try
            {
                using var engine = Engine(model, true, share);
                return await work(engine).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (NoMatchException or OperationCanceledException or IOException))
            {
                logger.LogWarning(ex, "The graphics card couldn't be used, so the processor does it");
                gpu.Failed(ex);
            }
        }

        using (var engine = Engine(model, false, share))
        {
            return await work(engine).ConfigureAwait(false);
        }
    }

    /// <summary>Times the graphics card and the processor on the same half minute, start-up included.</summary>
    private async Task CompareAsync(AlignRequest request, IReadOnlyList<Cue> cues, string model, CancellationToken stopping)
    {
        IDisposable turn;
        try
        {
            turn = await Turns.EnterAsync(null, false, stopping).ConfigureAwait(false); // nothing else may disturb the measurement
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (!SpeechEngine.GpuFound || !gpu.ShouldCompare())
            {
                return;
            }

            var samples = await request.ReadAudio(cues[cues.Count / 2].Start, 30, stopping).ConfigureAwait(false);
            async Task<double> TimeAsync(bool useGpu)
            {
                var watch = Stopwatch.StartNew();
                using var engine = Engine(model, useGpu);
                await engine.ReadAsync(samples, request.SpeechLanguage, stopping).ConfigureAwait(false);
                await engine.ReadAsync(samples, request.SpeechLanguage, stopping).ConfigureAwait(false);
                return Math.Round(watch.Elapsed.TotalSeconds, 2);
            }

            double card;
            try
            {
                card = await TimeAsync(true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or IOException))
            {
                gpu.Failed(ex);
                throw;
            }

            if (!SpeechEngine.GpuFound)
            {
                return; // there was no usable driver, so that was the processor
            }

            var processor = await TimeAsync(false).ConfigureAwait(false);
            gpu.Measured(card, processor);
            logger.LogInformation("Listening to a minute of audio takes {Gpu} s on the graphics card and {Cpu} s on the processor", card, processor);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't compare the graphics card with the processor");
        }
        finally
        {
            Volatile.Write(ref _comparing, 0);
            turn.Dispose();
        }
    }

    /// <summary>An engine that only detects voices. The first one also loads the graphics drivers, which is where a bad one would crash.</summary>
    private SpeechEngine FirstEngine()
    {
        if (SpeechEngine.Loaded)
        {
            return Engine(null, false);
        }

        lock (First)
        {
            SpeechEngine.AllowGpu = gpu.MayLoad();
            SpeechEngine.GpuInUse = busy =>
            {
                if (busy)
                {
                    GpuChoice.MarkBusy(false);
                }
                else
                {
                    GpuChoice.ClearBusy();
                }
            };
            SpeechEngine.GpuWorked = gpu.Worked;
            if (SpeechEngine.Loaded || !SpeechEngine.AllowGpu)
            {
                return Engine(null, false);
            }

            GpuChoice.MarkBusy(true);
            try
            {
                return Engine(null, false);
            }
            finally
            {
                GpuChoice.ClearBusy();
            }
        }
    }

    private SpeechEngine Engine(string? model, bool useGpu, bool share = false)
        => new(VoiceModel(), model, ModelStore.Chosen.Heads, Threads(share), useGpu, LibraryFolder);

    /// <summary>The voice detector's file, taken out of the plugin the first time.</summary>
    private static string VoiceModel()
    {
        const string Name = "silero-v6.2.0.bin";
        var path = Path.Combine(Plugin.DataFolder, "models", Name);
        lock (First)
        {
            if (File.Exists(path))
            {
                return path;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = typeof(Plugin).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.{Name}")!;
            using (var target = File.Create(path + ".part"))
            {
                source.CopyTo(target);
            }

            File.Move(path + ".part", path, true);
        }

        return path;
    }

    /// <summary>The audio in the subtitles' language if there is one, otherwise the one Jellyfin plays by default. Never a commentary.</summary>
    internal MediaStream? PickAudio(Track track)
    {
        var all = track.Source.MediaStreams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).ToList();
        var usable = all.Where(s => s.Title?.Contains("comment", StringComparison.OrdinalIgnoreCase) != true
            && s.Title?.Contains("descri", StringComparison.OrdinalIgnoreCase) != true).ToList();
        usable = usable.Count > 0 ? usable : all;
        var written = Code(track.Stream.Language);
        return usable.FirstOrDefault(s => written is not null && Code(s.Language) == written)
            ?? usable.FirstOrDefault(s => s.Index == track.Source.DefaultAudioStreamIndex)
            ?? usable.FirstOrDefault(s => s.IsDefault)
            ?? usable.FirstOrDefault();
    }

    /// <summary>Two-letter code that the speech model knows, or null when the language is unknown.</summary>
    private string? Code(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.ToLowerInvariant() is "und" or "mis" or "mul" or "zxx" or "unk")
        {
            return null;
        }

        var code = (languages.FindLanguageInfo(language)?.TwoLetterISOLanguageName ?? language).ToLowerInvariant().Split('-', '_')[0];
        return code switch { "nb" or "nob" => "no", "iw" => "he", "fil" => "tl", "yue" or "cmn" => "zh", _ => code };
    }

    /// <summary>Whether the administrator wants subtitles in this language checked when nobody picked them.</summary>
    public bool IsWanted(Track track)
    {
        var wanted = Plugin.Instance?.Configuration.Languages;
        return wanted is null or [] || wanted.Any(w => Code(w) == Code(track.Stream.Language));
    }

    public static string Describe(Change change)
        => DescribeMove(change) + (change.Created
            ? " Saved as a new subtitle track named \"Timing fixed\"; pick it in the player."
            : " Start the video again to see the difference.");

    /// <summary>What was changed, without what to do next.</summary>
    public static string DescribeMove(Change change)
    {
        if (change.Note is not null)
        {
            return change.Note;
        }

        if (change.Deleted)
        {
            return "Deleted.";
        }

        static string By(double offset) => $"{Math.Abs(offset).ToString("0.0", CultureInfo.InvariantCulture)} seconds {(offset > 0 ? "later" : "earlier")}";
        var offset = Math.Abs(change.Offset).ToString("0.0", CultureInfo.InvariantCulture);
        return change.OffsetEnd is { } end
            ? $"Moved {By(change.Offset)} at the start and {By(end)} at the end, with the lines in between matched along the way."
            : change.Scale == 1
            ? $"Moved {offset} seconds {(change.Offset > 0 ? "later" : "earlier")}."
            : $"Changed the speed to match this video and moved {offset} seconds {(change.Offset > 0 ? "later" : "earlier")}.";
    }
}
