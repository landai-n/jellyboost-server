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

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveStartup"/> class.
    /// </summary>
    /// <param name="inventory">The inventory.</param>
    public ArchiveStartup(ArchiveInventory inventory)
    {
        _inventory = inventory;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_inventory.IsEnabled)
        {
            return;
        }

        await _inventory.LoadAsync(cancellationToken).ConfigureAwait(false);
        ArchiveGate.Current = _inventory;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (ReferenceEquals(ArchiveGate.Current, _inventory))
        {
            ArchiveGate.Current = NullArchiveInventory.Instance;
        }

        return Task.CompletedTask;
    }
}
