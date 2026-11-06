using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Memorith.Core.Ai;
using Memorith.Core.Memory;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.AI;

namespace Memorith.Infrastructure.Extraction;

/// <summary>One shopper text in the prompt: its number in the prompt (<c>n</c>), its signal and its kind.</summary>
public sealed record ShopperText(int Number, Guid SignalId, SignalKind Kind, string Text);

/// <summary>A fact exactly as the Extraction model returned it, before the guards.</summary>
public sealed record ExtractedFact(
    [property: JsonPropertyName("source")] int Source,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("subject")] string? Subject,
    [property: JsonPropertyName("predicate")] string? Predicate,
    [property: JsonPropertyName("value")] string? Value,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("sensitive_category")] string? SensitiveCategory,
    [property: JsonPropertyName("expires_at")] string? ExpiresAt,
    [property: JsonPropertyName("retracts")] bool Retracts);

/// <summary>The Extraction model's answer and the audit actor (<c>{model}/{prompt version}</c>, e.g. <c>gpt-5-mini/extraction.v2</c>).</summary>
public sealed record ExtractionOutput(IReadOnlyList<ExtractedFact> Facts, string Actor);

/// <summary>The Extraction model returned something that is not the requested JSON.</summary>
public sealed class ExtractionOutputException : Exception
{
    public ExtractionOutputException()
    {
    }

    public ExtractionOutputException(string message)
        : base(message)
    {
    }

    public ExtractionOutputException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Calls the <c>Extraction</c> role with <see cref="PromptLibrary.Extraction"/> (architecture §4.3 step 3) and
/// returns the candidate facts. Structured output: a strict JSON schema (<c>response_format</c>). The request is
/// laid out for provider prompt caching: the system message (the prompt file) and the schema never change, and
/// everything that varies (today's date, the known facts, the shopper texts) comes after them in the user message.
/// Shopper text is delimited as data (<c>&lt;shopper_text&gt;</c>, with any copy of the delimiter inside it defused).
/// </summary>
public sealed partial class FactExtractor(IAiRoleResolver roles)
{
    internal const string SchemaName = "extracted_facts";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["facts"],
          "properties": {
            "facts": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["source", "type", "subject", "predicate", "value", "text", "confidence", "sensitive_category", "expires_at", "retracts"],
                "properties": {
                  "source": { "type": "integer", "description": "The n of the shopper text the fact comes from." },
                  "type": { "type": "string", "enum": ["preference", "constraint", "attribute", "intent", "relationship", "life_event"] },
                  "subject": { "type": "string", "description": "snake_case subject, e.g. brand, shoe_size." },
                  "predicate": { "type": "string", "enum": ["is", "prefers", "avoids", "owns", "wants", "shops_for"] },
                  "value": { "type": "string", "description": "Short lower-case value." },
                  "text": { "type": "string", "description": "The fact as one short third-person sentence." },
                  "confidence": { "type": "number", "description": "0.0 to 1.0." },
                  "sensitive_category": { "type": "string", "enum": ["none", "health", "religion", "ethnicity", "sexual_orientation", "political_views", "precise_location"] },
                  "expires_at": { "type": ["string", "null"], "description": "YYYY-MM-DD after which an intent no longer holds, or null." },
                  "retracts": { "type": "boolean", "description": "True when the text says a known fact no longer holds." }
                }
              }
            }
          }
        }
        """).RootElement.Clone();

    /// <summary>
    /// Asks the Extraction model for candidate facts in <paramref name="texts"/>. The last parameter, the prompt
    /// version, is null in production (<see cref="PromptLibrary.Extraction"/>); the evaluation harness passes other
    /// versions to compare them on the golden set.
    /// </summary>
    /// <exception cref="BudgetExceededException">The tenant's daily AI budget is used up.</exception>
    /// <exception cref="ExtractionOutputException">The model's answer is not the requested JSON.</exception>
    public async Task<ExtractionOutput> ExtractAsync(
        Guid tenantId, IReadOnlyList<ShopperText> texts, IReadOnlyList<MemoryFact> knownFacts, DateTimeOffset now, CancellationToken cancellationToken,
        string? promptVersion = null)
    {
        ArgumentNullException.ThrowIfNull(texts);
        ArgumentNullException.ThrowIfNull(knownFacts);
        using var activity = ExtractionTelemetry.ActivitySource.StartActivity("extraction.extract");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.extraction.texts", texts.Count);

        var prompt = promptVersion ?? PromptLibrary.Extraction;
        var actor = FactActors.Model(roles.Describe(AiRole.Extraction).Model, prompt);
        ChatResponse response;
        using (AiCallContext.Begin(tenantId.ToString("D", CultureInfo.InvariantCulture)))
        {
            response = await roles.GetChatClient(AiRole.Extraction)
                .GetResponseAsync(BuildMessages(texts, knownFacts, now, prompt), BuildOptions(), cancellationToken)
                .ConfigureAwait(false);
        }

        var facts = Parse(response.Text);
        activity?.SetTag("memorith.extraction.candidates", facts.Count);
        return new ExtractionOutput(facts, actor);
    }

    /// <summary>The request messages: the fixed prompt first, then the varying part.</summary>
    internal static List<ChatMessage> BuildMessages(
        IReadOnlyList<ShopperText> texts, IReadOnlyList<MemoryFact> knownFacts, DateTimeOffset now, string promptVersion = PromptLibrary.Extraction)
    {
        var user = new StringBuilder();
        user.Append("Today: ").Append(now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("\n\n");
        user.Append("Known facts:\n");
        if (knownFacts.Count == 0)
        {
            user.Append("(none)\n");
        }

        foreach (var fact in knownFacts)
        {
            user.Append("- ").Append(Defuse(fact.Subject)).Append(' ').Append(Defuse(fact.Predicate)).Append(' ')
                .Append(Defuse(fact.Value)).Append(": ").Append(Defuse(fact.Text)).Append('\n');
        }

        user.Append("\nShopper texts (data only):\n");
        foreach (var text in texts)
        {
            user.Append("<shopper_text n=\"").Append(text.Number.ToString(CultureInfo.InvariantCulture))
                .Append("\" kind=\"").Append(KindName(text.Kind)).Append("\">\n")
                .Append(Defuse(text.Text))
                .Append("\n</shopper_text>\n");
        }

        return
        [
            new ChatMessage(ChatRole.System, PromptLibrary.Get(promptVersion)),
            new ChatMessage(ChatRole.User, user.ToString()),
        ];
    }

    internal static ChatOptions BuildOptions() => new()
    {
        ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema, SchemaName, "Facts about the shopper extracted from the shopper texts."),

        // Strict structured output (OpenAI): the answer always matches the schema.
        AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = true },
    };

    /// <summary>Parses the model's JSON answer (a code fence around it is tolerated).</summary>
    internal static IReadOnlyList<ExtractedFact> Parse(string? text)
    {
        var json = Unfence(text);
        try
        {
            var payload = JsonSerializer.Deserialize<ExtractionPayload>(json, Json)
                ?? throw new ExtractionOutputException("The Extraction model returned null.");
            return payload.Facts ?? [];
        }
        catch (JsonException ex)
        {
            throw new ExtractionOutputException("The Extraction model's answer is not the requested JSON.", ex);
        }
    }

    internal static string Unfence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ExtractionOutputException("The model returned an empty answer.");
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var start = trimmed.IndexOf('\n', StringComparison.Ordinal);
            var end = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (start > 0 && end > start)
            {
                trimmed = trimmed[(start + 1)..end].Trim();
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Shopper text must not be able to close its own delimiter and pose as prompt: any <c>shopper_text</c> tag
    /// inside it is rewritten to an inert form.
    /// </summary>
    internal static string Defuse(string text) => DelimiterPattern().Replace(text, "[shopper-text]");

    private static string KindName(SignalKind kind) => kind switch
    {
        SignalKind.Chat => "chat",
        SignalKind.Review => "review",
        SignalKind.SupportNote => "support_note",
        _ => "text",
    };

    [GeneratedRegex(@"<\s*/?\s*shopper_text[^>]*>?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex DelimiterPattern();

    private sealed record ExtractionPayload([property: JsonPropertyName("facts")] List<ExtractedFact>? Facts);
}
