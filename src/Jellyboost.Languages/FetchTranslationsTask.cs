using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages;

/// <summary>
/// The nightly catch-up: fetches the translations nobody has yet (newest titles first) and those older than
/// <see cref="TranslationFetcher.MaxAge"/>, for movies, series, seasons (with their episodes) and collections, and TMDB's genre
/// lists in the wanted and the library languages. Also started as soon as somebody picks a language nobody read before, or
/// by an administrator. Does nothing while everybody reads the library language.
/// </summary>
public class FetchTranslationsTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly UserLanguageStore _users;
    private readonly TranslationFetcher _fetcher;
    private readonly GenreIndex _genres;
    private readonly IServerConfigurationManager _config;
    private readonly ILogger<FetchTranslationsTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="FetchTranslationsTask"/> class.</summary>
    /// <param name="library">The library manager.</param>
    /// <param name="users">The languages people read.</param>
    /// <param name="fetcher">The fetcher.</param>
    /// <param name="genres">The genre names.</param>
    /// <param name="config">The server configuration (its metadata language).</param>
    /// <param name="logger">The logger.</param>
    public FetchTranslationsTask(ILibraryManager library, UserLanguageStore users, TranslationFetcher fetcher, GenreIndex genres, IServerConfigurationManager config, ILogger<FetchTranslationsTask> logger)
    {
        _library = library;
        _users = users;
        _fetcher = fetcher;
        _genres = genres;
        _config = config;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Fetch metadata translations";

    /// <inheritdoc />
    public string Key => "JellyboostFetchTranslations";

    /// <inheritdoc />
    public string Description => "Fetches titles, overviews and taglines from TMDB in the languages people chose to read metadata in.";

    /// <inheritdoc />
    public string Category => "Jellyboost";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var wanted = _users.Wanted();
        if (wanted.Count == 0)
        {
            progress.Report(100);
            return;
        }

        try
        {
            await _genres.FetchAsync(wanted.Concat(LibraryLanguages.Get(_library, _config)), TranslationFetcher.MaxAge, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not fetch the TMDB genre lists: {Message}", ex.Message);
        }

        var items = Targets(_library);

        int fetched = 0, failed = 0;
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i];
            var missing = TranslationFetcher.CanFetch(item) ? _fetcher.Missing(item, wanted, TranslationFetcher.MaxAge) : [];
            if (missing.Count > 0)
            {
                try
                {
                    await _fetcher.FetchAsync(item, missing, cancellationToken).ConfigureAwait(false);
                    fetched++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    _logger.LogWarning("Could not fetch the translations of {Name} ({Item}): {Message}", item.Name, item.Id, ex.Message);
                }
            }

            progress.Report(100.0 * (i + 1) / items.Count);
        }

        _logger.LogInformation("Fetched translations of {Fetched} titles in {Languages} ({Failed} failed)", fetched, string.Join(", ", wanted), failed);
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks };
    }

    /// <summary>Gets everything the task fetches: movies, series, seasons and collections, newest first.</summary>
    /// <param name="library">The library manager.</param>
    /// <returns>The items.</returns>
    internal static IReadOnlyList<BaseItem> Targets(ILibraryManager library) => library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = TranslationFetcher.TargetKinds,
        Recursive = true,
        IsVirtualItem = false,
        OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
    });
}
