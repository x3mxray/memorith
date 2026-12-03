using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Memorith.Api.Events;
using Memorith.Core.Memory;

namespace Memorith.Api.Assistant;

/// <summary>The <c>Assistant</c> configuration section (the conversation path, T4d.5).</summary>
public sealed class AssistantOptions
{
    public const string SectionName = "Assistant";

    /// <summary>
    /// What the visitor sees when no model answer is available (budget used up, provider down, unusable answer).
    /// The visitor's message is stored anyway.
    /// </summary>
    public string FallbackReply { get; set; } = "Sorry, I can't answer right now. Please try again in a moment.";

    /// <summary>Most active facts given to the model as context, newest first.</summary>
    public int MaxFacts { get; set; } = 50;

    /// <summary>Longest visitor message, in characters.</summary>
    public int MaxTextLength { get; set; } = 2000;
}

/// <summary>The body of <c>POST /v1/assistant/{guestRef}/turns</c>: one message the visitor typed in the site's chat.</summary>
public sealed record AssistantTurnRequest
{
    /// <summary>
    /// Caller-chosen id of this turn, unique per tenant (at most <see cref="AssistantEndpoints.MaxTurnIdLength"/> characters).
    /// A repeat stores nothing and calls no model.
    /// </summary>
    public string? TurnId { get; init; }

    /// <summary>The caller's chat or browsing session id, if it has one.</summary>
    public string? SessionId { get; init; }

    /// <summary>The visitor's message. Email addresses in it are redacted before it is stored or sent to a model.</summary>
    public string? Text { get; init; }

    /// <summary>Consent state from the caller's consent platform; without personalization consent nothing is stored or answered.</summary>
    public EventConsent? Consent { get; init; }
}

/// <summary>What happened to a turn.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AssistantTurnOutcome>))]
public enum AssistantTurnOutcome
{
    /// <summary>The message was stored and the model answered.</summary>
    [JsonStringEnumMemberName("answered")]
    Answered,

    /// <summary>The message was stored, but no model answer was available; <c>reply</c> is the fixed fallback text.</summary>
    [JsonStringEnumMemberName("fallback")]
    Fallback,

    /// <summary>A repeated <c>turnId</c>: nothing was stored and no model was called; <c>reply</c> is null.</summary>
    [JsonStringEnumMemberName("duplicate")]
    Duplicate,

    /// <summary>Nothing was stored and no model was called (<c>reason</c>: <c>no_consent</c> or <c>guest_erased</c>); <c>reply</c> is null.</summary>
    [JsonStringEnumMemberName("dropped")]
    Dropped,
}

/// <summary>A fact the reply relies on.</summary>
public sealed record AssistantFactUsed(Guid Id, FactType Type, string Subject, string Predicate, JsonNode? Value, string Text)
{
    internal static AssistantFactUsed From(MemoryFact fact) =>
        new(fact.Id, fact.Type, fact.Subject, fact.Predicate, JsonNode.Parse(fact.Value), fact.Text);
}

/// <summary>The 200 response of <c>POST /v1/assistant/{guestRef}/turns</c>.</summary>
/// <param name="TurnId">The request's turn id.</param>
/// <param name="Outcome">What happened to the turn.</param>
/// <param name="Reason">Why there is no model answer: <c>no_consent</c>, <c>guest_erased</c> (dropped), <c>budget_exceeded</c>, <c>ai_unavailable</c>, <c>invalid_output</c> (fallback).</param>
/// <param name="Reply">The text for the visitor; null for a duplicate or dropped turn.</param>
/// <param name="FactsUsed">The guest's facts the reply relies on (empty unless answered).</param>
public sealed record AssistantTurnResponse(
    string TurnId,
    AssistantTurnOutcome Outcome,
    string? Reason,
    string? Reply,
    IReadOnlyList<AssistantFactUsed> FactsUsed);
