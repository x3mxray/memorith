using System.Globalization;
using System.Text.Json.Nodes;
using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Intake;

namespace Memorith.Api.Events;

/// <summary>Request validation for <c>POST /v1/events</c>. Any invalid event rejects the whole request (400).</summary>
internal static class EventValidator
{
    public const int MaxEventIdLength = 256;
    public const int MaxGuestRefLength = GuestReference.MaxLength;
    public const int MaxIdentifiers = 20;
    public const int MaxSessionIdLength = 128;
    public const int MaxTextLength = 16_000;
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Validates <paramref name="batch"/> and resolves each event for the tenant: its kind with the tenant's
    /// <paramref name="pack"/> (<see cref="EventKinds.Resolve"/>), its guest reference and identities with the tenant's
    /// identity <paramref name="providers"/> (ADR-0019). <paramref name="resolved"/> has one entry per event when there
    /// are no errors.
    /// </summary>
    public static Dictionary<string, string[]> Validate(
        EventBatch? batch, int maxBatchSize, DateTimeOffset now, VerticalPack pack, IdentityProviderSet providers, out IReadOnlyList<ResolvedEvent> resolved)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(providers);
        resolved = [];
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (batch is null || batch.Events.Count == 0)
        {
            errors["events"] = ["The body must contain at least one event."];
            return errors;
        }

        if (batch.Events.Count > maxBatchSize)
        {
            errors["events"] = [string.Create(CultureInfo.InvariantCulture, $"At most {maxBatchSize} events per request.")];
            return errors;
        }

        var results = new ResolvedEvent[batch.Events.Count];
        for (var i = 0; i < batch.Events.Count; i++)
        {
            var e = batch.Events[i];
            var at = string.Create(CultureInfo.InvariantCulture, $"events[{i}]");
            void Add(string field, string message) => errors[$"{at}.{field}"] = [message];

            if (string.IsNullOrWhiteSpace(e.EventId))
            {
                Add("eventId", "Required.");
            }
            else if (e.EventId.Length > MaxEventIdLength)
            {
                Add("eventId", $"At most {MaxEventIdLength} characters.");
            }

            SignalKind? kind = null;
            if (string.IsNullOrWhiteSpace(e.Kind))
            {
                Add("kind", "Required.");
            }
            else if (EventKinds.Resolve(e.Kind, pack) is { } known)
            {
                kind = known;
            }
            else
            {
                var aliases = pack.EventKindAliases.Count == 0 ? string.Empty : $", or an alias: {string.Join(", ", pack.EventKindAliases.Keys.Order(StringComparer.Ordinal))}";
                Add("kind", $"Unknown kind '{Shorten(e.Kind)}'; expected {string.Join(", ", EventKinds.BuiltInNames)}{aliases}.");
            }

            var refErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var guestRef = GuestReference.Resolve(providers, e.GuestRefKind, e.GuestRef, refErrors);
            foreach (var (field, messages) in refErrors)
            {
                errors[$"{at}.{field}"] = messages;
            }

            var identities = Identities(e, providers, Add);

            if (kind is { } k && EventKinds.IsText(k) && string.IsNullOrWhiteSpace(e.Text))
            {
                Add("text", $"Required for {EventKinds.Name(k)} events.");
            }
            else if (e.Text is { Length: > MaxTextLength })
            {
                Add("text", $"At most {MaxTextLength} characters.");
            }

            if (e.SessionId is { Length: > MaxSessionIdLength })
            {
                Add("sessionId", $"At most {MaxSessionIdLength} characters.");
            }

            if (e.OccurredAt is { } occurredAt && occurredAt > now + MaxClockSkew)
            {
                Add("occurredAt", "Must not be in the future.");
            }

            if (kind is { } signalKind && guestRef is { } reference)
            {
                results[i] = new ResolvedEvent(signalKind, reference.Kind, reference.Value, identities);
            }
        }

        if (errors.Count == 0)
        {
            resolved = results;
        }

        return errors;
    }

    /// <summary>
    /// The event's identities in their stored form: <c>identifiers</c>, the <c>email</c> shorthand and any provider's
    /// <c>DataMember</c> in <c>data</c>, without repeats.
    /// </summary>
    private static List<(IdentityKind Kind, string Value)> Identities(EventRequest e, IdentityProviderSet providers, Action<string, string> add)
    {
        var identities = new List<(IdentityKind, string)>();
        void Take(IdentityProvider provider, string id)
        {
            var stored = provider.StoredValue(id);
            if (!identities.Contains((provider.Kind, stored)))
            {
                identities.Add((provider.Kind, stored));
            }
        }

        if (e.Identifiers is { } identifiers)
        {
            if (identifiers.Count > MaxIdentifiers)
            {
                add("identifiers", $"At most {MaxIdentifiers} identifiers.");
                return identities;
            }

            for (var j = 0; j < identifiers.Count; j++)
            {
                var field = string.Create(CultureInfo.InvariantCulture, $"identifiers[{j}]");
                if (CheckIdentifier(identifiers[j]?.Provider, identifiers[j]?.Id, providers, field, add) is { } provider)
                {
                    Take(provider, identifiers[j]!.Id!);
                }
            }
        }

        if (e.Email is { } email)
        {
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@', StringComparison.Ordinal))
            {
                add("email", "Not an email address.");
            }
            else if (!providers.TryGetProvider(IdentityOptions.EmailProvider, out var emailProvider))
            {
                add("email", $"This tenant has no '{IdentityOptions.EmailProvider}' identity provider.");
            }
            else
            {
                Take(emailProvider, email);
            }
        }

        if (e.Data is { } data)
        {
            foreach (var provider in providers.Providers.Where(p => p.DataMember is not null))
            {
                if (data[provider.DataMember!] is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id)
                    && CheckIdentifier(provider.Kind.Name, id, providers, $"data.{provider.DataMember}", add) is not null)
                {
                    Take(provider, id);
                }
            }
        }

        return identities;
    }

    private static IdentityProvider? CheckIdentifier(string? name, string? id, IdentityProviderSet providers, string field, Action<string, string> add)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            add($"{field}.provider", "Required.");
            return null;
        }

        if (!providers.TryGetProvider(name, out var provider))
        {
            var known = providers.Providers.Count == 0 ? "none is configured" : $"expected {string.Join(", ", providers.Providers.Select(p => p.Kind.Name))}";
            add($"{field}.provider", $"Unknown identity provider '{Shorten(name)}'; {known}.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            add($"{field}.id", "Required.");
            return null;
        }

        if (id.Length > MaxGuestRefLength)
        {
            add($"{field}.id", $"At most {MaxGuestRefLength} characters.");
            return null;
        }

        if (provider.Hash == IdentityHash.None && GuestReference.ContainsEmail(id))
        {
            add($"{field}.id", $"Must not be an email address: '{provider.Kind}' is not a hashed provider.");
            return null;
        }

        return provider;
    }

    // The kind is echoed in the error; a long one is cut so the response stays small.
    private static string Shorten(string value) => value.Length <= 64 ? value : value[..64] + "...";
}
