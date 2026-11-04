using Jellyboost.Abstractions;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages.Images;

/// <summary>
/// Plugs the per-language images into the image endpoint (<see cref="LanguageImageGate"/>) while the server runs, and forgets
/// the images (rows and files) of an item removed from the library.
/// </summary>
public sealed class LanguageImageService : IHostedService
{
    private readonly LanguageImageIndex _index;
    private readonly ILibraryManager _library;
    private readonly ILogger<LanguageImageService> _logger;

    /// <summary>Initializes a new instance of the <see cref="LanguageImageService"/> class.</summary>
    /// <param name="index">The per-language images.</param>
    /// <param name="library">The library manager (removal events).</param>
    /// <param name="logger">The logger.</param>
    public LanguageImageService(LanguageImageIndex index, ILibraryManager library, ILogger<LanguageImageService> logger)
    {
        _index = index;
        _library = library;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        LanguageImageGate.Current = _index;
        _library.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemRemoved -= OnItemRemoved;
        if (ReferenceEquals(LanguageImageGate.Current, _index))
        {
            LanguageImageGate.Current = null;
        }

        return Task.CompletedTask;
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        var id = e.Item.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await _index.RemoveAsync(id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not forget the images in other languages of removed item {Item}", id);
            }
        });
    }
}
