# Multilingual Jellyboost: design

Status: draft, 2026-11-04. Decisions taken the same day (see the end). Covers the server (`server/`), the web client
(`web/`) and arr-releases (`nas/arr-releases`).

## Goal

People in the same household can use Jellyboost in different languages. Each person sees titles, descriptions,
taglines, season and episode names, and genres in their own language, on every client (web, TV apps, mobile). Lists
are sorted, and search works, in that language too. Discover and notices follow that language. The "better version"
panel tells each person what the copy means for them.

### Out of scope

- Music, books, photos and live TV metadata.
- Items with no TMDB id (for example anime matched only through TVDB or AniDB). They keep the library language.
- Translating library names, collection names chosen by an admin, or user-made playlists.
- Editing translations by hand. TMDB is the only source.
- Translating the interface. All Jellyboost strings already exist in `en-us` and `fr`, and other languages fall back to
  English.

## Three kinds of language

| Name | What it is | Where it lives |
|---|---|---|
| **Library language** | The language Jellyfin stores in `BaseItemEntity.Name/Overview/...` | `LibraryOptions.PreferredMetadataLanguage`, falling back to `ServerConfiguration.PreferredMetadataLanguage` (unchanged) |
| **User language** | The language one person reads metadata in. Not set = the library language | New: the `UserLanguages` table in `jellyboost.db` |
| **Understood languages** | The languages one person understands, in their order of preference. They say which audio and subtitle languages are acceptable on a copy for that person | New: same `UserLanguages` row |
| **Household languages** | The languages the household watches in. They decide which copy of a file is the best one for everybody | French and English, as the Releases tiers already encode them (Part 2) |

The user language is stored **on the server** on purpose. The server decides which text to send, so TV and mobile
clients get translated items without any change to those clients.

The user language and the household languages are different things. The first only changes text. The second chooses
the one file everyone shares.

## Part 1: per-user metadata language

### 1.1 Storage (`jellyboost.db`)

Add the tables in `Jellyboost.Data`, with a migration, following the existing entity, configuration and migration
pattern (as was done for `ReleasesTitleLanguages`). The upstream schema is not touched.

```text
UserLanguages
  UserId            Guid    PK
  MetadataLanguage     string?  e.g. "en", "pt-BR"; null = library language
  UnderstoodLanguages  string   comma-separated codes, in the order given ("fr,en"); empty = none given
  UpdatedAt            DateTime (UTC)
  (no row = neither set)

ItemTranslations
  ItemId     Guid    ┐ PK
  Language   string  ┘ wanted language, e.g. "en"; the TMDB variant used is in Variant
  Variant    string?  TMDB tag the text came from, e.g. "en-US"; null when TMDB had nothing
  Name       string?
  Overview   string?
  Tagline    string?
  SortName   string?  translated Name as a sort key, with that language's articles removed
  CleanName  string?  Same cleaning as BaseItemRepository.GetCleanValue, used by search
  FetchedAt  DateTime (UTC)
  Index (Language, CleanName)

GenreTranslations (phase 2)
  MediaType  string  "movie" | "tv"  ┐
  TmdbId     int                     ├ PK
  Language   string                  ┘
  Name       string
  FetchedAt  DateTime (UTC)          lists are fetched again after 90 days, like ItemTranslations
```

There is one row per (item, wanted language), even when TMDB has nothing, so the fetcher doesn't ask TMDB again on
every pass. Items without a translated name sort by their library `SortName`, which sorting (§1.6) reads from
`jellyfin.db` with the ids, so nothing needs copying when the library changes. An admin-set `ForcedSortName` wins in
every language: it is usually there to place an item on purpose.

### 1.2 Which languages are fetched

`wanted = distinct(UserLanguages.MetadataLanguage)`. There is nothing for the admin to set up: as soon as one person
picks a language, it gets fetched. For each item, a language whose base language matches the item's
`GetPreferredMetadataLanguage()` is skipped, because the library already holds that text.

**Choosing a TMDB variant:**

- An exact tag wins (`pt-BR` → `pt-BR`).
- Otherwise use the language with the server's `MetadataCountryCode` (`fr` + `FR` → `fr-FR`), then any variant
  (`fr-CA`).
- Each field falls back on its own. If the French translation has a title but no overview, the overview stays in
  the library language.

### 1.3 Fetching from TMDB

Create a new project `src/Jellyboost.Languages` with a thin TMDB v3 client built on the same `ApiClient` base as
`Jellyboost.Discover/Tmdb/TmdbClient`. It uses the **metadata plugin's key** (the TMDB plugin's configured key, else
`TmdbUtils.ApiKey`, as in `TmdbClientManager`), so there is nothing new to configure. Requests are throttled to about
10 per second.

| Item | Call | Gives |
|---|---|---|
| Movie | `GET /movie/{id}/translations` | title, overview, tagline for **every** language, in 1 call |
| Series | `GET /tv/{id}/translations` | name, overview, tagline for every language |
| Season and its episodes | `GET /tv/{id}/season/{n}?language={lang}` | season name and overview, plus every episode's name and overview, in 1 call per season per language |
| Collection (BoxSet) | `GET /collection/{id}/translations` | name, overview |
| Genres | `GET /genre/{movie,tv}/list?language={lang}` | genre names, cached in `GenreTranslations` |

Episodes are fetched per season rather than per episode. A series with 10 seasons and 1 wanted language costs 11
calls.

TMDB sometimes returns empty strings or placeholder episode names ("Episode 3", "Épisode 3") for untranslated
episodes. We treat those as missing, so the library text stays.

**When fetching happens:**

- **After a metadata refresh:** `IProviderManager.RefreshCompleted` puts the item in a debounced queue, and a
  background worker fetches its wanted languages. A refresh that replaces all metadata also refreshes the
  translations. Otherwise, a translation fetched in the last 30 days is kept.
- **Nightly task** "Fetch metadata translations" (an `IScheduledTask`, like `PruneTask`):
  - backfills missing (item, language) pairs, newest items first;
  - re-fetches rows older than 90 days.
- **When someone picks a new language:** that language isn't wanted yet, so we start the task right away. Until the
  backfill ends, untranslated items show and sort in the library language.
- **When an item is removed:** `ILibraryManager.ItemRemoved` deletes its rows.

### 1.4 Serving: replacing text in DTOs

Almost every item response goes through `IDtoService`. A decorator, `TranslatingDtoService : IDtoService`, wraps
upstream's `DtoService`. In `GetBaseItemDto`, `GetBaseItemDtos` and `GetItemByNameDto`, when `user` is set and the user
has a language that differs from the item's language:

1. It collects every id it needs: the items, plus `SeriesId` and `SeasonId` so episode rows show a translated
   `SeriesName` and `SeasonName`.
2. It reads them in **one** query (`WHERE ItemId IN (...) AND Language = ...`), through the in-memory cache of §1.6.
3. It overwrites only fields the DTO already carries (it respects `DtoOptions`):
   - `Name`, `Overview` (only if `ItemFields.Overview`), `Taglines`, `SortName`, `SeriesName`, `SeasonName`;
   - `Genres` and `GenreItems[].Name`, through `GenreTranslations`. The library-language genre name is matched to a
     TMDB genre id; genres that come from other sources stay as they are.
   - **Season names:** Jellyfin writes "Season N" in the server's interface language
     (`SeriesMetadataService`, `SeasonResolver`). When TMDB has no season name, we rebuild it with
     `NameSeasonNumber` in the user's language.
   - `OriginalTitle` is never changed.

Other members of the interface pass straight through to `DtoService`.

**Responses that don't go through `IDtoService`:**

| Response | Fix |
|---|---|
| `/Search/Hints`: `SearchController` builds `SearchHint` from `BaseItem` | An `IAsyncResultFilter` in `Jellyboost.Languages` that rewrites `SearchHintResult` (no upstream change) |
| Prune notices (`PruneNotice.Title` is saved when the notice is announced) | `PruneController` translates titles at read time using `ItemId` / `SeriesId`. The stored title stays in the audit log |
| Discover rows | Part 3 |

### 1.5 Registration

`CoreAppHost.RegisterServices` calls the `AddJellyboost*` methods **before** `base.RegisterServices`, and
`ApplicationHost` registers `IDtoService` and `IItemRepository` in the base call, so the last registration wins. We add
one `// JELLYBOOST:` line **after** `base.RegisterServices(serviceCollection)`:

```csharp
serviceCollection.AddJellyboostLanguages(); // JELLYBOOST: per-user metadata language (src/Jellyboost.Languages)
```

It replaces both registrations with decorators around the upstream classes:

- `IDtoService` → `TranslatingDtoService(ActivatorUtilities.CreateInstance<DtoService>(sp), ...)`;
- `IItemRepository` → `TranslatingItemRepository(ActivatorUtilities.CreateInstance<BaseItemRepository>(sp), ...)`.

`ApplicationHost` sets `BaseItem.ItemRepository = Resolve<IItemRepository>()`, so folder queries go through the
decorator too.

`Jellyboost.Languages` is also added to `GetAssembliesWithPartsInternal`, so the server picks up its controller, filter
and task.

### 1.6 Sorting, the A–Z bar and search: `TranslatingItemRepository`

Sorting (`OrderMapper` → `SortName`), the A–Z jump bar (`NameStartsWith`, `NameStartsWithOrGreater`, `NameLessThan`)
and search (`CleanName`, `OriginalTitle`) all run in SQL against `jellyfin.db`, so they can't join `jellyboost.db`.
Instead of changing upstream SQL, the repository decorator takes over the ordering, the name filters and the paging,
and only for the queries that need it.

**When it acts.** It acts only when `query.User` has a user language that differs from the library language, and at
least one of these holds:

- the first `OrderBy` key is `SortName` or `Name`;
- an A–Z filter (`NameStartsWith`, `NameStartsWithOrGreater`, `NameLessThan`) is set;
- `SearchTerm` is set.

Every other query passes straight through, so people reading the library language pay nothing. It covers `GetItems`,
`GetItemList`, `GetItemIdsList` and `GetCount`.

**Sorting and the A–Z bar:**

1. Copy the query without `StartIndex`, `Limit` and the A–Z filters, and call `inner.GetItemIdsList(copy)`. The
   upstream SQL still applies every access rule (user, libraries, parental rating) and every other filter, and its
   order already has the secondary sort keys.
2. Get each id's sort key in the user's language from an in-memory index (`Language → ItemId → SortName`), loaded
   from `ItemTranslations` and updated by the fetcher. Ids with no translated name use their library `SortName`, read
   from `jellyfin.db` in one query for all the ids.
3. Apply the A–Z filters to those keys. Then do a **stable** ordinal sort by key, descending when asked. Sort keys are
   already lower-case ASCII (as upstream builds them), so ordinal order is the same order SQLite uses. Being stable
   keeps the secondary keys from step 1.
4. `TotalRecordCount` is the filtered count. Take the page, load it with `inner.GetItemList(new query { ItemIds = page })`,
   and restore the page order.

That costs one extra ids-only query per page. A library of a few thousand titles is far below what SQLite and a list
sort handle without noticing. Above 20,000 ids (for example "all episodes, by name"), it falls back to library order
and logs it.

**Search** matches the **library language and the user's language** (decision 3):

1. Library matches: `inner.GetItemIdsList(copy with SearchTerm)`, as today.
2. Matches in the user's language: `ItemTranslations` rows in that language whose `CleanName` contains the cleaned
   term.
3. Run those translated ids through `inner.GetItemIdsList(copy without SearchTerm, ItemIds = ids)`. That applies the
   query's other filters and the access rules: type, library and parental rating.
4. Take the union, ranked on the name **the user sees**: exact match, then prefix, then contains, then by sort key.
5. Page and load as for sorting.

This puts no hook in `BaseItemRepository`, so that file stays upstream's.

**To check during implementation:**

- that `ItemsController` and `SearchEngine` set `InternalItemsQuery.User` on every user-facing query;
- which `ItemSortBy` values clients send for "Name": `SortName` and `Name` both map to `SortName` in `OrderMapper`.

### 1.7 Images

Posters, logos and thumbs (a backdrop with the title) carry text, so each person sees them in their metadata language
when TMDB has one; otherwise the library image, as before. Backdrops stay shared. Episodes have no own images in a
language (stills have no text).

- **Fetching** (`Images/LanguageImageFetcher`, called from `TranslationFetcher.FetchAsync`): one TMDB call per movie,
  series or season, `/{movie|tv}/{id}[/season/{n}]/images?include_image_language=en,de`. Per wanted language and type,
  the best image exactly in that language (`pt-BR` matches TMDB's `pt`; highest `vote_average`, then `vote_count`; SVG
  logos skipped). Sized renditions: posters `w780`, thumbs `w1280`, logos `w500`, about 0.3 to 0.5 MB per title and
  language. Files go to `{metadata}/jellyboost-languages/{id[..2]}/{id}/{lang}-{type}.{ext}`; rows in
  `ItemLanguageImages` (jellyboost.db; also a row with no path when TMDB has none, so the nightly task does not ask
  again). An unchanged TMDB choice keeps the file and its tag. `Missing()` also counts languages whose images were never
  fetched, so titles translated before this feature get their images on the next run.
- **Serving:** `TranslatingDtoService` (via `Images/LanguageImageTags`) replaces `ImageTags[Primary|Logo|Thumb]`, and
  `SeriesPrimaryImageTag`, `SeriesThumbImageTag`, `ParentLogoImageTag`, `ParentThumbImageTag`,
  `ParentPrimaryImageTag` when they point at an item with a language image, by a tag `jbl{lang}_{hash}`, with its
  blurhash in `ImageBlurHashes`. `ImageController` asks `LanguageImageGate` (Jellyboost.Abstractions) for such a tag and
  serves that file; resizing and caching work as for any image (the cache key is the file path and date). An unknown
  or stale `jbl` tag gets the library image.
- **Removal:** an item removed from the library loses its rows and folder (`Images/LanguageImageService`).

### 1.8 Edge cases

- **Locked or hand-edited fields** only affect the library language. Translations are still served.
- **Cached responses:** after a user changes language, the web client clears its query cache and reloads. Other
  clients pick up the new language on their next request. Downloaded or offline items keep the text they were saved
  with.
- **Sessions and "now playing":** these also go through `IDtoService` with the session's user, so they are translated
  too.

### 1.9 API (`Jellyboost.Languages/Api/LanguagesController`)

| Endpoint | Who | Purpose |
|---|---|---|
| `GET /Jellyboost/Languages/Users/{userId}` | that user, or an admin | `{ metadataLanguage, understoodLanguages[], libraryLanguages[] }` |
| `POST /Jellyboost/Languages/Users/{userId}` | that user, or an admin | `{ metadataLanguage: "en" \| null, understoodLanguages: ["fr", "en"] }`; 400 for a language the server doesn't know; starts fetching if the metadata language is new |
| `GET /Jellyboost/Languages/Status` | admin | phase 2: per language: users, translated items, missing items, last run; users whose languages are not household languages |
| `POST /Jellyboost/Languages/Fetch` | admin | phase 2: runs the task now (until then, the "Fetch metadata translations" scheduled task does it) |

The endpoints take a user id because the Display settings page also edits other users' settings when an admin opens
it.

All endpoints are new, so `openapi-compat.py` should pass.

### 1.10 Web

- **Settings → Display:** a "Metadata language" dropdown, built from `/Localization/Cultures`, with language names in
  the interface language.
  - "Library default" comes first and is what new users get (decision 2).
  - If the interface language differs from the metadata language, show a one-line hint offering to use the interface
    language. The interface language is per device, so it is never copied over silently.
  - When a user picks a language and their audio or subtitle preference is empty, offer to set those preferences to
    the same language (see Part 2, "What each person gets"). Phase 2.
  - Below it, **"Languages I understand"**: a checkbox list of every language, the ticked ones first, in the order
    given.
- **Dashboard → Jellyboost → Languages:** the status table, plus a "Fetch now" button.
- **Strings:** add them to `en-us.json` and `fr.json`, like the Prune strings.

## Part 2: Releases tiers and several languages

### The tiers rank the household's copy, not one person's

There is one file per title on disk, and everybody watches it. So the tiers can't follow each user's language: two
people with different languages would want different files, and the copy would flip back and forth. Instead, the tiers
measure **how well one file serves the whole household**. A copy that works for both French and English speakers
always ranks above a copy that works for only one. A copy that suits one person better at the other's expense ranks
lower, so nobody's request can push the household there.

The household languages are French and English (decision 4). Today's ladder already encodes exactly that. Here is what
each tier gives each person ("orig" = original audio, "subs" = subtitles):

**Standard ladder** (original not French):

| Tier | Contents | French speaker | English speaker |
|---|---|---|---|
| 1 | orig + French audio, English + French subs | French audio | orig if English, else English subs |
| 2 | orig + French audio, English subs | French audio | same |
| 3 | orig, English + French subs | French subs | same |
| 4 | orig, English subs | **nothing** | same |
| 5 | English audio, no English subs | French audio only if present | English audio |

**French ladder** (original French; French audio is required):

| Tier | Contents | French speaker | English speaker |
|---|---|---|---|
| 1 | English + French subs | French audio | English subs |
| 2 | English subs | French audio | English subs |
| 3 | French subs | French audio | **nothing** |
| 4 | no subs | French audio | **nothing** |

So the ladder needs no new language logic. Part 2 is about two gaps.

### Gap 1: an upgrade can take a language away

Moving up a tier keeps every language served, except in one case: **standard T5 → T4**. A T5 copy with English
*and French* audio but no English subtitles serves both people. A T4 copy (original audio + English subs, no French)
drops the French speaker, yet it counts as an upgrade.

**Fix: a coverage guard.** `covers(streams)` returns the household languages a file serves, where a language counts as
served by an audio *or* a subtitle track in it. A replacement is accepted only if it serves every language the current
copy serves. Otherwise it is held back, and the panel shows why ("would lose French").

- The guard belongs next to `rank` in `tiers.py` (`covers`, plus `lost(current, candidate)`), ported to
  `ReleaseTiers.Covers` / `ReleaseTiers.Lost` in C# with mirrored tests. Only the walk chooses a replacement: the
  Jellyboost "better version" request just asks arr-releases to walk, so the guard runs in the walk's verify step
  (after the tier check, before the import). The current file's languages are the streams the library scan stored
  for it (mediaInfo plus sidecar subtitles); the download's come from ffprobe plus its sidecars. A rejected download
  is blocklisted like any other, with the reason "would lose French".
- A file below the floor (for example French audio only on an English film) is no copy to keep, so the guard does not
  hold back a replacement of it; nor does it when the current file's streams are unknown.
- A replacement that serves nobody new but loses nobody is still decided by the tier, as today.

### Gap 2: the panel speaks for the household, not to the person

The panel shows the household tier ("T3"). Under it, add one line **for the person looking**, built from the file's
real tracks (`tracks.ts` already reads them) and that person's language:

- "French audio" or "French subtitles": the copy works for them.
- "Nothing in your language yet": it doesn't. The panel's existing "a better version may exist, with …" line below
  already says what is missing, so the line does not repeat it.

Audio in one of the person's languages wins over subtitles. The line shows only for a single file (a movie or an
episode, whose tracks the page has), only when the panel itself shows, and not at all when the person has no language
set.

The languages used are the ones the user understands, else their audio preference, else their subtitle preference, else
their metadata language. A copy works for them when it has audio or subtitles in one of those languages.

The understood languages of everyone also show which languages the household really needs. The admin status page
(§1.9) can then list the understood languages that no tier looks for yet.

### What each person gets when they watch

Jellyfin already picks tracks per user from the same file, with `AudioLanguagePreference` and
`SubtitleLanguagePreference` on each user. A French speaker and an English speaker watching the same T1 copy get
French audio and original audio with English subtitles. The web setting in §1.10 offers to fill those preferences, so
the per-person choice happens at playback, where it can't affect anybody else.

### Someone outside the household languages

Suppose a German speaker joins. Their user language works for metadata (Part 1), but no tier looks for German tracks.
They tick German in "Languages I understand", and the admin status page (§1.9) lists it as a language no tier looks
for, so the admin sees that it's time to add it to the ladder. If they also tick English, the current ladder already
serves them.
Generalising the ladder to any list of languages, with per-language dub detection, stays out of scope until that
happens.

### When one copy can't serve everyone

Sometimes no single release serves both languages. Jellyboost still keeps **one video file per title**; a second copy
per language is ruled out (decision 6). A SyncPlay group shares one position, and two files that don't line up would
put people at different moments. Two steps add the missing language to that one file instead.

**When it happens.** With French and English speakers:

- **A subtitle is missing** (standard T4: no French subs; French ladder T3 and T4: no English subs). This is the
  common case.
- **The dub and the original are in different releases.** For example, a Japanese film where every release with
  French audio is VF-only, and every release with Japanese audio has no French. Here one person loses either way.
- **Different cuts:** the dub exists only for the theatrical cut, while the kept copy is the extended cut.

**Step 1: add the missing subtitles as a separate file.** The walk already counts subtitle files next to the video
(`tiers.sidecar_langs`). Add a "subtitles" step to arr-releases:

- fetch a subtitle file in the missing language (through Bazarr if it runs on the NAS, else from OpenSubtitles);
- sync it to the file's audio with `ffsubsync`;
- check that the tier rises, and keep the subtitle file only if it does.

That costs a few kilobytes, and it fixes most gaps without downloading a single video.

**Step 2: copy the dub track into the kept file.** When the missing language exists as audio in another release:

1. Download that release, as the walk already does.
2. Check that the two files line up across the whole film, including a PAL speed-up, as described in
   "Making the lining up reliable" below. Different cuts are rejected.
3. When they line up, `mkvmerge` the dub audio track into the kept file with that offset. The result replaces the
   current file through the existing safe swap (verify, then `ManualImport`), so nothing is lost if a step fails.

The result is one file with both languages. SyncPlay keeps working, and it costs about 1 GB of audio.

**When neither step works** (different cuts, a dub that won't line up, no subtitle that passes the checks):

- The file stays as it is, and the tiers decide which copy the household keeps, as today.
- The title goes into the "cannot serve" log.
- The panel's "for you" line says nothing in that person's language fits this copy yet.
- The walk retries when new releases or subtitles appear.

If Radarr or Sonarr later replace the file, the merged track is lost. The measured tier drops, so the walk runs again
and redoes the merge.

### Making the lining up reliable

Reliable here means **never keeping a bad result**, not always finding a good one. Each step:

- picks the candidate most likely to fit;
- lines it up;
- **checks the result in a way that doesn't depend on the tool that lined it up**;
- gives up when in doubt.

A title we can't fix stays exactly as it was and goes into the "cannot serve" log.

#### Subtitles (step 1)

**Picking a candidate.**

1. An OpenSubtitles match by **file hash**: the subtitle was timed for this exact file.
2. Then a match by release name, using Bazarr's scoring.
3. Never a machine translation.

**Lining up.**

- **When the file already has a subtitle in another language** (for example English, and we're adding French): line
  the new subtitle up against that one with `alass`. Lines of dialogue start at about the same moment in every
  language, so this is the most accurate method. `alass` also handles a few cut or added scenes, by splitting the
  subtitle into pieces.
- **Otherwise:** line it up against the speech in the audio with `ffsubsync`, also trying the usual frame-rate ratios
  (25/23.976, 24/23.976).

**Checking.** The subtitle is kept only if all of these hold:

- **Against the existing subtitle**, when there is one: at least 70% of lines pair up, with a median start gap under
  250 ms.
- **Against the speech:** the share of subtitle time that falls on detected speech is at least that of the file's own
  subtitle, minus a small margin. Each film's measure is calibrated on its own subtitle, because the amount of music
  and noise differs between films.
- **Whole film:** the subtitle covers every quarter of the film, and its first and last lines fall inside it. That
  catches a wrong episode or a wrong cut.
- **Pieces:** if `alass` split the subtitle, each piece must pass these checks on its own, and there can only be a
  few pieces.

A candidate that fails makes the walk try the next one, up to 5. After that we give up.

#### Dubs (step 2)

**Lining up.** The dub and the original share the music and sound effects, so their audio can be compared directly:

1. Decode both to mono at 8 kHz.
2. Compare them with a cross-correlation that ignores volume and EQ differences (GCC-PHAT). Use a 10-second window
   every 30 seconds **across the whole film**, which gives the offset over time. Only windows with a clear peak count;
   quiet scenes are skipped.
3. Read the shape of that offset over time:

| Offset over time | Meaning | Decision |
|---|---|---|
| Flat (within 20 ms) in at least 80% of usable windows, and in every quarter of the film | Same cut, constant delay | Merge with that offset |
| A straight slope that matches a known speed ratio (25/23.976, 24/23.976, 25/24) | Speed-up or slow-down, as with PAL | Stretch the dub without changing its pitch, then measure again: it must now be flat |
| Steps | Scenes cut or added | Reject |
| Too few usable windows | Can't tell | Reject |

The 40 ms tolerance used below is under what viewers notice: about 45 ms with the sound early, 125 ms with the sound
late (ITU-R BT.1359).

**Checking the merged file.** Measure the offset curve again, this time between the original track and the dub track
**inside the merged file**. It must be 0 ± 40 ms in every usable window, and the dub must be as long as the video.
This checks the final file, not the calculation that produced it. If it fails, the release is rejected and the walk
goes on.

#### Undo

- **Merged files:** the file from before the merge is kept for 30 days on the archive disk.
- **"Out of sync" in the player menu**, available to everyone. It puts back the previous file, or deletes the
  subtitle file. It blocks that release or subtitle for that title, so it isn't picked again, and it logs the case to
  improve the thresholds.

#### Where it runs

arr-releases stays plain Python with no dependencies; today it uses `docker exec` with the arrs' bundled `ffprobe`. The
heavy tools go in a separate `arr-align` image, which the walk runs with `docker run --rm` on the two files:
`ffmpeg`, `mkvmerge`, `numpy`/`scipy`, `ffsubsync` and `alass`. It returns a JSON verdict with the offsets and scores,
which the walk stores for the panel and the log.

Decoding a 2-hour film's audio takes about a minute on the NAS. The correlation takes seconds.

#### Measuring before switching it on

The thresholds above are a starting point. They are set from our own library before anything changes a file.

1. **Build ground truth.** Use files that already have both languages, such as MULTi releases (French and original
   audio) and files with English and French subtitles. Remove one track, then damage it on purpose:
   - delay it;
   - apply a PAL speed-up;
   - cut a scene;
   - swap in a subtitle from the wrong episode.
2. **Run the pipeline on that set.**
   - It must **never** accept a damaged case it can't truly fix.
   - Record how often it succeeds and its typical error.
   - Adjust the thresholds until both hold.
3. **Dry run.** Run steps 1 and 2 in the walk with `--service-dry-run` for a few weeks. They log what they would do
   without touching any file. Spot-check a sample by watching it.
4. **Then switch it on.** Keep the "Out of sync" reports as the ongoing measure.

### How to roll it out

Build step 1, then step 2, each measured as above. Have the walk log every title it still can't fix ("cannot serve:
…"), so we know how many are left.

### As built (phase 3b)

Steps 1 and 2 live in `nas/arr-releases` (`subtitles.py`, `dubs.py`, `steps.py`, the `align/` image); its README has the
details. Where they differ from the above:

- **Both steps are off** (`SUBS_STEP=0`, `DUB_STEP=0`) until measured on real files. So far the harness only ran on
  synthetic media (0 false accepts there); real-media calibration is still to do.
- **Walks still run only on request.** The subtitle step runs at the start of a walk, before any release search; nothing
  retries by itself when new releases or subtitles appear.
- **Subtitle checks:** one more, found by the harness: the share of lines that *start* on a speech onset must match the
  file's own subtitle (minus a margin) and clearly beat the same subtitle shifted. Speech overlap alone let a
  wrong-episode subtitle through once ffsubsync had fitted it to the audio. Without an own subtitle, the speech checks use
  an absolute floor plus the shifted-copy contrast. The speech detector is our own (energy in the speech band), not the
  one ffsubsync uses.
- **Bazarr** has no call that hands a subtitle back: its manual download writes the file next to the video, which the step
  moves out at once and checks like any other. Bazarr does not run on the NAS, so that path is untested; OpenSubtitles
  (an API key in the conf) is the one in use.
- **Speed changes:** a 4 % PAL speed-up smears 10 s windows too much to show a slope, so `dub-check` also tries each known
  ratio on the decoded dub. The stretch tries `atempo` (pitch kept) first, then `asetrate` (which also undoes the raised
  pitch of a classic PAL speed-up), and keeps whichever measures flat.
- **Reference track:** when the dub release also has audio in the kept file's language, `dub-check` measures against that
  track (same language) and merges its dub track with the same offset. The merged-file check then compares across
  languages, through the shared music and effects.
- **Dub sources:** with the dub step on, a walk also downloads releases whose title says French audio (MULTi, VFF...)
  even when they promise no better copy, after the better candidates.
- **Undo** keeps the pre-merge file in `UNDO_DIR` (meant for the archive disk); left empty, it goes beside the downloads.
  "Out of sync" reverts what was added to the file being played (subtitle and dub alike unless the API is given a kind).
- **Cannot serve** lists every title whose file still leaves a household language out when a walk ends, steps on or off.

## Part 3: Discover in the user's language

`FeedService.Locale` becomes `LocaleFor(userId)`. It uses the user language, else `DiscoverConfiguration.MetadataLanguage`,
else the server language, else `en`. The row, catalog, genre, details and live methods now take `jellyfinUserId` too
(the controller passes the caller), and every cache key (lists, details, genres, recommendations, "for you") already
ends in `locale`, so this is mostly plumbing. `CachedDetailsAsync` in `RequestAsync` stays on the household locale,
because requests are sent by TMDB id.

Discover does not reference `Jellyboost.Languages`: it asks `IUserMetadataLanguage` (in `Jellyboost.Abstractions`).
Discover registers `NullUserMetadataLanguage` with `TryAdd`; `AddJellyboostLanguages`, which runs later, registers
`UserLanguageStore` for it, and the last registration wins.

`Region` stays household-wide: it decides which streaming services are available where the server is.

**The `Live` WebSocket feed** carries titles (downloads and wanted requests). The base listener already builds the
payload once per subscribed connection (`GetDataToSendForConnection`), so `DiscoverLiveWebSocketListener` overrides it
to build it in the connection user's language. That costs nothing more than before, and titles are cached per language.
API-key connections get the household language. The web client clears its query cache when the metadata language
changes, and its React Query keys already include the user id, so two people on one browser never share a list.

## Part 4: formatting in the web client

- Format every Jellyboost date and number with `globalize.getCurrentLocale()`. Today some places pass `undefined`,
  which uses the browser's language: `RequestPanel.tsx`, `DiscoverRows.tsx`, `dashboard/prune/LogSection.tsx`,
  `KeptForeverSection.tsx`.
- `discover/units.ts`: replace the French special case with `Intl.NumberFormat(locale, { style: 'unit', unit: 'gigabyte' })`.

Done in phase 5 with `jellyboost/locale.ts` (`uiLocale()`, `formatDateTime()`; the formatting itself is in `intl.ts`,
which the tests can import). Intl's units differ slightly from before: `kB` (not `KB`), `512 byte` in English.
`formatPercent` takes the locale too: `42%` in English, `42 %` in French.

## Upstream files touched

The changes to upstream files stay small, which keeps upstream syncs cheap:

| File | Change |
|---|---|
| `Jellyfin.Server/CoreAppHost.cs` | Register `AddJellyboostLanguages()` after the base services, and add the assembly to the parts list |
| `Jellyfin.Api/Controllers/ImageController.cs` | Phase 5: serve the per-language image for a `jbl` tag (`LanguageImageGate`) |

Everything else lives in `src/Jellyboost.Languages`, `Jellyboost.Data`, `Jellyboost.Releases`, `Jellyboost.Prune`,
`Jellyboost.Discover`, `web/src/jellyboost` and `nas/arr-releases`.

## Phases

1. **User language and translations:**
   - the tables and migration;
   - the fetcher (movies, series, seasons with episodes);
   - both decorators: text, sorting, the A–Z bar and search;
   - the language endpoints (`Jellyboost/Languages/Users/{userId}`) and the web setting.

   This is the user-facing win. Sorting is in this phase because library-language sorting isn't acceptable (decision 1).
2. **Coverage:** search hints, genres, collections, season names, Prune notice titles, and the admin status page.
3. **Releases:**
   - the coverage guard (Python, then C#, then both callers) and the "for you" line in the panel;
   - the walk's subtitle step (step 1) and dub merging (step 2), with the "cannot serve" log.
4. **Discover per user.**
5. **Polish:** web formatting and per-language images.

### Phase 2 as built (differences from the above)

- **Search hints:** `SearchEngine` builds its query with `new InternalItemsQuery(user)`, so search already goes through
  `TranslatingItemRepository`. The filter (`SearchHintsTranslationFilter`, added with `Configure<MvcOptions>`) uses the
  user the search ran for: `userId` from the query, else the caller.
- **Genres:** the lists are fetched by the nightly task, for the wanted languages and the library languages. A name is
  matched in the item's list (`movie` for movies and collections, `tv` for series, seasons and episodes) and its library
  language first, then in any list. Genre items are translated in `GetItemByNameDto` (the `/Genres` lists) and in
  `GetBaseItemDto` (`/Genres/{name}`); their ids, and so the links, stay the library's.
- **Season names:** also applied to `SeasonName` on episodes. The user's language picks the server culture by exact
  tag, then the bare language, then `xx-XX` (`en` → `en-US`).
- **Prune notices:** through `IUserItemNames` (Jellyboost.Abstractions; `NullUserItemNames` until Languages replaces
  it). Translated on the notices people see (`Notices`, `Keep`, undo, the replacements of "Keep forever"); the
  administrator's preview, log and "kept forever" list show the stored titles.
- **Status:** "translated" counts items with text from TMDB (episodes included); "missing" counts movies, series, seasons
  and collections **with a TMDB id** not fetched yet. The last run is the task's; each language also has its last fetch
  time. `POST Fetch` answers 204.
- **Web:** the audio/subtitle offer is a confirm dialog shown after saving, only when the metadata language changed.

## Tests

- **Unit:**
  - choosing a variant (`fr` → `fr-FR` → `fr-CA`; `pt-BR` exact) and the per-field fallback;
  - detecting placeholder episode names;
  - which fields are overwritten, depending on `DtoOptions`;
  - parsing the TMDB translation fixtures;
  - article stripping for `SortName`, and `ForcedSortName` winning;
  - the repository decorator on a fake inner repository:
    - pass-through for library-language users;
    - stable sort keeps the secondary order;
    - A–Z filters on translated keys;
    - paging and `TotalRecordCount`;
    - the search union and its ranking;
    - the 20,000-id fallback.
- **Integration**, in the style of the Prune tests:
  - both decorators are the resolved services;
  - a French library with an English user:
    - returns English `Name`, `SeriesName` and `Overview` from `/Items` and `/Shows/{id}/Episodes`;
    - lists movies in English alphabetical order, page by page;
    - finds a film by its English and its French title, but not by a German one;
    - doesn't return items hidden from that user by a translated search;
  - a removed item drops its rows;
  - picking a new language starts the task.
- **Releases:**
  - the existing Python and C# tier cases pass unchanged;
  - new `covers` cases, including T5-with-French → T4 being held back;
  - checking that two files line up, on fixtures:
    - same cut with an offset → merged;
    - different cut → rejected;
    - 25 fps against 23.976 fps → stretched, then accepted only if flat;
    - quiet film with too few usable windows → rejected;
  - checking the merged file: a dub planted with a 100 ms error is caught;
  - subtitles: a subtitle from the wrong episode, and one 2 s off, are both rejected;
  - the ground-truth run (§ "Measuring before switching it on") is kept as a repeatable script, not a one-off;
  - the subtitle step keeps a subtitle file only when the tier rises;
- **Web:** the settings form, the "for you" line, and the formatting helpers.

## Decisions (2026-11-04)

1. **Sorting in the library language is not acceptable.** The repository decorator sorts in the user's language from
   phase 1 (§1.6).
2. **New users start with the library language.**
3. **Search matches the library language and the user's language**, not every language.
4. **The household languages are French and English.** That is today's ladder; Part 2 adds the coverage guard and the
   per-person line.
5. **TMDB is the only source of translations.** There are no manual translations.
6. **One video file per title.** There is no second copy per language. A missing language is added to that file, as
   a subtitle file or a merged dub track, or not at all. This keeps SyncPlay working with no special rules.
