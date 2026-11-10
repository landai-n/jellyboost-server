using System.Net.Mime;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Trailers.Api;

/// <summary>The stored preview trailers.</summary>
[ApiController]
[Route("Jellyboost/Trailers")]
[Authorize]
public class TrailersController : ControllerBase
{
    private const string AdministratorRole = "Administrator";

    private readonly TrailerStore _store;
    private readonly TrailerService _service;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly TrailerLanguages _languages;

    /// <summary>Initializes a new instance of the <see cref="TrailersController"/> class.</summary>
    /// <param name="store">The trailer store.</param>
    /// <param name="service">The trailer service.</param>
    /// <param name="library">The library manager.</param>
    /// <param name="users">The user manager.</param>
    /// <param name="languages">The language each person gets trailers in.</param>
    public TrailersController(TrailerStore store, TrailerService service, ILibraryManager library, IUserManager users, TrailerLanguages languages)
    {
        _languages = languages;
        _store = store;
        _service = service;
        _library = library;
        _users = users;
    }

    /// <summary>Gets the preview trailer of a movie or series in the user's language (MP4, byte ranges supported).</summary>
    /// <param name="itemId">The movie or series.</param>
    /// <response code="200">The video.</response>
    /// <response code="404">No stored trailer (it is then fetched next), or the item is not one the user can see.</response>
    /// <returns>The video.</returns>
    [HttpGet("{itemId}")]
    [HttpHead("{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Get([FromRoute] Guid itemId)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || _users.GetUserById(userId) is not { } user
            || _library.GetItemById(itemId) is not { } item || !item.IsVisibleStandalone(user))
        {
            return NotFound();
        }

        if (_store.Find(itemId, _languages.For(user, item)) is not { } path)
        {
            // someone is looking at this card: fetch its trailer next, for the next preview
            _service.Prioritize(item);
            return NotFound();
        }

        // the file changes with the trailer chosen (another language, a better one): the browser asks again
        Response.Headers.CacheControl = "private, no-cache";
        return PhysicalFile(path, "video/mp4", true);
    }

    /// <summary>Gets how many trailers are stored and waiting (administrators).</summary>
    /// <response code="200">The status.</response>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [Authorize(Roles = AdministratorRole)]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<JellyboostTrailersStatus> GetStatus()
    {
        var (files, bytes) = _store.Usage();
        return new JellyboostTrailersStatus
        {
            Enabled = _store.Settings.Enabled,
            Stored = files,
            Bytes = bytes,
            Pending = _service.Pending,
            Directory = _store.Settings.Directory,
        };
    }
}

/// <summary>The stored preview trailers.</summary>
public class JellyboostTrailersStatus
{
    /// <summary>Gets or sets a value indicating whether trailers are downloaded.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets how many trailers are stored.</summary>
    public int Stored { get; set; }

    /// <summary>Gets or sets their total size in bytes.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets how many items wait for their trailer.</summary>
    public int Pending { get; set; }

    /// <summary>Gets or sets where they are stored.</summary>
    public string Directory { get; set; } = string.Empty;
}
