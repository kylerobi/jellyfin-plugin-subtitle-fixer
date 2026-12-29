using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.SubtitleTimingFix.Listening;
using Jellyfin.Plugin.SubtitleTimingFix.Services;
using Jellyfin.Plugin.SubtitleTimingFix.Timing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SubtitleTimingFix.Api;

[ApiController]
[Authorize]
[Route("SubtitleTimingFix")]
public class SubtitleTimingFixController(SubtitleStore store, FixQueue queue, AudioReader audio, ModelStore models, GpuChoice gpu, BulkSync sync, Listener listener) : ControllerBase
{
    private const string Admin = "RequiresElevation";

    /// <summary>Which track to work on.</summary>
    public sealed record TrackBody([Required] string Id);

    /// <summary>How an administrator wants the subtitles moved.</summary>
    public sealed record MoveBody([Required] string Id, [Range(0.8, 1.25)] double Scale, [Range(-7200, 7200)] double Offset);

    public sealed record KeyBody([Required] string Key);

    /// <summary>What to sync: a series or season, or everything when All is set.</summary>
    public sealed record SyncBody(Guid? ItemId, bool All, bool Embedded, bool Again, bool Wait = true);

    /// <summary>What a player is showing. ItemId is empty for a channel.</summary>
    public sealed record ListenBody(Guid? ItemId, string? SourceId, int? AudioIndex, string? PlaySession, [Range(0, 1e6)] double At);

    /// <summary>Gets the signed-in user, or null for an API key.</summary>
    private Guid? UserId => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty ? id : null;

    private bool IsAdmin => User.IsInRole("Administrator");

    private bool MayFix => IsAdmin || Plugin.Instance?.Configuration.AdminsOnly != true;

    [AllowAnonymous]
    [HttpGet("client.js")]
    public ActionResult Client()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.client.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(stream, "application/javascript; charset=utf-8");
    }

    /// <summary>The subtitles of a video that can be fixed, for the web client.</summary>
    [HttpGet("Items/{itemId}/Tracks")]
    public ActionResult Tracks([FromRoute] Guid itemId)
    {
        Response.Headers.CacheControl = "no-store";
        var tracks = MayFix && Video(itemId) is { } video ? store.Tracks(video) : [];
        var versions = tracks.Select(t => t.Source.Id).Distinct().Count();
        return Ok(new
        {
            AlwaysInMenu = Plugin.Instance?.Configuration.AlwaysInMenu == true,
            Tracks = tracks.Select(t => new
            {
                t.Id,
                Name = versions > 1 ? $"{t.Name} ({t.Source.Name})" : t.Name,
                t.Stream.Language,
                t.Stream.Index,
                SourceId = t.Source.Id,
                Key = IsAdmin ? t.Key : null // has the file's path in it
            })
        });
    }

    /// <summary>Starts fixing one track. Ask <see cref="Job"/> how it's going.</summary>
    [HttpPost("Items/{itemId}/Fix")]
    public ActionResult Fix([FromRoute] Guid itemId, [FromBody] TrackBody body)
    {
        if (!MayFix)
        {
            return StatusCode(403);
        }

        if (Track(itemId, body.Id) is not { } track)
        {
            return NotFound();
        }

        return queue.Start(track, UserId ?? Guid.Empty) is { } job ? Ok(Show(job)) : StatusCode(429);
    }

    [HttpGet("Jobs/{id}")]
    public ActionResult Job([FromRoute] Guid id)
    {
        Response.Headers.CacheControl = "no-store";
        return queue.Find(id) is { } job ? Ok(Show(job)) : NotFound();
    }

    /// <summary>Puts the original back. For the person who made the change, and administrators.</summary>
    [HttpPost("Changes/{id}/Undo")]
    public ActionResult Undo([FromRoute] Guid id)
    {
        var change = store.Changes().FirstOrDefault(c => c.Id == id);
        if (change is null || !(IsAdmin || (MayFix && UserId is { } user && change.UserId == user)))
        {
            return NotFound();
        }

        return store.Undo(change) is { } problem ? Conflict(new { Message = problem }) : Ok(new { Message = "The original subtitles are back." });
    }

    /// <summary>Where the player offers subtitles made from the sound.</summary>
    [HttpGet("Listen")]
    public ActionResult ListenOptions()
    {
        Response.Headers.CacheControl = "no-store";
        var settings = Plugin.Instance?.Configuration;
        return Ok(new { LiveTv = settings?.ListenLiveTv == true && SpeechEngine.Supported, Videos = settings?.ListenVideos == true && SpeechEngine.Supported });
    }

    /// <summary>Starts making subtitles from the sound of what this player shows.</summary>
    [HttpPost("Listen")]
    public ActionResult StartListening([FromBody] ListenBody body)
    {
        var settings = Plugin.Instance?.Configuration;
        if (UserId is null || !SpeechEngine.Supported || (body.ItemId is null ? settings?.ListenLiveTv : settings?.ListenVideos) != true)
        {
            return StatusCode(403);
        }

        var video = body.ItemId is { } id ? Video(id) : null;
        if (!double.IsFinite(body.At) || (body.ItemId is not null && video is null))
        {
            return NotFound();
        }

        return listener.Start(Owner, User.FindFirst("Jellyfin-DeviceId")?.Value, body.PlaySession, video, body.SourceId, body.AudioIndex, body.At) is { } started
            ? Ok(Show(started, 0))
            : NotFound();
    }

    /// <summary>The subtitles that were made since the last time.</summary>
    [HttpGet("Listen/{id}")]
    public ActionResult Heard([FromRoute] Guid id, [FromQuery, Range(0, int.MaxValue)] int after, [FromQuery, Range(0, 1e6)] double at, [FromQuery] bool paused)
    {
        Response.Headers.CacheControl = "no-store";
        if (!double.IsFinite(at) || listener.Find(id, Owner) is not { } viewer)
        {
            return NotFound();
        }

        viewer.Tell(at, paused);
        return Ok(Show(viewer, after));
    }

    [HttpPost("Listen/{id}/Stop")]
    public ActionResult StopListening([FromRoute] Guid id)
    {
        listener.Find(id, Owner)?.Stop.Cancel();
        return NoContent();
    }

    /// <summary>Everything the settings page shows.</summary>
    [Authorize(Policy = Admin)]
    [HttpGet("Admin/Status")]
    public ActionResult Status()
    {
        Response.Headers.CacheControl = "no-store";
        var model = ModelStore.Chosen;
        var speed = gpu.Read();
        var looking = store.ForgetDeleted();
        return Ok(new
        {
            SpeechEngine.Supported,
            Model = new { model.Id, model.Megabytes, Ready = System.IO.File.Exists(ModelStore.PathOf(model)), models.Progress, models.Error },
            Speed = new { speed.Gpu, speed.Cpu, speed.GpuProblem, SpeechEngine.NoGpu },
            Together = queue.TogetherInfo(),
            Listening = new { listener.Count, Load = Math.Round(listener.Load * 100) },
            Failures = store.Failures(),
            Looking = !looking.IsCompleted,
            Retry = queue.Retry is { } r ? new { r.Total, r.Done, r.Fixed, r.Running, r.Stopped } : null
        });
    }

    [Authorize(Policy = Admin)]
    [HttpGet("Admin/Sync")]
    public ActionResult SyncStatus()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(sync.Status());
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Sync")]
    public ActionResult StartSync([FromBody] SyncBody body)
    {
        if (!SpeechEngine.Supported || body.All == body.ItemId.HasValue)
        {
            return BadRequest(new { Message = "This can't be synced." });
        }

        return sync.Start(body.ItemId, body.Embedded, body.Again, body.Wait, UserId ?? Guid.Empty) is { } problem ? Conflict(new { Message = problem }) : NoContent();
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Sync/Stop")]
    public ActionResult StopSync()
    {
        sync.Stop();
        return NoContent();
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Sync/Resume")]
    public ActionResult ResumeSync()
        => sync.Resume() is { } problem ? Conflict(new { Message = problem }) : NoContent();

    /// <summary>The history, newest first, with the syncs that can be undone as a whole.</summary>
    [Authorize(Policy = Admin)]
    [HttpGet("Admin/Changes")]
    public ActionResult Changes([FromQuery, Range(0, int.MaxValue)] int start, [FromQuery] string? search)
    {
        Response.Headers.CacheControl = "no-store";
        store.Forget(); // also right after the number of days was changed
        var all = store.Changes();
        var found = string.IsNullOrWhiteSpace(search) ? all : all.Where(c => c.Title.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return Ok(new
        {
            Total = found.Count,
            KeepDays = Plugin.Instance?.Configuration.KeepDays ?? 0,
            Megabytes = Math.Round(store.OriginalsSize() / 1e6, 1),
            Syncs = all.Where(c => c.SyncId is not null).GroupBy(c => c.SyncId).Take(20).Select(g => new { Id = g.Key, Name = g.First().SyncName, Count = g.Count(), g.First().When }),
            Changes = found.Skip(start).Take(100).Select(c => new { c.Id, c.ItemId, c.Path, c.Title, c.TrackName, c.ByHand, New = c.SyncName is not null && c.SyncId is null, c.When, Message = FixQueue.DescribeMove(c) })
        });
    }

    /// <summary>Undoes everything one sync changed, except what was changed again since.</summary>
    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Syncs/{id}/Undo")]
    public async Task<ActionResult> UndoSync([FromRoute] Guid id)
    {
        var changes = store.Changes().Where(c => c.SyncId == id).ToList();
        if (changes.Count == 0)
        {
            return NotFound();
        }

        // Goes on when the browser stops waiting, which it (or a proxy in between) does after a minute or so.
        var work = Task.Run(() => changes.Count(c => store.Undo(c) is null));
        if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(false) != work)
        {
            return Ok(new { Message = $"Putting back the originals of {changes.Count} subtitles. This goes on in the background; they disappear from the history when they're done." });
        }

        var undone = await work.ConfigureAwait(false);
        var left = changes.Count - undone;
        return Ok(new { Message = $"{undone} of {changes.Count} original subtitles are back." + (left == 0 ? string.Empty : $" {left} were changed again since, so they were left alone.") });
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Model")]
    public ActionResult Download()
    {
        if (models.Progress is null)
        {
            models.Start(ModelStore.Chosen);
        }

        return NoContent();
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Gpu/Reset")]
    public ActionResult ResetGpu()
    {
        gpu.Reset();
        return NoContent();
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Failures/Remove")]
    public ActionResult RemoveFailure([FromBody] KeyBody body)
    {
        store.RemoveFailure(body.Key);
        return NoContent();
    }

    /// <summary>Tries everything in the list again, in the background. The status says how far it is.</summary>
    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Failures/Retry")]
    public ActionResult RetryFailures()
    {
        if (!SpeechEngine.Supported)
        {
            return BadRequest();
        }

        queue.RetryAll(UserId ?? Guid.Empty);
        return NoContent();
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Failures/Retry/Stop")]
    public ActionResult StopRetry()
    {
        queue.StopRetry();
        return NoContent();
    }

    [Authorize(Policy = Admin)]
    [HttpPost("Admin/Failures/Clear")]
    public ActionResult ClearFailures()
    {
        store.ClearFailures();
        return NoContent();
    }

    /// <summary>The lines of a track, to match one by hand.</summary>
    [Authorize(Policy = Admin)]
    [HttpGet("Items/{itemId}/Lines")]
    public async Task<ActionResult> Lines([FromRoute] Guid itemId, [FromQuery, Required] string id, CancellationToken cancellationToken)
    {
        if (Track(itemId, id) is not { } track)
        {
            return NotFound();
        }

        try
        {
            var cues = SubtitleDocument.Parse(await store.ReadAsync(track, cancellationToken).ConfigureAwait(false)).Cues;
            Response.Headers.CacheControl = "no-store";
            return Ok(new
            {
                track.Title,
                track.Name,
                Duration = (track.Source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond,
                Lines = cues.Select(c => new { c.Start, c.End, c.Text })
            });
        }
        catch (FormatException)
        {
            return UnprocessableEntity(new { Message = "This subtitle file has no times that the plugin can read." });
        }
        catch (IOException)
        {
            return UnprocessableEntity(new { Message = "This subtitle file couldn't be read." });
        }
    }

    /// <summary>A piece of the audio to listen to while matching by hand.</summary>
    [Authorize(Policy = Admin)]
    [HttpGet("Items/{itemId}/Audio")]
    public async Task<ActionResult> Audio(
        [FromRoute] Guid itemId, [FromQuery, Required] string id, [FromQuery, Range(0, 360000)] double start, [FromQuery, Range(1, 120)] double length, CancellationToken cancellationToken)
    {
        if (Track(itemId, id) is not { } track || queue.PickAudio(track) is not { } voice)
        {
            return NotFound();
        }

        try
        {
            Response.Headers.CacheControl = "no-store";
            return File(await audio.Mp3Async(track.Source.Path, track.IndexInFile(voice), start, length, cancellationToken).ConfigureAwait(false), "audio/mpeg");
        }
        catch (IOException ex)
        {
            return UnprocessableEntity(new { ex.Message });
        }
    }

    /// <summary>Moves a track the way the administrator worked out by hand.</summary>
    [Authorize(Policy = Admin)]
    [HttpPost("Items/{itemId}/Move")]
    public async Task<ActionResult> Move([FromRoute] Guid itemId, [FromBody] MoveBody body, CancellationToken cancellationToken)
    {
        if (!double.IsFinite(body.Scale) || !double.IsFinite(body.Offset))
        {
            return BadRequest();
        }

        if (Track(itemId, body.Id) is not { } track)
        {
            return NotFound();
        }

        try
        {
            var original = await store.ReadAsync(track, cancellationToken).ConfigureAwait(false);
            var change = await store.SaveAsync(track, original, new Alignment(body.Scale, body.Offset, false, 0), true, UserId ?? Guid.Empty, cancellationToken).ConfigureAwait(false);
            return Ok(new { Message = FixQueue.Describe(change), change.Id });
        }
        catch (Exception ex) when (ex is IOException or FormatException)
        {
            return UnprocessableEntity(new { ex.Message });
        }
    }

    private Video? Video(Guid itemId) => UserId is null && !IsAdmin ? null : store.FindVideo(itemId, UserId);

    private Track? Track(Guid itemId, string id) => Video(itemId) is { } video ? store.FindTrack(video, id) : null;

    /// <summary>Gets whose player this is.</summary>
    private string Owner => $"{UserId}/{User.FindFirst("Jellyfin-DeviceId")?.Value}";

    private static object Show(Viewer viewer, int after) => new
    {
        viewer.Id,
        viewer.State,
        viewer.Message,
        viewer.Edge,
        viewer.Behind,
        Lines = viewer.After(after)
    };

    private object Show(FixJob job) => new
    {
        job.Id,
        job.State,
        job.Message,
        Moved = job.Change is null ? null : FixQueue.DescribeMove(job.Change),
        job.TrackId,
        NewFile = job.Change?.Created == true,
        ChangeId = job.Change is { } change && (IsAdmin || change.UserId == UserId) ? change.Id : (Guid?)null
    };
}
