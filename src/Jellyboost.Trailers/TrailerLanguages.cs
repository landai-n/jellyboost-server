using Jellyboost.Abstractions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyboost.Trailers;

/// <summary>The language each person gets trailers in: their metadata language, else the item's library language, else English.</summary>
public class TrailerLanguages
{
    private readonly IUserManager _users;
    private readonly IUserMetadataLanguage _userLanguages;

    /// <summary>Initializes a new instance of the <see cref="TrailerLanguages"/> class.</summary>
    /// <param name="users">The user manager.</param>
    /// <param name="userLanguages">The per-user metadata languages.</param>
    public TrailerLanguages(IUserManager users, IUserMetadataLanguage userLanguages)
    {
        _users = users;
        _userLanguages = userLanguages;
    }

    /// <summary>The language a person gets an item's trailer in.</summary>
    /// <param name="user">The person, or null.</param>
    /// <param name="item">The item.</param>
    /// <returns>The two-letter language.</returns>
    public string For(User? user, BaseItem item)
        => (user is null ? null : TrailerRanking.Language(_userLanguages.GetMetadataLanguage(user.Id))) ?? OfLibrary(item);

    /// <summary>The languages an item's trailer is kept in: one per language read in the household.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The two-letter languages.</returns>
    public virtual IReadOnlyCollection<string> Household(BaseItem item)
    {
        var library = OfLibrary(item);
        var languages = _users.GetUsersIds().Select(u => TrailerRanking.Language(_userLanguages.GetMetadataLanguage(u)) ?? library).Distinct(StringComparer.Ordinal).ToList();
        return languages.Count > 0 ? languages : [library];
    }

    private static string OfLibrary(BaseItem item)
    {
        try
        {
            return TrailerRanking.Language(item.GetPreferredMetadataLanguage()) ?? "en";
        }
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException)
        {
            // an item outside any library (tests)
            return "en";
        }
    }
}
