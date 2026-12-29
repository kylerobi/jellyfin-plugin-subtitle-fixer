using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Plugin.SubtitleTimingFix.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Listening;

/// <summary>Subtitles being made for one player.</summary>
public sealed class Viewer
{
    private readonly List<Line> _lines = [];
    private double _at;
    private bool _paused;
    private long _told = Stopwatch.GetTimestamp();

    public Guid Id { get; } = Guid.NewGuid();

    public required string Owner { get; init; }

    public required bool Live { get; init; }

    /// <summary>Gets starting, running, unavailable (the server is too busy), failed or ended.</summary>
    public string State { get; private set; } = "starting";

    public string? Message { get; set; }

    /// <summary>Gets or sets up to where the channel is there now, in the player's time.</summary>
    public double Edge { get; set; }

    /// <summary>Gets or sets how far behind the channel's newest sound the player should be, so subtitles are there in time.</summary>
    public double Behind { get; set; }

    /// <summary>Gets or sets the part of the time that is spent on this one's words.</summary>
    public double Load { get; set; }

    public CancellationTokenSource Stop { get; } = new();

    /// <summary>Gets where the player is now, going by what it last said.</summary>
    public double At
    {
        get
        {
            lock (_lines)
            {
                return _at + (_paused ? 0 : Math.Min(5, Quiet.TotalSeconds));
            }
        }
    }

    /// <summary>Gets how long ago the player last asked for new subtitles.</summary>
    public TimeSpan Quiet => Stopwatch.GetElapsedTime(Volatile.Read(ref _told));

    public bool Over => State is not ("starting" or "running");

    public void Tell(double at, bool paused)
    {
        lock (_lines)
        {
            _at = at;
            _paused = paused;
            Volatile.Write(ref _told, Stopwatch.GetTimestamp());
        }
    }

    public void Add(IEnumerable<Line> lines)
    {
        lock (_lines)
        {
            _lines.AddRange(lines);
        }
    }

    public IReadOnlyList<Line> After(int count)
    {
        lock (_lines)
        {
            return _lines.Skip(count).ToList();
        }
    }

    public void Running() => State = "running";

    public void End(string state, string? message)
    {
        Message = message;
        State = state;
        Load = 0;
    }
}

/// <summary>
/// Makes subtitles from the sound while someone watches. Everyone's sound goes through one speech engine, one piece at a time,
/// so the time that takes shows how much more this server can do.
/// </summary>
public sealed class Listener(
    FixQueue queue,
    AudioReader reader,
    ModelStore models,
    GpuChoice gpu,
    IMediaSourceManager sources,
    ITranscodeManager transcodes,
    IHostApplicationLifetime lifetime,
    ILogger<Listener> logger)
{
    /// <summary>The part of the time that may go to all of these together. The rest is for pieces that take longer than usual.</summary>
    private const double MostLoad = 0.7;

    /// <summary>How far ahead of the player to work, in seconds.</summary>
    private const double Ahead = 40;

    private const int Most = 12;

    /// <summary>A few seconds of sound that aren't text by now come too late for anyone.</summary>
    private static readonly TimeSpan TooLong = TimeSpan.FromSeconds(25);

    /// <summary>Browsers let a page in the background ask only once a minute.</summary>
    private static readonly TimeSpan Gone = TimeSpan.FromSeconds(75);

    private readonly ConcurrentDictionary<Guid, Viewer> _all = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private SpeechEngine? _engine;
    private string? _engineFor;
    private bool _onGpu;
    private int _users;

    /// <summary>Gets how many are being made now.</summary>
    public int Count => _all.Values.Count(l => !l.Over);

    /// <summary>Gets the part of the time that all of them take together.</summary>
    public double Load => _all.Values.Sum(l => l.Load);

    private static string Unavailable(bool live) => live
        ? "Subtitles on Live TV aren't available at this time."
        : "Subtitles made from the sound aren't available at this time.";

    public Viewer? Find(Guid id, string owner) => _all.GetValueOrDefault(id) is { } found && found.Owner == owner ? found : null;

    /// <summary>Starts with what a player is showing. Null when that can't be found.</summary>
    /// <param name="owner">Whose player it is.</param>
    /// <param name="device">Its device, which a channel must have been started from.</param>
    /// <param name="playSession">Jellyfin's id for what it plays, for a channel.</param>
    /// <param name="video">The movie or episode, or null for a channel.</param>
    /// <param name="sourceId">Which version of it.</param>
    /// <param name="audioIndex">The chosen sound, by Jellyfin's number.</param>
    /// <param name="at">Where the player is.</param>
    public Viewer? Start(string owner, string? device, string? playSession, Video? video, string? sourceId, int? audioIndex, double at)
    {
        foreach (var old in _all.Values.Where(l => l.Over && l.Quiet > TimeSpan.FromMinutes(2)).ToList())
        {
            _all.TryRemove(old.Id, out _);
        }

        ISound sound;
        string? language;
        if (video is null)
        {
            if (string.IsNullOrEmpty(playSession) || transcodes.GetTranscodingJob(playSession) is not { Type: TranscodingJobType.Hls, Path: not null } job
                || !string.Equals(job.DeviceId, device, StringComparison.Ordinal))
            {
                return null;
            }

            sound = new LiveSound(reader, transcodes, job);
            language = job.MediaSource?.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Audio)?.Language;
        }
        else
        {
            var all = sources.GetStaticMediaSources(video, false).Where(s => s.Protocol == MediaProtocol.File && !string.IsNullOrEmpty(s.Path)).ToList();
            var source = all.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault();
            var voices = source?.MediaStreams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).ToList();
            var voice = voices?.FirstOrDefault(s => s.Index == audioIndex) ?? voices?.FirstOrDefault(s => s.Index == source!.DefaultAudioStreamIndex) ?? voices?.FirstOrDefault();
            if (source is null || voice is null)
            {
                return null;
            }

            sound = new FileSound(reader, source.Path, new Track(video, source, voice).IndexInFile(voice), (source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond);
            language = voice.Language;
        }

        var listening = new Viewer { Owner = owner, Live = sound.Live };
        listening.Tell(at, false);
        if (Count >= Most)
        {
            listening.End("unavailable", Unavailable(sound.Live));
        }
        else
        {
            _ = Task.Run(() => RunAsync(listening, sound, queue.Code(language)), CancellationToken.None);
        }

        _all[listening.Id] = listening;
        return listening;
    }

    private async Task RunAsync(Viewer listening, ISound sound, string? language)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(listening.Stop.Token, lifetime.ApplicationStopping);
        Interlocked.Increment(ref _users);
        try
        {
            if (await BusyAsync(stop.Token).ConfigureAwait(false) is { } busy)
            {
                logger.LogInformation("No subtitles from the sound now: the server is {Busy:0}% busy", busy * 100);
                listening.End("unavailable", Unavailable(listening.Live));
                return;
            }

            var download = models.Start(ModelStore.Chosen);
            if (!download.IsCompleted)
            {
                listening.Message = $"Downloading the speech model ({ModelStore.Chosen.Megabytes} MB, only the first time)…";
            }

            var model = await download.WaitAsync(stop.Token).ConfigureAwait(false);
            listening.Message = null;
            await PrepareAsync(model, stop.Token).ConfigureAwait(false);
            await ListenAsync(listening, sound, language, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            listening.End("ended", null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't make subtitles from the sound");
            listening.End("failed", ex is IOException && models.Error is not null && ex.Message == models.Error ? ex.Message : "Subtitles couldn't be made from the sound. The details are in Jellyfin's log.");
        }
        finally
        {
            listening.Load = 0;
            if (Interlocked.Decrement(ref _users) == 0)
            {
                _ = Task.Run(PutAwayAsync, CancellationToken.None);
            }
        }
    }

    private async Task ListenAsync(Viewer listening, ISound sound, string? language, CancellationToken cancellationToken)
    {
        var writer = new SpeechWriter(() => _engine!, language, sound.Live);
        var done = new Covered();
        double late = 0, highest = 0;
        var measured = 0;
        var live = sound as LiveSound;
        live?.Refresh();

        // On a channel the player goes back a little, so start there.
        double Behind() => live is null ? 0 : live.LongestPiece + SpeechWriter.LongestInHurry + 2 + Math.Min(6, highest);
        var from = live is null ? listening.At : Math.Max(0, Math.Min(listening.At, live.Edge - Behind()));
        writer.MoveTo(from);
        done.MoveTo(from);
        var next = from;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (listening.Quiet > Gone)
            {
                listening.End("ended", null);
                return;
            }

            live?.Refresh();
            listening.Edge = live?.Edge ?? 0;
            listening.Behind = Behind();

            // The person went somewhere else in the video, or it goes faster than the words can be recognized.
            var at = listening.At;
            var needed = done.After(at);
            if (live is null ? (needed > next + 1 || needed < writer.Start - 1) : at > next + 5)
            {
                next = needed;
                writer.MoveTo(next);
                done.MoveTo(next);
            }

            if (next > at + Ahead)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var read = await sound.ReadAsync(next, cancellationToken).ConfigureAwait(false);
            if (read is { } part)
            {
                if (part.Samples.Length > 0)
                {
                    writer.Add(part.Start, part.Samples);
                }

                next = part.End;
            }
            else if (live is null)
            {
                await FinishAsync(true).ConfigureAwait(false);
                if (listening.Over)
                {
                    return;
                }

                if (listening.State == "starting")
                {
                    listening.Running(); // the sound is already over
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false); // the person may still go back
                continue;
            }
            else if (sound.Ended)
            {
                await FinishAsync(true).ConfigureAwait(false);
                if (!listening.Over)
                {
                    listening.End("ended", null);
                }

                return;
            }
            else
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (live?.Silent == true)
            {
                listening.End("failed", "This channel has no sound to make subtitles from.");
                return;
            }

            await FinishAsync(false).ConfigureAwait(false);
            if (listening.Over)
            {
                return;
            }
        }

        async Task FinishAsync(bool all)
        {
            while (true)
            {
                Made? made;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TooLong);
                try
                {
                    await _one.WaitAsync(limit.Token).ConfigureAwait(false);
                    try
                    {
                        made = await writer.NextAsync(all, limit.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _one.Release();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogInformation("Stopped making subtitles from the sound: this server is far too busy");
                    listening.End("unavailable", Unavailable(listening.Live));
                    return;
                }

                if (made is null)
                {
                    done.Add(writer.Start);
                    if (listening.State == "starting" && writer.Start > from + 5)
                    {
                        listening.Running(); // nobody is talking yet
                    }

                    return;
                }

                listening.Add(made.Lines);
                done.Add(writer.Start);

                // Is this server fast enough, together with the others?
                measured++;
                highest = Math.Max(highest * 0.95, made.Seconds);
                var load = made.Seconds / Math.Max(1, made.Length);
                listening.Load = measured == 1 ? load : (listening.Load * 0.8) + (load * 0.2);
                if (measured == 2 && Load > MostLoad)
                {
                    logger.LogInformation("No subtitles from the sound now: they would keep the server busy {Load:0}% of the time", Load * 100);
                    listening.End("unavailable", Unavailable(listening.Live));
                    return;
                }

                late = made.Start + made.Length < listening.At ? late + made.Length : 0;
                if (late > 25)
                {
                    logger.LogInformation("Stopped making subtitles from the sound: this server is too busy to keep up");
                    listening.End("unavailable", Unavailable(listening.Live));
                    return;
                }

                if (measured >= 2 && listening.State == "starting")
                {
                    listening.Running();
                }
            }
        }
    }

    /// <summary>How busy the server is when that's too much to start with, or null when it isn't.</summary>
    private async Task<double?> BusyAsync(CancellationToken cancellationToken)
    {
        var card = gpu.MayUseGpu() && !SpeechEngine.NoGpu;
        var load = await ServerLoad.NowAsync(card, cancellationToken).ConfigureAwait(false);
        var limit = Math.Clamp(Plugin.Instance?.Configuration.ListenLimit ?? 85, 10, 100) / 100.0;
        return load >= limit ? load : null;
    }

    /// <summary>Loads the speech model, and has it listen once: the first time takes much longer and says nothing about its speed.</summary>
    private async Task PrepareAsync(string model, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var gpuWanted = gpu.MayUseGpu();
            var wanted = $"{model} {gpuWanted}";
            if (_engine is not null && (_engineFor == wanted || Count > 1))
            {
                return; // others are using it, so another setting waits until they're done
            }

            _engine?.Dispose();
            _engine = null;
            try
            {
                await LoadAsync(gpuWanted).ConfigureAwait(false);
            }
            catch (Exception ex) when (_onGpu && ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The graphics card couldn't be used, so the processor does it");
                gpu.Write(gpu.Read() with { GpuProblem = "The graphics card couldn't be used: " + ex.Message });
                _engine?.Dispose();
                await LoadAsync(false).ConfigureAwait(false);
            }

            _engineFor = wanted;
        }
        finally
        {
            _one.Release();
        }

        async Task LoadAsync(bool useGpu)
        {
            _engine = queue.ListeningEngine(model, useGpu, out _onGpu);
            await _engine.WriteAsync(new float[SpeechEngine.SampleRate * 2], "en", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Frees the memory a while after the last one, because people often start again right away.</summary>
    private async Task PutAwayAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), lifetime.ApplicationStopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is stopping, so do it now.
        }

        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _users) == 0)
            {
                _engine?.Dispose();
                _engine = null;
            }
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Which parts of a video have been listened to.</summary>
    private sealed class Covered
    {
        private readonly List<(double From, double To)> _parts = [];
        private double? _from;

        /// <summary>Everything since the last jump, up to here.</summary>
        public void Add(double to)
        {
            if (_from is { } from && to > from)
            {
                _parts.RemoveAll(p => p.From == from);
                _parts.Add((from, to));
            }
        }

        /// <summary>The first time from here on that hasn't been listened to.</summary>
        public double After(double at)
        {
            for (var i = 0; i <= _parts.Count; i++)
            {
                var found = _parts.Where(p => p.From - 0.5 <= at && p.To > at).Select(p => (double?)p.To).Max();
                if (found is null)
                {
                    break;
                }

                at = found.Value;
            }

            return at;
        }

        public void MoveTo(double from) => _from = from;
    }
}
