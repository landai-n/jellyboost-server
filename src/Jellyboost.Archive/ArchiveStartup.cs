using Jellyboost.Abstractions;
using Microsoft.Extensions.Hosting;

namespace Jellyboost.Archive;

/// <summary>
/// Loads the inventory and plugs it into the upstream hooks, when the archive is configured. When it is not, the gate stays
/// the null inventory and nothing in the server changes.
/// </summary>
public sealed class ArchiveStartup : IHostedService
{
    private readonly ArchiveInventory _inventory;
    private readonly FileReaderRegistry _readers;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveStartup"/> class.
    /// </summary>
    /// <param name="inventory">The inventory.</param>
    /// <param name="readers">The reader registry.</param>
    public ArchiveStartup(ArchiveInventory inventory, FileReaderRegistry readers)
    {
        _inventory = inventory;
        _readers = readers;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_inventory.IsEnabled)
        {
            return;
        }

        await _inventory.LoadAsync(cancellationToken).ConfigureAwait(false);
        ArchiveGate.Readers = _readers;
        ArchiveGate.Current = _inventory;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (ReferenceEquals(ArchiveGate.Current, _inventory))
        {
            ArchiveGate.Current = NullArchiveInventory.Instance;
        }

        if (ReferenceEquals(ArchiveGate.Readers, _readers))
        {
            ArchiveGate.Readers = NullFileReaderRegistry.Instance;
        }

        return Task.CompletedTask;
    }
}
