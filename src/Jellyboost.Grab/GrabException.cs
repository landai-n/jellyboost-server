namespace Jellyboost.Grab;

/// <summary>Why a call to jellyboost-grab failed.</summary>
public enum GrabFailure
{
    /// <summary>The URL is not set, or the token file is missing or unreadable.</summary>
    NotConfigured,

    /// <summary>The service cannot be reached, timed out or failed (5xx).</summary>
    Unreachable,

    /// <summary>The service rejected the token (401 / 403).</summary>
    Unauthorized,

    /// <summary>The service does not know the title, file or download (404).</summary>
    NotFound,

    /// <summary>The service refused because of the state of the thing asked about (409).</summary>
    Conflict,

    /// <summary>The service refused the request (400 / 413), which is a bug of this client.</summary>
    BadRequest,

    /// <summary>A path under the LTS root was about to be sent to the service.</summary>
    LtsPath,
}

/// <summary>Failure talking to jellyboost-grab. The message is safe to show to users: it never holds the token.</summary>
public sealed class GrabException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="GrabException"/> class.</summary>
    /// <param name="failure">What went wrong.</param>
    /// <param name="message">A message for the user.</param>
    public GrabException(GrabFailure failure, string message)
        : base(message)
    {
        Failure = failure;
    }

    /// <summary>Gets what went wrong.</summary>
    public GrabFailure Failure { get; }
}
