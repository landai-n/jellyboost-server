using System;

namespace Jellyboost.Abstractions;

/// <summary>The inventory used while nothing is archived: every question is answered "no".</summary>
public sealed class NullArchiveInventory : IArchiveInventory
{
    /// <summary>Gets the shared instance.</summary>
    public static readonly NullArchiveInventory Instance = new();

    /// <inheritdoc />
    public bool IsEnabled => false;

    /// <inheritdoc />
    public bool IsArchivedPath(string? path) => false;

    /// <inheritdoc />
    public bool IsArchivedItem(Guid itemId) => false;

    /// <inheritdoc />
    public bool HasArchivedFiles(Guid folderId) => false;

    /// <inheritdoc />
    public string GetLibraryPath(Guid itemId, string path) => path;

    /// <inheritdoc />
    public string ResolveServingPath(Guid mediaSourceId, string path) => path;

    /// <inheritdoc />
    public string ResolveFilePath(string path) => path;

    /// <inheritdoc />
    public bool NotifyStsFileAppeared(Guid itemId, string stsPath) => false;
}
