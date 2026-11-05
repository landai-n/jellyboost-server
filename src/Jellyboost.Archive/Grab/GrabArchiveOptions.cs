namespace Jellyboost.Archive.Grab;

/// <summary>Tuning of the jellyboost-grab archive client.</summary>
public sealed class GrabArchiveOptions
{
    /// <summary>Gets or sets a value indicating whether RestoreAsync checks the files were found again after the rescan.</summary>
    public bool VerifyRestore { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the tier of each file is looked up when snapshotting.</summary>
    public bool IncludeTier { get; set; } = true;
}
