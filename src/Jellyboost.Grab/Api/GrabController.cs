using System.Net.Mime;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Grab.Api;

/// <summary>The grab dashboard pages' calls, passed to jellyboost-grab unchanged (administrators only).</summary>
[ApiController]
[Route("Jellyboost/Grab")]
[Authorize(Policy = Policies.RequiresElevation)]
public class GrabController : ControllerBase
{
    private readonly IGrabClient _grab;

    /// <summary>Initializes a new instance of the <see cref="GrabController"/> class.</summary>
    /// <param name="grab">The jellyboost-grab client.</param>
    public GrabController(IGrabClient grab)
    {
        _grab = grab;
    }

    /// <summary>Forwards one of the calls <see cref="GrabForwarding"/> allows: same path, query string and JSON body.</summary>
    /// <param name="path">grab's path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>grab's answer; 404 for another call, 503 when grab is not configured, 502 when it cannot be reached.</returns>
    [AcceptVerbs("GET", "POST", "PATCH", "DELETE", Route = "{**path}")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> Forward([FromRoute] string path, CancellationToken ct)
    {
        path = path.Trim('/');
        if (!GrabForwarding.IsAllowed(Request.Method, path))
        {
            return NotFound(new { error = "no such call: " + path });
        }

        string? body = null;
        if (Request.ContentLength is > 0 || Request.Headers.TransferEncoding.Count > 0)
        {
            using var reader = new StreamReader(Request.Body);
            body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        try
        {
            var answer = await _grab.ForwardAsync(new HttpMethod(Request.Method), path + Request.QueryString.Value, body, ct).ConfigureAwait(false);
            return new ContentResult { StatusCode = answer.Status, Content = answer.Body, ContentType = MediaTypeNames.Application.Json };
        }
        catch (GrabException e)
        {
            var status = e.Failure == GrabFailure.NotConfigured ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway;
            return StatusCode(status, new { error = e.Message });
        }
    }
}
