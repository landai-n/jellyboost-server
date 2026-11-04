using System.Text.Json;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive.Migration;

public sealed partial class ArchiverrMigrationService
{
    private sealed class EpisodeFile
    {
        public required LtsFile Main { get; init; }

        public required ParsedEpisode Parsed { get; init; }

        public List<LtsFile> Sidecars { get; } = [];
    }

    private sealed class SeasonPlan
    {
        /// <summary>Gets or sets a value indicating whether the season has no folder on LTS (its episodes sit in the show directory).</summary>
        public bool IsVirtual { get; set; }

        public required string Folder { get; init; }

        public required int Index { get; init; }

        public required TitleResult Result { get; init; }

        public List<EpisodeFile> Episodes { get; } = [];
    }

    private sealed class SeriesWork
    {
        public required Title Title { get; init; }

        public required LtsTitleListing Listing { get; init; }

        public List<SeasonPlan> Seasons { get; } = [];

        public string ShowDir => Path.Combine(Title.LiveRoot!, Title.Name);

        public bool FoldersReady { get; set; }

        public bool NewShowFolder { get; set; }

        /// <summary>Gets the files PrepareFolders wrote (copied stub files, markers), so a failed title can take them away again.</summary>
        public List<string> CreatedFiles { get; } = [];

        /// <summary>Gets the folders PrepareFolders created, outermost first.</summary>
        public List<string> CreatedDirs { get; } = [];
    }

    private sealed partial class Run
    {
        private SeriesWork PlanSeries(Title t, LtsTitleListing l)
        {
            var work = new SeriesWork { Title = t, Listing = l };
            var folders = l.Files
                .Where(f => f.Rel.Contains('/', StringComparison.Ordinal))
                .GroupBy(f => f.Rel.Split('/')[0], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var wholeResult = t.Results.TryGetValue(t.Key, out var w) ? w : null;

            var rootFiles = l.Files.Where(f => !f.Rel.Contains('/', StringComparison.Ordinal)).ToList();

            // episodes directly in the show directory (no season folder) are filed under the season their name says; they stay where
            // they are on LTS, only the season folder on STS is made up
            var claimed = 0;
            var loose = t.WholeSeries ? LooseEpisodes(rootFiles, out claimed) : [];
            var unclaimed = rootFiles.Count - claimed;
            if (wholeResult is not null && unclaimed > 0)
            {
                wholeResult.Warnings.Add($"{unclaimed} file(s) directly in the show directory stay on LTS (series artwork, nfo or loose episodes without a season number)");
            }

            // season directories that hold no file at all are not in the listing; read them from the directory itself
            foreach (var e in l.Directories.Where(d => !d.Contains('/', StringComparison.Ordinal)))
            {
                folders.TryAdd(e, []);
            }

            if (t.WholeSeries)
            {
                foreach (var (folder, files) in folders.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (ArchiverrNaming.ParseSeasonIndex(folder) is not { } index)
                    {
                        wholeResult!.Warnings.Add($"directory '{folder}' is not a season folder and stays on LTS ({files.Count} file(s))");
                        continue;
                    }

                    var all = files;
                    if (loose.Remove(index, out var inFolder))
                    {
                        all = [.. files, .. inFolder.Select(f => f with { Rel = folder + "/" + f.Rel })];
                        wholeResult!.Warnings.Add($"{inFolder.Count(f => IsMedia(f.Path))} episode file(s) sit directly in the show directory on LTS and are filed under '{folder}'");
                    }

                    work.Seasons.Add(PlanSeason(folder, index, all, wholeResult!));
                }

                foreach (var (index, inVirtual) in loose.OrderBy(kv => kv.Key))
                {
                    var folder = ArchiverrNaming.SeasonFolderName(index);
                    wholeResult!.Warnings.Add($"{inVirtual.Count(f => IsMedia(f.Path))} episode file(s) sit directly in the show directory on LTS and are filed under '{folder}' on STS (they stay where they are on LTS)");
                    var plan = PlanSeason(folder, index, [.. inVirtual.Select(f => f with { Rel = folder + "/" + f.Rel })], wholeResult!);
                    plan.IsVirtual = true;
                    work.Seasons.Add(plan);
                }
            }
            else
            {
                foreach (var row in t.Rows)
                {
                    var seasonName = row.Item.Split('/')[2];
                    var res = t.Results[row.Item];
                    var folder = folders.Keys.FirstOrDefault(k => k.Equals(seasonName, StringComparison.Ordinal)) ?? folders.Keys.FirstOrDefault(k => k.Equals(seasonName, StringComparison.OrdinalIgnoreCase));
                    if (folder is null)
                    {
                        res.Status = TitleStatus.Failed;
                        res.Reason = $"season directory '{seasonName}' not found on LTS";
                        continue;
                    }

                    var index = ArchiverrNaming.ParseSeasonIndex(folder);
                    if (index is null)
                    {
                        res.Status = TitleStatus.Failed;
                        res.Reason = $"'{folder}' is not a season folder name";
                        continue;
                    }

                    work.Seasons.Add(PlanSeason(folder, index.Value, folders[folder], res));
                }
            }

            return work;
        }

        /// <summary>
        /// Finds the episodes that sit directly in the show directory and carry their season in the name (<c>Show.S02E01.mkv</c>), with
        /// the sidecars that share their name, by season. The files keep their real LTS path; only <c>Rel</c> is a bare file name.
        /// </summary>
        private static Dictionary<int, List<LtsFile>> LooseEpisodes(List<LtsFile> rootFiles, out int claimed)
        {
            var bySeason = new Dictionary<int, List<LtsFile>>();
            var owners = new List<(int Season, string Stem)>();
            foreach (var f in rootFiles.Where(f => IsMedia(f.Rel)).OrderBy(f => f.Rel, StringComparer.Ordinal))
            {
                if (ArchiverrNaming.ParseEpisode(f.Rel) is { Season: { } season })
                {
                    if (!bySeason.TryGetValue(season, out var list))
                    {
                        bySeason[season] = list = [];
                    }

                    list.Add(f);
                    owners.Add((season, Path.GetFileNameWithoutExtension(f.Path)));
                }
            }

            claimed = owners.Count;
            foreach (var f in rootFiles.Where(f => !IsMedia(f.Rel)))
            {
                var owner = owners.OrderByDescending(o => o.Stem.Length).Cast<(int Season, string Stem)?>().FirstOrDefault(o => f.Rel.StartsWith(o!.Value.Stem + ".", StringComparison.Ordinal) || f.Rel.StartsWith(o.Value.Stem + "-", StringComparison.Ordinal));
                if (owner is not null)
                {
                    bySeason[owner.Value.Season].Add(f);
                    claimed++;
                }
            }

            return bySeason;
        }

        private static SeasonPlan PlanSeason(string folder, int index, List<LtsFile> files, TitleResult result)
        {
            var plan = new SeasonPlan { Folder = folder, Index = index, Result = result };
            var direct = files.Where(f => f.Rel.Split('/').Length == 2).ToList();
            var deeper = files.Count - direct.Count;
            var media = direct.Where(f => IsMedia(Path.GetFileName(f.Path))).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
            var seen = new HashSet<(int, int)>();
            var unparsed = new List<string>();
            foreach (var m in media)
            {
                if (ArchiverrNaming.ParseEpisode(m.Rel) is not { } parsed)
                {
                    unparsed.Add(Path.GetFileName(m.Path));
                    continue;
                }

                if (parsed.Season is { } fs && fs != index)
                {
                    result.Warnings.Add($"'{m.Rel}' says season {fs} but sits in '{folder}': filed under season {index}");
                }

                if (!seen.Add((index, parsed.Episode)))
                {
                    result.Warnings.Add($"'{m.Rel}' repeats episode {parsed.Episode}: stays on LTS, not migrated");
                    continue;
                }

                plan.Episodes.Add(new EpisodeFile { Main = m, Parsed = parsed });
            }

            if (unparsed.Count > 0)
            {
                result.Warnings.Add($"{unparsed.Count} file(s) in '{folder}' have no episode number and stay on LTS, not migrated (rename these files, e.g. with Sonarr): {string.Join(", ", unparsed.Take(5).Select(n => "'" + n + "'"))}{(unparsed.Count > 5 ? ", ..." : string.Empty)}");
            }

            var stems = plan.Episodes.Select(e => (Episode: e, Stem: Path.GetFileNameWithoutExtension(e.Main.Path))).OrderByDescending(x => x.Stem.Length).ToList();
            var tracked = 0;
            foreach (var f in direct.Where(f => !IsMedia(Path.GetFileName(f.Path))))
            {
                var name = Path.GetFileName(f.Path);
                var owner = stems.FirstOrDefault(x => name.StartsWith(x.Stem + ".", StringComparison.Ordinal) || name.StartsWith(x.Stem + "-", StringComparison.Ordinal));
                if (owner.Episode is not null)
                {
                    owner.Episode.Sidecars.Add(f);
                    tracked++;
                }
            }

            var untracked = direct.Count - media.Count - tracked + deeper;
            if (untracked > 0)
            {
                result.Warnings.Add($"{untracked} other file(s) in '{folder}' stay on LTS and are not tracked (season artwork, extras)");
            }

            return plan;
        }

        private async Task MigrateSeriesAsync(List<SeriesWork> groups, CancellationToken ct)
        {
            // A: folders on STS
            foreach (var g in groups)
            {
                try
                {
                    PrepareFolders(g);
                    g.FoldersReady = true;
                }
#pragma warning disable CA1031 // one title must never stop the others
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Log.LogError(ex, "Archiverr migration: preparing the folders of {Key} failed", g.Title.Key);
                    Fail(g.Title, "cannot prepare the STS folders: " + ex.Message);
                }
            }

            // B: one scan per library that got folders, so the Series and Season items exist as the scanner makes them
            foreach (var byCollection in groups.Where(g => g.FoldersReady).GroupBy(g => g.Title.Collection!.Id))
            {
                var collection = byCollection.First().Title.Collection!;
                Log.LogInformation("Archiverr migration: scanning library folder {Name} on STS for {Count} series folder(s)", collection.Name, byCollection.Count());
                await collection.ValidateChildren(new Progress<double>(), new MetadataRefreshOptions(new DirectoryService(_s._fileSystem)), recursive: true, allowRemoveRoot: false, ct).ConfigureAwait(false);
            }

            // C: episodes, user data, inventory rows
            foreach (var g in groups.Where(g => g.FoldersReady))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await MigrateSeriesAsync(g, ct).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // one title must never stop the others
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Log.LogError(ex, "Archiverr migration: {Key} failed", g.Title.Key);
                    Fail(g.Title, ex.GetType().Name + ": " + ex.Message);
                }
            }

            // a failed series must not leave an empty show behind
            foreach (var g in groups.Where(g => g.Title.Results.Values.All(x => x.Status == TitleStatus.Failed)))
            {
                CleanUpFailedShow(g);
            }
        }

        private void PrepareFolders(SeriesWork g)
        {
            var show = g.ShowDir;
            var created = !Directory.Exists(show);
            g.NewShowFolder = created;
            if (created)
            {
                g.CreatedDirs.Add(show);
            }

            Directory.CreateDirectory(show);
            if (created && g.Title.Stub is { } stub)
            {
                // the stub's NFO carries the provider ids, so the scan below matches the right show; its artwork is the series artwork
                foreach (var f in Directory.EnumerateFiles(stub.Dir).Where(f => IsSeriesFile(f, stub)))
                {
                    var target = Path.Combine(show, Path.GetFileName(f));
                    File.Copy(f, target, false);
                    g.CreatedFiles.Add(target);
                }
            }

            foreach (var season in g.Seasons.Where(s => s.Episodes.Count > 0))
            {
                var seasonDir = Path.Combine(show, season.Folder);
                if (!Directory.Exists(seasonDir))
                {
                    g.CreatedDirs.Add(seasonDir);
                }

                if (EnsureMarker(seasonDir, always: false) is { } marker)
                {
                    g.CreatedFiles.Add(marker);
                }
            }

            if (EnsureMarker(show, always: false) is { } showMarker)
            {
                g.CreatedFiles.Add(showMarker);
            }
        }

        /// <summary>
        /// Takes back what the migration put on STS for a series that failed: the folder PrepareFolders created (only the files it wrote
        /// itself) and the library items the scan made there. A folder that existed before, or one that already carries inventory rows, is left alone.
        /// </summary>
        private void CleanUpFailedShow(SeriesWork g)
        {
            var t = g.Title;
            if (!g.NewShowFolder || t.Results.Values.Any(x => x.Status is TitleStatus.Migrated or TitleStatus.AlreadyMigrated))
            {
                return;
            }

            var show = g.ShowDir;
            var prefix = show + Path.DirectorySeparatorChar;
            try
            {
                if (_s._inventory.All().Any(r => r.StsPath.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    Log.LogWarning("Archiverr migration: {Key} failed but the inventory holds files under {Show}; its folder is left alone", t.Key, show);
                    return;
                }

                if (_s._library.FindByPath(show, true) is Series series)
                {
                    _s._library.DeleteItem(series, new DeleteOptions { DeleteFileLocation = false });
                }

                foreach (var f in g.CreatedFiles.Where(File.Exists))
                {
                    File.Delete(f);
                }

                foreach (var dir in Enumerable.Reverse(g.CreatedDirs).Where(Directory.Exists))
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }

                t.Results.Values.First().Warnings.Add($"the STS folder {show} that this run created was removed again");
                Log.LogInformation("Archiverr migration: {Key} failed; removed the folder {Show} that the run had created", t.Key, show);
            }
#pragma warning disable CA1031 // a clean-up that fails is reported, the failure of the title stands
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log.LogWarning(ex, "Archiverr migration: removing the folder {Show} of the failed {Key} failed", show, t.Key);
                t.Results.Values.First().Warnings.Add($"the STS folder {show} that this run created could not be removed: {ex.Message}");
            }
        }

        private static bool IsSeriesFile(string file, ArchiverrStub stub)
        {
            var name = Path.GetFileName(file);
            return name.Equals("tvshow.nfo", StringComparison.OrdinalIgnoreCase) || stub.Artwork.Any(a => string.Equals(a.File, file, StringComparison.Ordinal));
        }

        private async Task MigrateSeriesAsync(SeriesWork g, CancellationToken ct)
        {
            var t = g.Title;
            var show = g.ShowDir;
            var series = _s._library.FindByPath(show, true) as Series
                ?? throw new InvalidOperationException("the scan did not create a series for " + show);
            var stubItem = FindStubItem(t);
            var ids = ProviderIds(t, stubItem);
            var changed = false;
            var before = series.ProviderIds.Count;
            FillProviderIds(series, ids);
            changed |= series.ProviderIds.Count != before;
            if (series.GetImageInfo(ImageType.Primary, 0) is null && t.Stub is not null && t.Stub.Artwork.Count > 0)
            {
                await ApplyArtworkAsync(series, t.Stub, ct).ConfigureAwait(false);
                changed = true;
            }

            if (changed)
            {
                await series.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit | ItemUpdateType.ImageUpdate, ct).ConfigureAwait(false);
            }

            await ReattachAsync(series, t.Results.Values.First(), ct).ConfigureAwait(false);
            if (stubItem is not null)
            {
                CopyUserData(stubItem, series, ct);
            }

            var rows = new List<StorageTier>();
            var newEpisodes = new List<Episode>();
            var archivedAt = ParseDate(t.Rows[0].ArchivedAt) ?? DateTime.UtcNow;
            var seriesKey = series.GetPresentationUniqueKey();
            foreach (var plan in g.Seasons.Where(p => p.Episodes.Count > 0)) // a season without a migratable episode gets no STS folder
            {
                var seasonDir = Path.Combine(show, plan.Folder);
                var season = _s._library.FindByPath(seasonDir, true) as Season
                    ?? throw new InvalidOperationException("the scan did not create a season for " + seasonDir);
                var items = new List<Episode>();
                foreach (var file in plan.Episodes)
                {
                    var name = Path.GetFileName(file.Main.Path);
                    var stsPath = Path.Combine(seasonDir, name);
                    if (File.Exists(stsPath))
                    {
                        plan.Result.Warnings.Add($"'{name}' is also on STS at {stsPath}: two copies, the LTS copy is not tracked");
                        continue;
                    }

                    var id = _s._library.GetNewItemId(stsPath, typeof(Episode));
                    if (_s._inventory.GetByItem(id) is not null)
                    {
                        continue;
                    }

                    var episode = _s._library.GetItemById(id) as Episode;
                    var isNew = episode is null;
                    episode ??= new Episode { Id = id, Name = ArchiverrNaming.EpisodeTitle(name, file.Parsed.Episode), DateCreated = archivedAt };
                    episode.Path = file.Main.Path;
                    episode.ParentId = season.Id;
                    episode.SeriesId = series.Id;
                    episode.SeriesName = series.Name;
                    episode.SeriesPresentationUniqueKey = seriesKey;
                    episode.SeasonId = season.Id;
                    episode.SeasonName = season.Name;
                    episode.IndexNumber = file.Parsed.Episode;
                    episode.IndexNumberEnd = file.Parsed.EpisodeEnd;
                    episode.ParentIndexNumber = plan.Index;
                    episode.Container = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                    episode.Size = file.Main.Bytes;
                    episode.DateModified = DateTime.UtcNow;
                    if (isNew)
                    {
                        items.Add(episode);
                    }
                    else
                    {
                        await _s._library.UpdateItemAsync(episode, season, ItemUpdateType.None, ct).ConfigureAwait(false);
                    }

                    var pairs = file.Sidecars.Select(f => new ArchiveInventory.SidecarPair(Path.Combine(seasonDir, Path.GetFileName(f.Path)), f.Path)).ToList();
                    if (!isNew)
                    {
                        _s._preparation.RewriteExternalSubtitlePaths(episode.Id, pairs.ToDictionary(p => p.Sts, p => p.Lts), ct);
                    }

                    rows.Add(new StorageTier
                    {
                        FileId = episode.Id,
                        ItemIds = JsonSerializer.Serialize(new[] { episode.Id }),
                        SeriesId = series.Id,
                        SeasonId = season.Id,
                        Tier = StorageTier.Lts,
                        StsPath = stsPath,
                        LtsPath = file.Main.Path,
                        Sidecars = JsonSerializer.Serialize(pairs),
                        Bytes = file.Main.Bytes,
                        MovedAt = archivedAt,
                    });
                    plan.Result.Bytes += file.Main.Bytes + file.Sidecars.Sum(f => f.Bytes);
                    plan.Result.Files++;
                    plan.Result.Items++;
                }

                if (items.Count > 0)
                {
                    _s._library.CreateItems(items, season, ct);
                    newEpisodes.AddRange(items);
                }
            }

            foreach (var episode in newEpisodes)
            {
                await ReattachAsync(episode, t.Results.Values.First(), ct).ConfigureAwait(false);
            }

            foreach (var plan in g.Seasons)
            {
                foreach (var file in plan.Episodes)
                {
                    var id = _s._library.GetNewItemId(Path.Combine(show, plan.Folder, Path.GetFileName(file.Main.Path)), typeof(Episode));
                    if (_s._library.GetItemById(id) is Episode known && rows.Any(r => r.FileId.Equals(id)))
                    {
                        _probe.Add((known, plan.Result));
                    }
                }
            }

            // all or nothing for a series: the rows are written once every season has been built
            foreach (var row in rows)
            {
                await _s._inventory.UpsertAsync(row, ct).ConfigureAwait(false);
            }

            foreach (var plan in g.Seasons)
            {
                if (plan.Episodes.Count > 0)
                {
                    if (plan.Result.Status is TitleStatus.WouldMigrate)
                    {
                        plan.Result.Status = TitleStatus.Migrated;
                        plan.Result.Match = "series " + series.Path;
                    }

                    continue;
                }

                // nothing to migrate in this season (no file with an episode number): it stays on LTS and the rest of the show goes on
                var why = $"season '{plan.Folder}' has no episode that can be migrated; it stays on LTS and no STS folder is created for it";
                if (t.WholeSeries)
                {
                    plan.Result.Warnings.Add(why);
                }
                else if (plan.Result.Status is TitleStatus.WouldMigrate)
                {
                    plan.Result.Status = TitleStatus.Skipped;
                    plan.Result.Reason = why + " (rename files without an episode number, e.g. with Sonarr)";
                }
            }

            foreach (var res in t.Results.Values.Where(x => x.Status == TitleStatus.WouldMigrate))
            {
                res.Status = TitleStatus.Failed;
                res.Reason ??= "no season of this row was migrated";
            }

            // the stub of a series goes once something of it is migrated and nothing failed
            t.StubReleased = t.Results.Values.All(x => x.Status != TitleStatus.Failed) && t.Results.Values.Any(x => x.Status == TitleStatus.Migrated);

            if (_o.RefreshMetadata)
            {
                var first = t.Results.Values.First();
                if (g.NewShowFolder)
                {
                    await RefreshAsync(series, first, replaceMetadata: true, ct).ConfigureAwait(false);
                }

                foreach (var episode in newEpisodes)
                {
                    // nothing user-edited exists on a fresh item, and the file-name title must not outlive the provider's
                    await RefreshAsync(episode, first, replaceMetadata: true, ct).ConfigureAwait(false);
                }
            }
        }

        // ------------------------------------------------------------ episode names of earlier runs

        /// <summary>
        /// Episodes that an earlier run created keep the title it took from the file name. Those that still carry exactly that title
        /// (so nobody edited it) and whose release tags the naming rules know now are renamed, and the providers get to replace the
        /// name. A dry run only counts. Only the library and the inventory are read; nothing touches LTS.
        /// </summary>
        private async Task RepairEpisodeNamesAsync(List<Title> titles, CancellationToken ct)
        {
            foreach (var t in titles.Where(t => t.Kind == ArchiverrKind.Series))
            {
                foreach (var res in t.Results.Values.Where(x => x.Status == TitleStatus.AlreadyMigrated))
                {
                    var repaired = 0;
                    foreach (var row in RecordedRows(t, res.Key))
                    {
                        ct.ThrowIfCancellationRequested();
                        var ids = string.IsNullOrEmpty(row.ItemIds) ? [] : JsonSerializer.Deserialize<Guid[]>(row.ItemIds) ?? [];
                        foreach (var id in ids)
                        {
                            if (_s._library.GetItemById(id) is not Episode episode || episode.LockedFields.Contains(MetadataField.Name))
                            {
                                continue;
                            }

                            var file = Path.GetFileName(row.StsPath);
                            var number = episode.IndexNumber ?? ArchiverrNaming.ParseEpisode(file)?.Episode ?? 0;
                            var title = ArchiverrNaming.EpisodeTitle(file, number);
                            if (episode.Name != ArchiverrNaming.LegacyEpisodeTitle(file, number) || episode.Name == title)
                            {
                                continue;
                            }

                            repaired++;
                            if (_dry)
                            {
                                continue;
                            }

                            episode.Name = title;
                            await episode.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                            if (_o.RefreshMetadata)
                            {
                                await RefreshAsync(episode, res, replaceMetadata: true, ct).ConfigureAwait(false);
                            }
                        }
                    }

                    if (repaired > 0)
                    {
                        _r.EpisodeNamesRepaired += repaired;
                        res.Warnings.Add($"episode names: {repaired} name(s) taken from release tags {(_dry ? "would be" : "were")} repaired");
                    }
                }
            }
        }

        // ------------------------------------------------------------ stubs

        private async Task RemoveStubsAsync(List<Title> titles, CancellationToken ct)
        {
            foreach (var (category, root) in _w.StubRoots)
            {
                var res = StubResult(category, root);
                _r.StubLibraries.Add(res);
                var inCategory = titles.Where(t => t.Category.Equals(category, StringComparison.OrdinalIgnoreCase)).ToList();
                RemoveTitleStubs(inCategory, root, res);
                var notDone = inCategory.Where(t => !StubGoes(t)).SelectMany(t => t.Results.Values).Where(x => !x.IsDone).ToList(); // a title whose stub went (skipped: already on STS) does not hold the library
                if (inCategory.Count == 0)
                {
                    res.Reason = "kept: no title of this category in archive_index, nothing proves its stubs are migrated";
                    continue;
                }

                if (notDone.Count > 0)
                {
                    res.Reason = $"kept: {notDone.Count} title(s) not migrated ({string.Join(", ", notDone.Take(5).Select(x => x.Key))}{(notDone.Count > 5 ? ", ..." : string.Empty)}){TitleStubsNote(res)}";
                    continue;
                }

                try
                {
                    // stub items first (their folders and library path still exist), then the library path, then the folders
                    foreach (var item in StubItems(root).Where(i => i is Movie or Series))
                    {
                        if (_s._library.GetItemById(item.Id) is { } live)
                        {
                            _s._library.DeleteItem(live, new DeleteOptions { DeleteFileLocation = false });
                        }
                    }

                    foreach (var vf in _s._library.GetVirtualFolders().Where(f => (f.Locations ?? []).Any(l => string.Equals(l.TrimEnd('/', Path.DirectorySeparatorChar), root, StringComparison.Ordinal))).ToList())
                    {
                        var path = vf.Locations!.First(l => string.Equals(l.TrimEnd('/', Path.DirectorySeparatorChar), root, StringComparison.Ordinal));
                        if (vf.Locations!.Length == 1)
                        {
                            await _s._library.RemoveVirtualFolder(vf.Name, false).ConfigureAwait(false);
                        }
                        else
                        {
                            _s._library.RemoveMediaPath(vf.Name, path);
                        }
                    }

                    var left = 0;
                    if (Directory.Exists(root))
                    {
                        foreach (var dir in Directory.EnumerateDirectories(root).ToList())
                        {
                            if (File.Exists(Path.Combine(dir, ArchiverrNaming.StubMarkerFile)))
                            {
                                Directory.Delete(dir, true);
                            }
                            else
                            {
                                left++;
                            }
                        }
                    }

                    res.Removed = true;
                    res.Reason = left == 0 ? null : $"removed; {left} folder(s) without Archiverr's marker were left in {root}";
                    if (left > 0)
                    {
                        _r.FollowUps.Add($"{left} folder(s) in {root} are not Archiverr stubs and were left alone");
                    }
                }
#pragma warning disable CA1031 // a stub library that cannot be removed is reported, the migration stands
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Log.LogError(ex, "Archiverr migration: removing the stub library {Root} failed", root);
                    res.Reason = "removal failed: " + ex.Message;
                    _r.FollowUps.Add($"remove the stub library {root} by hand: {ex.Message}");
                }
            }
        }

        private static string TitleStubsNote(StubLibraryResult res)
            => res.TitleStubsRemoved == 0 ? string.Empty : $"; the stubs of {res.TitleStubsRemoved} migrated title(s) {(res.Removed ? "were" : "are")} removed one by one";

        /// <summary>A title whose stub is a double now: all its rows are migrated, or it is on STS already, or a series that migrated what it could.</summary>
        private static bool StubGoes(Title t)
            => t.Name.Length > 0 && (t.StubReleased || (t.Results.Count > 0 && t.Results.Values.All(x => x.IsDone)));

        /// <summary>
        /// Removes the stub of every title that is done, whatever the other titles of the library did: the stub items from the library
        /// and the stub folder from disk, but only a folder that carries Archiverr's marker. In a dry run it only counts.
        /// </summary>
        private void RemoveTitleStubs(List<Title> inCategory, string root, StubLibraryResult res)
        {
            var prefix = root.TrimEnd('/', Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var itemsByFolder = _dry
                ? []
                : StubItems(root).Where(i => i is Movie or Series).GroupBy(i => i.Path![prefix.Length..].Split(Path.DirectorySeparatorChar)[0], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            foreach (var t in inCategory.Where(StubGoes))
            {
                var dir = Path.Combine(root, t.StubName);
                if (!Directory.Exists(dir) || !File.Exists(Path.Combine(dir, ArchiverrNaming.StubMarkerFile)))
                {
                    continue; // no stub, or a folder that is not Archiverr's: never touched
                }

                if (_dry)
                {
                    res.TitleStubsRemoved++;
                    continue;
                }

                try
                {
                    // the stub items first (their folder still exists), then the folder
                    foreach (var item in itemsByFolder.GetValueOrDefault(t.StubName) ?? [])
                    {
                        if (_s._library.GetItemById(item.Id) is { } live)
                        {
                            _s._library.DeleteItem(live, new DeleteOptions { DeleteFileLocation = false });
                        }
                    }

                    Directory.Delete(dir, true);
                    res.TitleStubsRemoved++;
                }
#pragma warning disable CA1031 // a stub that cannot be removed is reported, the migration stands
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Log.LogError(ex, "Archiverr migration: removing the stub of {Key} failed", t.Key);
                    _r.FollowUps.Add($"remove the stub folder {dir} by hand: {ex.Message}");
                }
            }
        }

        private void CollectFollowUps(List<Title> titles)
        {
            foreach (var res in titles.SelectMany(t => t.Results.Values))
            {
                if (res.Status == TitleStatus.Failed)
                {
                    _r.FollowUps.Add($"{res.Key} failed: {res.Reason}");
                }
                else if (res.Status == TitleStatus.Skipped)
                {
                    _r.FollowUps.Add($"{res.Key} skipped: {res.Reason}");
                }

                foreach (var w in res.Warnings.Where(w => !w.StartsWith("user data", StringComparison.Ordinal) && !w.StartsWith("no stub folder", StringComparison.Ordinal) && !w.StartsWith("the LTS directory is read", StringComparison.Ordinal) && !w.StartsWith("seasons and episode files", StringComparison.Ordinal) && !w.StartsWith("episode names", StringComparison.Ordinal)))
                {
                    _r.FollowUps.Add($"{res.Key}: {w}");
                }
            }

            foreach (var s in _r.StubLibraries.Where(s => !s.Removed && !_dry))
            {
                _r.FollowUps.Add($"stub library {s.Root} was kept: {s.Reason}");
            }

            if (_r.Migrated + _r.AlreadyMigrated > 0)
            {
                if (!_o.ProbeMedia)
                {
                    _r.FollowUps.Add("Probing was off: migrated items carry no media info (streams, runtime); they still play, without probe info.");
                }
                _r.FollowUps.Add("Sonarr/Radarr still list the archived files as missing: unmonitor them, or let the next archive/restore of the title do it.");
                _r.FollowUps.Add("Retire the Archiverr container, its Jellyfin plugin, the archive proxy host and File Transformation once this report is clean.");
            }
        }
    }
}
