using System.Net.Mime;
using Hoshi.Core;
using Jellyfin.Plugin.Hoshi.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Hoshi.Api;

public class RunRequest
{
    public bool DryRun { get; set; }
    public bool Redo { get; set; }
    /// <summary>With Redo: rebuild up-to-date files too.</summary>
    public bool Force { get; set; }
    /// <summary>Null: the libraries chosen in the settings. Otherwise only these files, this once.</summary>
    public string[]? Files { get; set; }
}

public class SampleRequest
{
    public string Path { get; set; } = "";
    public string Start { get; set; } = "00:10:00";
    public int Length { get; set; } = 120;
}

/// <summary>Endpoints behind the Hoshi dashboard page. Administrators only.</summary>
[ApiController]
[Route("Hoshi")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public class HoshiController : ControllerBase
{
    private readonly HoshiService _service;

    public HoshiController(HoshiService service) => _service = service;

    /// <summary>Live state of the current run plus the last finished log.</summary>
    [HttpGet("Status")]
    public ActionResult GetStatus() => Ok(new { Live = _service.Monitor.Snapshot(), Last = _service.LastSummary });

    [HttpPost("Run")]
    public ActionResult Run([FromBody] RunRequest request)
    {
        // A bad list must never fall back to a whole-library run.
        if (request.Files != null && _service.CheckPicked(request.Files) is { } reason)
            return BadRequest(new { Started = false, Error = reason });
        var (started, error) = _service.StartBackground(request.DryRun, request.Redo, request.Files, request.Force);
        return started ? Ok(new { Started = true }) : Conflict(new { Started = false, Error = error });
    }

    [HttpPost("Cancel")]
    public ActionResult Cancel() { _service.Cancel(); return Ok(new { Cancelled = true }); }

    [HttpGet("Libraries")]
    public ActionResult GetLibraries() => Ok(_service.GetLibraries());

    [HttpGet("Profiles")]
    public ActionResult GetProfiles() =>
        Ok(Profiles.All.Select(p => new { p.Name, p.Label, p.Description, IsDefault = p.Name == Profiles.DefaultName }));

    [HttpGet("Items")]
    public ActionResult Items([FromQuery] string library, [FromQuery] string? q) => Ok(_service.ListItems(library, q));

    [HttpGet("Search")]
    public ActionResult Search([FromQuery] string q) => Ok(_service.Search(q));

    [HttpGet("Environment")]
    public async Task<ActionResult> GetEnvironment()
    {
        var (ffmpeg, version) = await _service.DescribeToolsAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return Ok(new { Ffmpeg = ffmpeg, Version = version, Found = version != null, SampleFolder = _service.CurrentSampleDir, MkvPropEdit = _service.FlagToolPath });
    }

    /// <summary>Build the A-F comparison clip. Always answers 200 with Ok=false and an Error text on failure.</summary>
    [HttpPost("Sample")]
    public async Task<ActionResult> BuildSample([FromBody] SampleRequest request)
    {
        var (name, error) = await _service.BuildSampleAsync(request.Path, request.Start, request.Length, HttpContext.RequestAborted).ConfigureAwait(false);
        return Ok(new { Ok = name != null, Name = name, Error = error });
    }

    [HttpGet("Samples")]
    public ActionResult ListSamples() => Ok(_service.ListSamples());

    [HttpGet("Samples/{name}")]
    public ActionResult DownloadSample([FromRoute] string name)
    {
        var path = _service.ResolveSample(name);
        return path is null ? NotFound() : PhysicalFile(path, "video/x-matroska", name, enableRangeProcessing: true);
    }
}
