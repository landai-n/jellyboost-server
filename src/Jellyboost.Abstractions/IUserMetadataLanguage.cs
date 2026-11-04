using System;

namespace Jellyboost.Abstractions;

/// <summary>
/// The language a person reads metadata in, as Jellyboost.Languages keeps it. Discover asks it here for the TMDB language of
/// each user, so it does not depend on the Languages project. <see cref="NullUserMetadataLanguage"/> answers while Languages is
/// not registered.
/// </summary>
public interface IUserMetadataLanguage
{
    /// <summary>Gets the language a person reads metadata in.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns>The language tag (<c>fr</c>, <c>pt-BR</c>), or null when the person reads the library language.</returns>
    string? GetMetadataLanguage(Guid userId);
}

/// <summary>Nobody set a language: everyone reads the library language.</summary>
public sealed class NullUserMetadataLanguage : IUserMetadataLanguage
{
    /// <summary>Gets the shared instance.</summary>
    public static readonly NullUserMetadataLanguage Instance = new();

    /// <inheritdoc />
    public string? GetMetadataLanguage(Guid userId) => null;
}
