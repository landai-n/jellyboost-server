using System.Globalization;
using System.Text;
using Jellyboost.Discover.Tmdb;

namespace Jellyboost.Discover.Feeds;

/// <summary>Picks the TMDB entry that matches a Netflix Top 10 title.</summary>
public static class TitleMatcher
{
    public static string Normalize(string s)
    {
        var decomposed = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var space = true;
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                space = false;
            }
            else if (!space)
            {
                sb.Append(' ');
                space = true;
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Among results of the right media type: exact title matches win (most popular first, which
    /// favours the title that is trending right now); otherwise TMDB's own relevance order.
    /// </summary>
    public static TmdbResult? Pick(IEnumerable<TmdbResult> results, string mediaType, string title)
    {
        var candidates = results.Where(r => r.MediaType == mediaType).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var wanted = Normalize(title);
        var exact = candidates
            .Where(r => new[] { r.Title, r.Name, r.OriginalTitle, r.OriginalName }
                .Any(t => t is not null && Normalize(t) == wanted))
            .OrderByDescending(r => r.Popularity)
            .FirstOrDefault();
        return exact ?? candidates[0];
    }
}
