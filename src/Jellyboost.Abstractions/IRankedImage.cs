namespace Jellyboost.Abstractions;

/// <summary>An image of a title on TMDB, as far as choosing one goes.</summary>
public interface IRankedImage
{
    /// <summary>Gets TMDB's file path (<c>/abc.jpg</c>).</summary>
    string FilePath { get; }

    /// <summary>Gets the language of the text on it (<c>iso_639_1</c>), or null (or <c>xx</c>) for none.</summary>
    string? Language { get; }

    /// <summary>Gets the vote average.</summary>
    double VoteAverage { get; }

    /// <summary>Gets the vote count.</summary>
    int VoteCount { get; }
}
