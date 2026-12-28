using System.ComponentModel.DataAnnotations;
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
public class SubtitleTimingFixController(SubtitleStore store, FixQueue queue, AudioReader audio, ModelStore models, GpuChoice gpu) : ControllerBase
{
    private const string Admin = "RequiresElevation";

    /// <summary>Which track to work on.</summary>
    public sealed record TrackBody([Required] string Id);

    /// <summary>How an administrator wants the subtitles moved.</summary>
    public sealed record MoveBody([Required] string Id, [Range(0.8, 1.25)] double Scale, [Range(-7200, 7200)] double Offset);

    public sealed record KeyBody([Required] string Key);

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

    /// <summary>Everything the settings page shows.</summary>
    [Authorize(Policy = Admin)]
    [HttpGet("Admin/Status")]
    public ActionResult Status()
    {
        Response.Headers.CacheControl = "no-store";
        var model = ModelStore.Chosen;
        var speed = gpu.Read();
        return Ok(new
        {
            SpeechEngine.Supported,
            Model = new { model.Id, model.Megabytes, Ready = System.IO.File.Exists(ModelStore.PathOf(model)), models.Progress, models.Error },
            Speed = new { speed.Gpu, speed.Cpu, speed.GpuProblem, SpeechEngine.NoGpu },
            Failures = store.Failures(),
            Changes = store.Changes().Take(100).Select(c => new { c.Id, c.ItemId, c.Path, c.Title, c.TrackName, c.ByHand, c.When, Message = FixQueue.Describe(c).Split(". ")[0].TrimEnd('.') + "." })
        });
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

    private object Show(FixJob job) => new
    {
        job.Id,
        job.State,
        job.Message,
        ChangeId = job.Change is { } change && (IsAdmin || change.UserId == UserId) ? change.Id : (Guid?)null
    };
}
