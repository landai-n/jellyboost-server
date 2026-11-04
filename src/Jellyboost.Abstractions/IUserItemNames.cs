using System;

namespace Jellyboost.Abstractions;

/// <summary>
/// The name of a library item in the language a person reads metadata in. Features that store or build titles outside the
/// item DTOs (the Prune notices) ask it here at read time, so they do not depend on Jellyboost.Languages.
/// </summary>
public interface IUserItemNames
{
    /// <summary>Gets the name of an item in a person's metadata language.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="itemId">The item.</param>
    /// <returns>The translated name, or null when the person reads the library language or there is no translation.</returns>
    string? GetName(Guid userId, Guid itemId);
}
