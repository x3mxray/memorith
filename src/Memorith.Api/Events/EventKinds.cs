using System.Collections.Frozen;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;

namespace Memorith.Api.Events;

/// <summary>
/// Turns the <c>kind</c> of an incoming event into a <see cref="SignalKind"/> (T3c.6): a built-in kind name
/// (<see cref="BuiltInNames"/>, ignoring case), else an alias of the tenant's vertical pack
/// (<see cref="VerticalPack.EventKindAliases"/>, e.g. travel <c>BOOKING</c> → ORDER), else unknown (the request is a 400).
/// </summary>
internal static class EventKinds
{
    private static readonly FrozenDictionary<string, SignalKind> BuiltIn = new Dictionary<string, SignalKind>(StringComparer.OrdinalIgnoreCase)
    {
        ["VIEW"] = SignalKind.View,
        ["ADD"] = SignalKind.Add,
        ["CHECKOUT"] = SignalKind.Checkout,
        ["SEARCH"] = SignalKind.Search,
        ["IDENTITY"] = SignalKind.Identity,
        ["ORDER"] = SignalKind.Order,
        ["CHAT"] = SignalKind.Chat,
        ["REVIEW"] = SignalKind.Review,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The built-in kind names, in API order.</summary>
    public static IReadOnlyList<string> BuiltInNames { get; } = ["VIEW", "ADD", "CHECKOUT", "SEARCH", "IDENTITY", "ORDER", "CHAT", "REVIEW"];

    /// <summary>The signal kind of <paramref name="kind"/> for a tenant on <paramref name="pack"/>, or null when it is unknown.</summary>
    public static SignalKind? Resolve(string? kind, VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        var trimmed = kind.Trim();
        if (BuiltIn.TryGetValue(trimmed, out var builtIn))
        {
            return builtIn;
        }

        return pack.EventKindAliases.TryGetValue(trimmed, out var alias) ? alias : null;
    }

    /// <summary>Whether a signal of <paramref name="kind"/> carries text for extraction (CHAT, REVIEW, support notes).</summary>
    public static bool IsText(SignalKind kind) => kind is SignalKind.Chat or SignalKind.Review or SignalKind.SupportNote;

    /// <summary>The kind as an upper-case tag (<c>ORDER</c>, <c>SUPPORT_NOTE</c>), for telemetry and messages.</summary>
    public static string Name(SignalKind kind) => kind switch
    {
        SignalKind.SupportNote => "SUPPORT_NOTE",
        _ => kind.ToString().ToUpperInvariant(),
    };
}
