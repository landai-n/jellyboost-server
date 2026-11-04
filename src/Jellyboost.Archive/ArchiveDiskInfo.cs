namespace Jellyboost.Archive;

/// <summary>Free and total space of the volume holding a path. Replaceable, so tests can simulate a full disk.</summary>
public interface IArchiveDiskInfo
{
    /// <summary>Gets the space available to this process on the volume of <paramref name="path"/>.</summary>
    /// <param name="path">A path on the volume (it need not exist; the nearest existing parent is used).</param>
    /// <returns>Bytes, or <see cref="long.MaxValue"/> when unknown.</returns>
    long GetFreeBytes(string path);

    /// <summary>Gets the size of the volume.</summary>
    /// <param name="path">A path on the volume.</param>
    /// <returns>Bytes, or 0 when unknown.</returns>
    long GetTotalBytes(string path);

    /// <summary>Gets what identifies the volume of a path, so paths on one disk are shown once.</summary>
    /// <param name="path">A path on the volume.</param>
    /// <returns>The volume's mount point; by default the path itself (every path its own volume).</returns>
    string GetVolumeId(string path) => path;
}

/// <summary>Reads the numbers from the operating system.</summary>
public sealed class SystemArchiveDiskInfo : IArchiveDiskInfo
{
    /// <inheritdoc />
    public long GetFreeBytes(string path)
    {
        try
        {
            return new DriveInfo(Existing(path)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    /// <inheritdoc />
    public long GetTotalBytes(string path)
    {
        try
        {
            return new DriveInfo(Existing(path)).TotalSize;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <inheritdoc />
    public string GetVolumeId(string path)
    {
        // on Linux DriveInfo(path) keeps the path as its name: the volume is the deepest mount point holding it
        try
        {
            var full = Path.GetFullPath(Existing(path)).TrimEnd('/') + "/";
            return DriveInfo.GetDrives()
                .Select(d => d.RootDirectory.FullName.TrimEnd('/') + "/")
                .Where(root => full.StartsWith(root, StringComparison.Ordinal))
                .MaxBy(root => root.Length) ?? path;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    private static string Existing(string path)
    {
        var p = path;
        while (!string.IsNullOrEmpty(p) && !Directory.Exists(p))
        {
            p = Path.GetDirectoryName(p);
        }

        return string.IsNullOrEmpty(p) ? path : p;
    }
}
