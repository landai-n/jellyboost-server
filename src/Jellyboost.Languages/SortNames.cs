using System.Text;
using Jellyfin.Extensions;
using MediaBrowser.Model.Configuration;

namespace Jellyboost.Languages;

/// <summary>
/// Sort keys and search names of translated titles, built the way Jellyfin builds <c>SortName</c> (<c>BaseItem.CreateSortName</c>)
/// and <c>CleanName</c> (<c>BaseItemRepository.GetCleanValue</c>), so translated and untranslated titles sort and match alike.
/// The server's words to remove (English articles by default) are joined by the articles of the title's language.
/// </summary>
public static class SortNames
{
    private static readonly Dictionary<string, string[]> Articles = new(StringComparer.Ordinal)
    {
        ["en"] = ["the", "a", "an"],
        ["fr"] = ["le", "la", "les", "un", "une", "des"],
        ["de"] = ["der", "die", "das", "ein", "eine"],
        ["es"] = ["el", "la", "los", "las", "un", "una"],
        ["it"] = ["il", "lo", "la", "i", "gli", "le", "un", "una", "uno"],
        ["pt"] = ["o", "a", "os", "as", "um", "uma"],
        ["nl"] = ["de", "het", "een"],
    };

    // articles written against the next word ("l'amour"), removed at the start of the title only
    private static readonly Dictionary<string, string[]> Elided = new(StringComparer.Ordinal)
    {
        ["fr"] = ["l'", "l’"],
        ["it"] = ["l'", "l’"],
    };

    /// <summary>The sort key of a title in a language.</summary>
    /// <param name="name">The title.</param>
    /// <param name="language">Its language.</param>
    /// <param name="configuration">The server configuration (words and characters to remove).</param>
    /// <returns>The sort key, or null for an empty title.</returns>
    public static string? Create(string? name, string? language, ServerConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var sortable = name.Trim().ToLowerInvariant();
        var lang = LanguageTags.Base(language);
        if (Elided.TryGetValue(lang, out var elided))
        {
            foreach (var prefix in elided)
            {
                if (sortable.StartsWith(prefix, StringComparison.Ordinal) && sortable.Length > prefix.Length)
                {
                    sortable = sortable[prefix.Length..];
                    break;
                }
            }
        }

        var words = configuration.SortRemoveWords.AsEnumerable();
        if (Articles.TryGetValue(lang, out var articles))
        {
            words = words.Concat(articles);
        }

        foreach (var search in words.Distinct(StringComparer.Ordinal))
        {
            if (sortable.StartsWith(search + " ", StringComparison.Ordinal))
            {
                sortable = sortable.Remove(0, search.Length + 1);
            }

            sortable = sortable.Replace(" " + search + " ", " ", StringComparison.Ordinal);
            if (sortable.EndsWith(" " + search, StringComparison.Ordinal))
            {
                sortable = sortable.Remove(sortable.Length - (search.Length + 1));
            }
        }

        foreach (var removeChar in configuration.SortRemoveCharacters)
        {
            sortable = sortable.Replace(removeChar, string.Empty, StringComparison.Ordinal);
        }

        foreach (var replaceChar in configuration.SortReplaceCharacters)
        {
            sortable = sortable.Replace(replaceChar, " ", StringComparison.Ordinal);
        }

        return ModifySortChunks(sortable);
    }

    /// <summary>The search name of a title: lower case, without diacritics, like Jellyfin's <c>CleanName</c>.</summary>
    /// <param name="value">The title or the search term.</param>
    /// <returns>The cleaned value, or null for an empty one.</returns>
    public static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.RemoveDiacritics().ToLowerInvariant();

    /// <summary>A copy of <c>BaseItem.ModifySortChunks</c> (internal there): numbers padded to 10 digits, then plain ASCII.</summary>
    private static string ModifySortChunks(ReadOnlySpan<char> name)
    {
        static void AppendChunk(StringBuilder builder, bool isDigitChunk, ReadOnlySpan<char> chunk)
        {
            if (isDigitChunk && chunk.Length < 10)
            {
                builder.Append('0', 10 - chunk.Length);
            }

            builder.Append(chunk);
        }

        if (name.IsEmpty)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(name.Length);
        int chunkStart = 0;
        bool isDigitChunk = char.IsDigit(name[0]);
        for (int i = 0; i < name.Length; i++)
        {
            var isDigit = char.IsDigit(name[i]);
            if (isDigit != isDigitChunk)
            {
                AppendChunk(builder, isDigitChunk, name.Slice(chunkStart, i - chunkStart));
                chunkStart = i;
                isDigitChunk = isDigit;
            }
        }

        AppendChunk(builder, isDigitChunk, name.Slice(chunkStart));
        var result = builder.ToString().RemoveDiacritics();
        if (!result.All(char.IsAscii))
        {
            result = result.Transliterated();
        }

        return result;
    }
}
