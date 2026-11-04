using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;

namespace Jellyboost.Languages;

/// <summary>The metadata languages of the libraries, and the server's: the languages the library text is stored in.</summary>
public static class LibraryLanguages
{
    /// <summary>Gets the metadata language of every library and the server's, normalized, each once.</summary>
    /// <param name="library">The library manager.</param>
    /// <param name="config">The server configuration.</param>
    /// <returns>The languages.</returns>
    public static IReadOnlyList<string> Get(ILibraryManager library, IServerConfigurationManager config)
        => library.GetVirtualFolders()
            .Select(f => f.LibraryOptions?.PreferredMetadataLanguage)
            .Append(config.Configuration.PreferredMetadataLanguage)
            .Select(LanguageTags.Normalize)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}
