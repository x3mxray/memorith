using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// Stores an enum as its snake_case name (e.g. <c>IdentityKind.CdpGuestRef</c> → <c>cdp_guest_ref</c>),
/// so values in the database match the architecture document and survive enum reordering.
/// </summary>
internal sealed class SnakeCaseEnumConverter<TEnum>() : ValueConverter<TEnum, string>(
    value => ToDatabase(value),
    value => FromDatabase(value))
    where TEnum : struct, Enum
{
    private static readonly FrozenDictionary<TEnum, string> Names =
        Enum.GetValues<TEnum>().ToFrozenDictionary(v => v, v => JsonNamingPolicy.SnakeCaseLower.ConvertName(v.ToString()));

    private static readonly FrozenDictionary<string, TEnum> Values =
        Names.ToFrozenDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);

    public static string ToDatabase(TEnum value) => Names[value];

    public static TEnum FromDatabase(string value) =>
        Values.TryGetValue(value, out var result)
            ? result
            : throw new InvalidOperationException($"Unknown {typeof(TEnum).Name} value '{value}' in the database.");
}
