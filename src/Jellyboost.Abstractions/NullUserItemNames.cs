using System;

namespace Jellyboost.Abstractions;

/// <summary>The names used while per-user languages are not registered: nothing is ever translated.</summary>
public sealed class NullUserItemNames : IUserItemNames
{
    /// <summary>Gets the shared instance.</summary>
    public static readonly NullUserItemNames Instance = new();

    /// <inheritdoc />
    public string? GetName(Guid userId, Guid itemId) => null;
}
