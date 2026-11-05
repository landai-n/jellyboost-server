using Jellyboost.Languages;

namespace Jellyboost.Services;

/// <summary>The languages of each person, without who they are.</summary>
public interface IUserLanguageList
{
    /// <summary>Gets the languages of every person.</summary>
    /// <returns>One entry per person.</returns>
    IReadOnlyList<UserLanguages> All();
}

/// <summary><see cref="IUserLanguageList"/> over <see cref="UserLanguageStore"/>.</summary>
public sealed class StoreLanguageList : IUserLanguageList
{
    private readonly UserLanguageStore _store;

    /// <summary>Initializes a new instance of the <see cref="StoreLanguageList"/> class.</summary>
    /// <param name="store">The store.</param>
    public StoreLanguageList(UserLanguageStore store) => _store = store;

    /// <inheritdoc />
    public IReadOnlyList<UserLanguages> All() => _store.All().Values.ToList();
}
