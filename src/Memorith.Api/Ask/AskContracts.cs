using System.Text.Json.Serialization;
using Memorith.Api.Events;

namespace Memorith.Api.Ask;

/// <summary>The body of <c>POST /v1/ask</c>: one question a visitor asks about what the site offers.</summary>
public sealed record AskRequest
{
    /// <summary>The question. Email addresses in it are redacted before it is sent to a model or stored.</summary>
    public string? Q { get; init; }

    /// <summary>The site's language (e.g. <c>en</c>, <c>en-GB</c>); the answer follows the question's language first.</summary>
    public string? Locale { get; init; }

    /// <summary>
    /// The visitor, optional. Only with a guest and personalization consent is the question also stored as a CHAT
    /// signal, so it feeds the visitor's memory; the answer is the same either way.
    /// </summary>
    public string? GuestRef { get; init; }

    /// <summary>The kind of <see cref="GuestRef"/>: <c>browser_id</c> (default), <c>cdp_guest_ref</c> or one of the tenant's identity providers.</summary>
    public string? GuestRefKind { get; init; }

    /// <summary>
    /// Caller-chosen id of this question, unique per tenant, so a retried request stores the question once. Used only
    /// when the question is stored; a new id is made when it is missing.
    /// </summary>
    public string? QuestionId { get; init; }

    /// <summary>The caller's browsing session id, if it has one (stored with the question).</summary>
    public string? SessionId { get; init; }

    /// <summary>Consent state from the caller's consent platform; without personalization consent the question is not stored.</summary>
    public EventConsent? Consent { get; init; }
}

/// <summary>What happened to a question.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AskOutcome>))]
public enum AskOutcome
{
    /// <summary>The model answered from the catalog.</summary>
    [JsonStringEnumMemberName("answered")]
    Answered,

    /// <summary>No model answer was available; <c>answer</c> is the fixed fallback text and there are no citations.</summary>
    [JsonStringEnumMemberName("fallback")]
    Fallback,
}

/// <summary>A catalog item the answer cites; <see cref="N"/> is the number of its <c>[n]</c> markers in the answer.</summary>
/// <param name="N">The citation's number, from 1.</param>
/// <param name="ItemId">The item's id in the catalog (for Skywings the Sitecore item id).</param>
/// <param name="Kind">The item kind (<c>destination</c>, <c>hotel</c>), or null.</param>
/// <param name="Title">The item's name; for an item that belongs to another (a hotel option), followed by that item's name in parentheses.</param>
/// <param name="Url">The page to link: the item's own, or for an item that belongs to another, that item's page.</param>
/// <param name="Snippet">A short plain-text excerpt of the item.</param>
public sealed record AskCitation(int N, string ItemId, string? Kind, string Title, string? Url, string Snippet);

/// <summary>The 200 response of <c>POST /v1/ask</c>.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Reason">Why there is no model answer: <c>budget_exceeded</c>, <c>ai_unavailable</c>, <c>invalid_output</c> or <c>no_catalog</c>.</param>
/// <param name="Answer">The text for the visitor; its <c>[n]</c> markers index <paramref name="Citations"/> (1-based).</param>
/// <param name="Covered">Whether the catalog answers the question; false when the answer says the site doesn't cover it (the citations are then the closest items). Null for a fallback.</param>
/// <param name="Citations">The cited items, in citation order.</param>
/// <param name="Stored">Whether the question was stored as a CHAT signal for the guest (needs a guest and consent; false for a repeated question id).</param>
public sealed record AskResponse(
    AskOutcome Outcome,
    string? Reason,
    string Answer,
    bool? Covered,
    IReadOnlyList<AskCitation> Citations,
    bool Stored);
