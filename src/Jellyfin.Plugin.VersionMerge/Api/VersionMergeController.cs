using Jellyfin.Plugin.VersionMerge.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.VersionMerge.Api;

/// <summary>API usate dalla pagina delle impostazioni, riservate agli amministratori.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("VersionMerge")]
[Produces("application/json")]
public sealed class VersionMergeController(VersionMergeService service) : ControllerBase
{
    [HttpGet("Preview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<GroupInfo>> Preview() => Ok(service.Preview());

    // CancellationToken.None: chiudere la pagina non deve interrompere le scritture a metà.
    [HttpPost("Run")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<RunResult>> Run()
        => Ok(await service.MergeAllAsync(null, CancellationToken.None).ConfigureAwait(false));

    [HttpPost("Split/{itemId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Split([FromRoute] Guid itemId, [FromQuery] bool exclude = false)
    {
        var members = await service.SplitAsync(itemId, exclude, CancellationToken.None).ConfigureAwait(false);
        return members.Count == 0 ? NotFound() : NoContent();
    }

    [HttpGet("Exclusions")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ExcludedItem>> Exclusions() => Ok(service.GetExclusions());

    [HttpDelete("Exclusions/{itemId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult RemoveExclusion([FromRoute] Guid itemId)
    {
        service.RemoveExclusion(itemId);
        return NoContent();
    }
}
