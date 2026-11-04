using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Languages.Api;

/// <summary>The languages of one person, as the API sends them.</summary>
public class JellyboostUserLanguages
{
    /// <summary>Gets or sets the metadata language, or null for the library language.</summary>
    public string? MetadataLanguage { get; set; }

    /// <summary>Gets or sets the languages the person understands, in the order given.</summary>
    public IReadOnlyList<string> UnderstoodLanguages { get; set; } = [];

    /// <summary>Gets or sets the metadata languages of the libraries (and the server's), for the hint "Library default (...)"; read only.</summary>
    public IReadOnlyList<string> LibraryLanguages { get; set; } = [];
}

/// <summary>A change of the languages of one person.</summary>
public class JellyboostUserLanguagesUpdate
{
    /// <summary>Gets or sets the metadata language, or null (or empty) for the library language.</summary>
    public string? MetadataLanguage { get; set; }

    /// <summary>Gets or sets the languages the person understands.</summary>
    [Required]
    public IReadOnlyList<string> UnderstoodLanguages { get; set; } = [];
}

/// <summary>
/// The languages of a person: the one they read metadata in, and the ones they understand. A person reads and changes their
/// own; an administrator anybody's. The administrator also sees where the translations stand and can fetch them now.
/// </summary>
[ApiController]
[Route("Jellyboost/Languages")]
[Authorize]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public class LanguagesController : ControllerBase
{
    private const string AdministratorRole = "Administrator";

    private readonly UserLanguageStore _users;
    private readonly IUserManager _userManager;
    private readonly ILocalizationManager _localization;
    private readonly ILibraryManager _library;
    private readonly IServerConfigurationManager _config;
    private readonly ITaskManager _tasks;
    private readonly TranslationIndex _index;
    private readonly GenreIndex _genres;

    /// <summary>Initializes a new instance of the <see cref="LanguagesController"/> class.</summary>
    /// <param name="users">The languages people chose.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="localization">The localization manager (known cultures).</param>
    /// <param name="library">The library manager (library languages).</param>
    /// <param name="config">The server configuration (server metadata language).</param>
    /// <param name="tasks">The task manager (fetch a new language right away).</param>
    /// <param name="index">The translations (status).</param>
    /// <param name="genres">The genre names (status).</param>
    public LanguagesController(UserLanguageStore users, IUserManager userManager, ILocalizationManager localization, ILibraryManager library, IServerConfigurationManager config, ITaskManager tasks, TranslationIndex index, GenreIndex genres)
    {
        _index = index;
        _genres = genres;
        _users = users;
        _userManager = userManager;
        _localization = localization;
        _library = library;
        _config = config;
        _tasks = tasks;
    }

    /// <summary>Gets the languages of a person.</summary>
    /// <param name="userId">The user.</param>
    /// <response code="200">The languages.</response>
    /// <response code="403">Somebody else's, and the caller is not an administrator.</response>
    /// <response code="404">No such user.</response>
    /// <returns>The languages.</returns>
    [HttpGet("Users/{userId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<JellyboostUserLanguages> GetUserLanguages([FromRoute, Required] Guid userId)
    {
        if (Check(userId) is { } refused)
        {
            return refused;
        }

        return Map(_users.Get(userId));
    }

    /// <summary>Sets the languages of a person. A metadata language nobody read before starts fetching its translations.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="update">The languages.</param>
    /// <response code="200">Saved.</response>
    /// <response code="400">A language is not one the server knows.</response>
    /// <response code="403">Somebody else's, and the caller is not an administrator.</response>
    /// <response code="404">No such user.</response>
    /// <returns>The languages as saved.</returns>
    [HttpPost("Users/{userId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<JellyboostUserLanguages>> SetUserLanguages([FromRoute, Required] Guid userId, [FromBody, Required] JellyboostUserLanguagesUpdate update)
    {
        if (Check(userId) is { } refused)
        {
            return refused;
        }

        var unknown = update.UnderstoodLanguages.Append(update.MetadataLanguage ?? string.Empty)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !IsKnown(l))
            .ToArray();
        if (unknown.Length > 0)
        {
            return BadRequest("Unknown language: " + string.Join(", ", unknown));
        }

        var isNew = await _users.SetAsync(userId, update.MetadataLanguage, update.UnderstoodLanguages, HttpContext.RequestAborted).ConfigureAwait(false);
        if (isNew)
        {
            _tasks.QueueIfNotRunning<FetchTranslationsTask>();
        }

        return Map(_users.Get(userId));
    }

    /// <summary>
    /// Gets where the translations stand: per metadata language somebody reads, who reads it, how many items are translated and
    /// how many are still to fetch; the understood languages no tier looks for; and the fetch task.
    /// </summary>
    /// <response code="200">The status.</response>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<JellyboostLanguagesStatus> GetStatus()
    {
        var all = _users.All();
        var wanted = _users.Wanted();
        var missing = wanted.ToDictionary(l => l, _ => 0, StringComparer.Ordinal);
        if (wanted.Count > 0)
        {
            foreach (var item in FetchTranslationsTask.Targets(_library).Where(TranslationFetcher.CanFetch))
            {
                var library = item.GetPreferredMetadataLanguage();
                foreach (var language in wanted)
                {
                    if (!LanguageTags.SameLanguage(language, library) && _index.Get(language, item.Id) is null)
                    {
                        missing[language]++;
                    }
                }
            }
        }

        return new JellyboostLanguagesStatus
        {
            HouseholdLanguages = LanguageTags.Household,
            LibraryLanguages = LibraryLanguages.Get(_library, _config),
            Languages = wanted.Select(language =>
            {
                var readers = all.Where(u => u.Value.MetadataLanguage == language).Select(u => NameOf(u.Key)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                var (translated, lastFetched) = _index.Stats(language);
                return new JellyboostLanguageStatus
                {
                    Language = language,
                    Users = readers.Length,
                    UserNames = readers,
                    TranslatedItems = translated,
                    MissingItems = missing[language],
                    LastFetchedAt = lastFetched,
                    GenresFetchedAt = _genres.FetchedAt(language),
                };
            }).ToArray(),
            OtherUnderstoodLanguages = all
                .SelectMany(u => u.Value.Understood.Select(l => (Language: l, User: u.Key)))
                .Where(x => !LanguageTags.Household.Any(h => LanguageTags.Base(h) == LanguageTags.Base(x.Language)))
                .GroupBy(x => x.Language, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new JellyboostUnderstoodLanguage
                {
                    Language = g.Key,
                    UserNames = g.Select(x => NameOf(x.User)).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                })
                .ToArray(),
            Task = TaskState(),
        };
    }

    /// <summary>Runs "Fetch metadata translations" now (unless it is running already).</summary>
    /// <response code="204">Queued.</response>
    /// <returns>Nothing.</returns>
    [HttpPost("Fetch")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Fetch()
    {
        _tasks.QueueIfNotRunning<FetchTranslationsTask>();
        return NoContent();
    }

    private string NameOf(Guid userId) => _userManager.GetUserById(userId)?.Username ?? userId.ToString("N", System.Globalization.CultureInfo.InvariantCulture);

    private JellyboostTranslationTaskState TaskState()
    {
        var worker = _tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is FetchTranslationsTask);
        var last = worker?.LastExecutionResult;
        return new JellyboostTranslationTaskState
        {
            State = worker?.State.ToString() ?? "Idle",
            Progress = worker?.CurrentProgress,
            LastRunEnd = last?.EndTimeUtc,
            LastRunStatus = last?.Status.ToString(),
        };
    }

    private ActionResult? Check(Guid userId)
    {
        var caller = Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;
        if (caller != userId && !User.IsInRole(AdministratorRole))
        {
            return Forbid();
        }

        return _userManager.GetUserById(userId) is null ? NotFound() : null;
    }

    private bool IsKnown(string language)
    {
        var tag = LanguageTags.Normalize(language);
        return _localization.GetCultures().Any(c =>
            string.Equals(c.TwoLetterISOLanguageName, tag, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Name, tag, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.TwoLetterISOLanguageName, LanguageTags.Base(tag), StringComparison.OrdinalIgnoreCase));
    }

    private JellyboostUserLanguages Map(UserLanguages languages) => new()
    {
        MetadataLanguage = languages.MetadataLanguage,
        UnderstoodLanguages = languages.Understood,
        LibraryLanguages = LibraryLanguages.Get(_library, _config),
    };
}
