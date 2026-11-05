using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// One media file (an episode, a movie) and where it lives. The authoritative inventory of what is on LTS, so the server
/// knows the archive contents without touching the disk. The unit of storage is the file: a season or a series is
/// archived when all its files are.
/// </summary>
public class StorageTier
{
    /// <summary>On STS, the library path. Served from STS.</summary>
    public const string Sts = "STS";

    /// <summary>Being copied to LTS; still served from STS.</summary>
    public const string Archiving = "ARCHIVING";

    /// <summary>Copied and swapped; served from LTS while the STS source is kept until no reader holds it.</summary>
    public const string LtsDraining = "LTS_DRAINING";

    /// <summary>On LTS (the archive). Served from LTS.</summary>
    public const string Lts = "LTS";

    /// <summary>Being copied back to STS; still served from LTS.</summary>
    public const string Restoring = "RESTORING";

    /// <summary>Copied back and swapped; served from STS while the LTS source is kept until no reader holds it.</summary>
    public const string StsDraining = "STS_DRAINING";

    /// <summary>Gets every state, in the order of the lifecycle.</summary>
    public static readonly string[] AllStates = [Sts, Archiving, LtsDraining, Lts, Restoring, StsDraining];

    /// <summary>Gets a value indicating whether a state is served from LTS (the library item path then points at LTS).</summary>
    /// <param name="state">The state.</param>
    /// <returns>True for LTS_DRAINING, LTS and RESTORING.</returns>
    public static bool IsServedFromLts(string state) => state is LtsDraining or Lts or Restoring;

    /// <summary>Gets or sets the file id.</summary>
    public Guid FileId { get; set; }

    /// <summary>Gets or sets the library items the file belongs to, as a JSON array of ids (several for <c>S01E01-E02</c>).</summary>
    public string ItemIds { get; set; } = "[]";

    /// <summary>Gets or sets the series of the file, if any.</summary>
    public Guid? SeriesId { get; set; }

    /// <summary>Gets or sets the season of the file, if any.</summary>
    public Guid? SeasonId { get; set; }

    /// <summary>Gets or sets the state of the file, one of <see cref="AllStates"/>. The only value that decides which path is served.</summary>
    public string Tier { get; set; } = Sts;

    /// <summary>Gets or sets the library (STS) path of the file; also the identity the item id was derived from.</summary>
    public string StsPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the archive (LTS) path of the file.</summary>
    public string LtsPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the sidecars (subtitles, nfo, thumbs) moved with the file, as a JSON array of {Sts, Lts}.</summary>
    public string Sidecars { get; set; } = "[]";

    /// <summary>Gets or sets the size of the file in bytes.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets when the file was last moved (UTC).</summary>
    public DateTime? MovedAt { get; set; }

    /// <summary>Gets or sets when the file was last read (UTC).</summary>
    public DateTime? LastAccess { get; set; }

    /// <summary>Gets or sets the jellyboost-grab record (title, wanted episodes, files) taken before the archive, as JSON; owned by the jellyboost-grab integration. The column keeps the name it had when Sonarr and Radarr were used.</summary>
    public string? ArrSnapshot { get; set; }

    /// <summary>Gets a value indicating whether the file is currently served from LTS.</summary>
    public bool ServedFromLts => IsServedFromLts(Tier);

    /// <summary>Gets a copy of the row, so in-memory readers never see a half-written row.</summary>
    /// <returns>The copy.</returns>
    public StorageTier Clone() => (StorageTier)MemberwiseClone();
}
