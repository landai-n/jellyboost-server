namespace Jellyboost.Archive.Arr;

/// <summary>Tuning of the arr archive client.</summary>
public sealed class ArrArchiveOptions
{
    /// <summary>Name of the HttpClient (from IHttpClientFactory) used for all calls.</summary>
    public const string HttpClientName = "Archive.Arr";

    /// <summary>Gets or sets the timeout of one HTTP request.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Gets or sets a value indicating whether RestoreAsync waits for the rescan command and verifies the re-import.</summary>
    public bool WaitForRescan { get; set; } = true;

    /// <summary>Gets or sets how long to wait for the rescan command.</summary>
    public TimeSpan RescanTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Gets or sets the command polling interval.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets a value indicating whether the arr-releases tier is looked up when snapshotting.</summary>
    public bool IncludeReleasesTier { get; set; } = true;
}
