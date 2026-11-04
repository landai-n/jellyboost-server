using System;

namespace Jellyboost.Abstractions;

/// <summary>
/// Who may request titles through Jellyboost Discover. Other Jellyboost features that follow the same rule (the "better version"
/// search of Jellyboost.Releases) ask it here, so they do not depend on the Discover project or read its settings themselves.
/// </summary>
public interface IDiscoverRequestRights
{
    /// <summary>Gets a value indicating whether a user may request titles.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns>True when the user is allowed to request.</returns>
    bool CanRequest(Guid userId);
}
