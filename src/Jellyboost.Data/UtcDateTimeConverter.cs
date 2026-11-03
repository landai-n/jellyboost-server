using System;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Jellyboost.Data;

/// <summary>Stores a <see cref="DateTime"/> as UTC and reads it back as UTC.</summary>
public class UtcDateTimeConverter : ValueConverter<DateTime, DateTime>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UtcDateTimeConverter"/> class.
    /// </summary>
    public UtcDateTimeConverter()
        : base(v => ToUtc(v), v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
    {
    }

    /// <summary>Converts to UTC; an unspecified kind is taken to be UTC already.</summary>
    /// <param name="v">The value.</param>
    /// <returns>The value in UTC.</returns>
    public static DateTime ToUtc(DateTime v)
        => v.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : v.ToUniversalTime();
}
