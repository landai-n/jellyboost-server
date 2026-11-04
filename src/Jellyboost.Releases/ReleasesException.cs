namespace Jellyboost.Releases;

/// <summary>Why a call to arr-releases failed.</summary>
public enum ReleasesFailure
{
    /// <summary>The URL is not set, or the token file is missing or unreadable.</summary>
    NotConfigured,

    /// <summary>The service cannot be reached, timed out or failed (5xx).</summary>
    Unreachable,

    /// <summary>The service rejected the token (401 / 403).</summary>
    Unauthorized,

    /// <summary>The service does not know the item (404).</summary>
    NotFound,

    /// <summary>The service refused the request (400 / 413), which is a bug of this client.</summary>
    BadRequest,
}

/// <summary>Failure talking to arr-releases. The message is safe to show to users: it never holds the token.</summary>
public sealed class ReleasesException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ReleasesException"/> class.</summary>
    /// <param name="failure">What went wrong.</param>
    /// <param name="message">A message for the user.</param>
    public ReleasesException(ReleasesFailure failure, string message)
        : base(message)
    {
        Failure = failure;
    }

    /// <summary>Gets what went wrong.</summary>
    public ReleasesFailure Failure { get; }
}
