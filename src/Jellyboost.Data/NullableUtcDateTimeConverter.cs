using System;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Jellyboost.Data;

/// <summary>Stores a nullable <see cref="DateTime"/> as UTC and reads it back as UTC.</summary>
public class NullableUtcDateTimeConverter : ValueConverter<DateTime?, DateTime?>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NullableUtcDateTimeConverter"/> class.
    /// </summary>
    public NullableUtcDateTimeConverter()
        : base(
            v => v.HasValue ? UtcDateTimeConverter.ToUtc(v.Value) : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v)
    {
    }
}
