using System.Text.Json;
using System.Text.Json.Serialization;

namespace Memorith.Core.Guests;

/// <summary>
/// The kind of external identifier an <see cref="IdentityLink"/> carries (<c>identity_link.kind</c>): one of the two
/// built-in kinds, Sitecore's anonymous keys, or the name of an identity provider the tenant configures
/// (<c>email</c>, <c>membershipId</c>, ...; ADR-0019). Compared ordinally; <c>default</c> is <see cref="BrowserId"/>.
/// </summary>
[JsonConverter(typeof(IdentityKindJsonConverter))]
public readonly record struct IdentityKind
{
    /// <summary>Longest kind name (<c>identity_link.kind</c>).</summary>
    public const int MaxLength = 64;

    private readonly string? name;

    /// <summary>A kind named <paramref name="name"/>; see <see cref="IsValidName"/>.</summary>
    /// <exception cref="ArgumentException">The name is not a valid kind name.</exception>
    public IdentityKind(string name)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException(
                $"'{name}' is not an identity kind: 1–{MaxLength} letters, digits or '_', starting with a letter.", nameof(name));
        }

        this.name = name;
    }

    /// <summary>The Sitecore Cloud SDK browser id (built in; the default guest reference).</summary>
    public static IdentityKind BrowserId { get; } = new("browser_id");

    /// <summary>The Sitecore CDP guest ref (built in).</summary>
    public static IdentityKind CdpGuestRef { get; } = new("cdp_guest_ref");

    /// <summary>The kind's name as stored and sent on the wire.</summary>
    public string Name => name ?? "browser_id";

    /// <summary>True for <see cref="BrowserId"/> and <see cref="CdpGuestRef"/>; false for a configured identity provider.</summary>
    public bool IsBuiltIn => this == BrowserId || this == CdpGuestRef;

    /// <summary>1–<see cref="MaxLength"/> ASCII letters, digits or <c>_</c>, starting with a letter.</summary>
    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= MaxLength }
        && char.IsAsciiLetter(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public bool Equals(IdentityKind other) => string.Equals(Name, other.Name, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Name);

    public override string ToString() => Name;
}

/// <summary>Writes an <see cref="IdentityKind"/> as its name (messages, API responses).</summary>
public sealed class IdentityKindJsonConverter : JsonConverter<IdentityKind>
{
    public override IdentityKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetString() is { } name && IdentityKind.IsValidName(name)
            ? new IdentityKind(name)
            : throw new JsonException("An identity kind must be a name such as browser_id or email.");

    public override void Write(Utf8JsonWriter writer, IdentityKind value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Name);
    }
}
