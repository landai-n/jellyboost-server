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

            // season directories that hold no file at all are not in the listing; read them from the directory itself
            foreach (var e in l.Directories.Where(d => !d.Contains('/', StringComparison.Ordinal)))
            {
                folders.TryAdd(e, []);
            }

            var rootFiles = l.Files.Count(f => !f.Rel.Contains('/', StringComparison.Ordinal));
            if (wholeResult is not null && rootFiles > 0)
            {
                wholeResult.Warnings.Add($"{rootFiles} file(s) directly in the show directory stay on LTS (series artwork, nfo or loose episodes)");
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

                    work.Seasons.Add(PlanSeason(folder, index, files, wholeResult!));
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

        private static SeasonPlan PlanSeason(string folder, int index, List<LtsFile> files, TitleResult result)
        {
            var plan = new SeasonPlan { Folder = folder, Index = index, Result = result };
            var direct = files.Where(f => f.Rel.Split('/').Length == 2).ToList();
            var deeper = files.Count - direct.Count;
            var media = direct.Where(f => IsMedia(Path.GetFileName(f.Path))).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
            var seen = new HashSet<(int, int)>();
            foreach (var m in media)
            {
                if (ArchiverrNaming.ParseEpisode(m.Rel) is not { } parsed)
                {
                    result.Warnings.Add($"no episode number in '{m.Rel}': stays on LTS, not migrated");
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
        }

        private void PrepareFolders(SeriesWork g)
        {
            var show = g.ShowDir;
            var created = !Directory.Exists(show);
            g.NewShowFolder = created;
            Directory.CreateDirectory(show);
            if (created && g.Title.Stub is { } stub)
            {
                // the stub's NFO carries the provider ids, so the scan below matches the right show; its artwork is the series artwork
                foreach (var f in Directory.EnumerateFiles(stub.Dir).Where(f => IsSeriesFile(f, stub)))
                {
                    File.Copy(f, Path.Combine(show, Path.GetFileName(f)), false);
                }
            }

            foreach (var season in g.Seasons.Where(s => s.Episodes.Count > 0))
            {
                EnsureMarker(Path.Combine(show, season.Folder), always: false);
            }

            EnsureMarker(show, always: false);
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
            foreach (var plan in g.Seasons)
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
                if (plan.Result.Status is TitleStatus.WouldMigrate)
                {
                    plan.Result.Status = TitleStatus.Migrated;
                    plan.Result.Match = "series " + series.Path;
                }

                if (plan.Episodes.Count == 0)
                {
                    plan.Result.Warnings.Add("no episode file found in the season directory");
                }
            }

            foreach (var res in t.Results.Values.Where(x => x.Status == TitleStatus.WouldMigrate))
            {
                res.Status = TitleStatus.Failed;
                res.Reason ??= "no season of this row was migrated";
            }

            if (_o.RefreshMetadata)
            {
                var first = t.Results.Values.First();
                if (g.NewShowFolder)
                {
                    await RefreshAsync(series, first, ct).ConfigureAwait(false);
                }

                foreach (var episode in newEpisodes)
                {
                    await RefreshAsync(episode, first, ct).ConfigureAwait(false);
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
                var notDone = inCategory.SelectMany(t => t.Results.Values).Where(x => !x.IsDone).ToList();
                if (inCategory.Count == 0)
                {
                    res.Reason = "kept: no title of this category in archive_index, nothing proves its stubs are migrated";
                    continue;
                }

                if (notDone.Count > 0)
                {
                    res.Reason = $"kept: {notDone.Count} title(s) not migrated ({string.Join(", ", notDone.Take(5).Select(x => x.Key))}{(notDone.Count > 5 ? ", ..." : string.Empty)})";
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

                foreach (var w in res.Warnings.Where(w => !w.StartsWith("user data", StringComparison.Ordinal) && !w.StartsWith("no stub folder", StringComparison.Ordinal) && !w.StartsWith("the LTS directory is read", StringComparison.Ordinal) && !w.StartsWith("seasons and episode files", StringComparison.Ordinal)))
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
