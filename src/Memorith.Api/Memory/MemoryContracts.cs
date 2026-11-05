using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Memorith.Api.Events;
using Memorith.Core.Memory;

namespace Memorith.Api.Memory;

/// <summary>One fact as the Memory API returns it. The internal guest id is never part of it.</summary>
/// <param name="Id">The fact id (used by <c>DELETE /v1/guests/{guestRef}/facts/{factId}</c>).</param>
/// <param name="Type">What kind of statement it is.</param>
/// <param name="Subject">What it is about, e.g. <c>shoe_size</c>.</param>
/// <param name="Predicate">The relation, e.g. <c>is</c>.</param>
/// <param name="Value">The structured value (any JSON), e.g. <c>{"eu":43}</c>; null once erased.</param>
/// <param name="Text">The fact in natural language; empty once erased.</param>
/// <param name="Confidence">0.0–1.0.</param>
/// <param name="Source">How it was produced: extraction, behaviour or explicit.</param>
/// <param name="Status">Where it is in its lifecycle; only active facts are served.</param>
/// <param name="ValidFrom">From when it holds.</param>
/// <param name="ValidTo">Until when it held (null while active).</param>
/// <param name="ExpiresAt">When it stops holding by itself (intents).</param>
/// <param name="SupersededBy">The fact that replaced it.</param>
/// <param name="CreatedAt">When it was stored.</param>
/// <param name="UpdatedAt">When it last changed.</param>
public sealed record FactResponse(
    Guid Id,
    FactType Type,
    string Subject,
    string Predicate,
    JsonNode? Value,
    string Text,
    double Confidence,
    FactSource Source,
    FactStatus Status,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    DateTimeOffset? ExpiresAt,
    Guid? SupersededBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    internal static FactResponse From(MemoryFact fact) => new(
        fact.Id,
        fact.Type,
        fact.Subject,
        fact.Predicate,
        JsonNode.Parse(fact.Value),
        fact.Text,
        fact.Confidence,
        fact.Source,
        fact.Status,
        fact.ValidFrom,
        fact.ValidTo,
        fact.ExpiresAt,
        fact.SupersededBy,
        fact.CreatedAt,
        fact.UpdatedAt);
}

/// <summary>A page of a guest's facts, newest first.</summary>
/// <param name="Items">The facts on this page.</param>
/// <param name="NextOffset">The <c>offset</c> of the next page, or null on the last page.</param>
public sealed record FactListResponse(IReadOnlyList<FactResponse> Items, int? NextOffset);

/// <summary>The body of <c>POST /v1/guests/{guestRef}/facts</c>: a fact the shopper stated ("remember my size is 43").</summary>
public sealed record AddFactRequest
{
    public FactType? Type { get; init; }

    /// <summary>What the fact is about, e.g. <c>shoe_size</c> (at most 128 characters).</summary>
    public string? Subject { get; init; }

    /// <summary>The relation, e.g. <c>is</c>, <c>prefers</c>, <c>avoids</c> (at most 64 characters).</summary>
    public string? Predicate { get; init; }

    /// <summary>The structured value. Email addresses in it are redacted.</summary>
    [Description("The structured value as any JSON value, e.g. {\"eu\":43} or \"Nike\".")]
    public JsonNode? Value { get; init; }

    /// <summary>The fact in natural language (at most 1024 characters); it is embedded for semantic search. Email addresses are redacted.</summary>
    public string? Text { get; init; }

    /// <summary>0.0–1.0; default 1.0 (the shopper said so).</summary>
    public double? Confidence { get; init; }

    /// <summary>When the fact stops holding by itself (for intents); must be in the future.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Consent state from the caller's consent platform; a fact is stored only with personalization consent.</summary>
    public EventConsent? Consent { get; init; }
}

/// <summary>The body of <c>POST /v1/guests/{guestRef}/search</c>.</summary>
public sealed record SearchFactsRequest
{
    /// <summary>What to look for, in natural language (at most 1024 characters).</summary>
    public string? Query { get; init; }

    /// <summary>Most hits to return, 1–50; default 10.</summary>
    public int? Limit { get; init; }

    /// <summary>Lowest cosine similarity to return, 0.0–1.0; default: no threshold.</summary>
    public double? MinScore { get; init; }
}

/// <summary>A search hit: an active fact and its cosine similarity to the query.</summary>
public sealed record FactSearchHitResponse(FactResponse Fact, double Score);

/// <summary>Hits by descending similarity.</summary>
public sealed record SearchFactsResponse(IReadOnlyList<FactSearchHitResponse> Items);

internal static class MemoryJson
{
    /// <summary>Lower snake case for the fact enums (<c>life_event</c>, <c>superseded</c>), as stored.</summary>
    public static void AddFactEnumConverters(JsonSerializerOptions options)
    {
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter<FactType>(JsonNamingPolicy.SnakeCaseLower));
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter<FactSource>(JsonNamingPolicy.SnakeCaseLower));
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter<FactStatus>(JsonNamingPolicy.SnakeCaseLower));
    }
}
