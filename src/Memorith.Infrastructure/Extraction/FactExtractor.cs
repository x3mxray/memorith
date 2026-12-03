using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Memorith.Core.Ai;
using Memorith.Core.Memory;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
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
    [property: JsonPropertyName("retracts")] bool Retracts)
{
    /// <summary>Who the fact is about: <c>self</c>, <c>companion</c> or <c>other</c> (from <c>extraction.v3</c>; null before).</summary>
    [JsonPropertyName("about")]
    public string? About { get; init; }

    /// <summary>The relation of that person (<c>partner</c>, <c>child</c>); null for the guest.</summary>
    [JsonPropertyName("about_relation")]
    public string? AboutRelation { get; init; }
}

/// <summary>
/// The Extraction model's answer and the audit actor (<c>{model}/{prompt}</c>, e.g. <c>gpt-5-mini/extraction.v3+travel.v1</c>,
/// or <c>gpt-5-mini/extraction.v2</c> for a template without a pack fragment).
/// </summary>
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
/// Calls the <c>Extraction</c> role with the tenant's vertical pack prompt (architecture §4.3 step 3,
/// <see cref="VerticalPack.ExtractionPrompt"/> with the pack's fragment from <c>extraction.v3</c>) and returns the
/// candidate facts. Structured output: a strict JSON schema (<c>response_format</c>); from <c>extraction.v3</c> its
/// predicate enum is the pack's extractable predicates and it asks who each fact is about. The request is laid out
/// for provider prompt caching: the system message (template + fragment) and the schema are fixed per pack, and
/// everything that varies (today's date, the known facts, the shopper texts) comes after them in the user message.
/// Shopper text is delimited as data (<c>&lt;shopper_text&gt;</c>, with any copy of the delimiter inside it defused).
/// </summary>
public sealed partial class FactExtractor(IAiRoleResolver roles)
{
    internal const string SchemaName = "extracted_facts";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly ConcurrentDictionary<string, JsonElement> PackSchemas = new(StringComparer.Ordinal);

    /// <summary>The fixed schema of the retail-only prompts (<c>extraction.v1</c>, <c>extraction.v2</c>).</summary>
    private static readonly JsonElement LegacySchema = JsonDocument.Parse("""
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
    /// Asks the Extraction model for candidate facts in <paramref name="texts"/>, with <paramref name="pack"/>'s
    /// prompt. The last parameter, the prompt version, is null in production (<see cref="VerticalPack.ExtractionPrompt"/>);
    /// the evaluation harness passes other versions to compare them on the golden set.
    /// </summary>
    /// <exception cref="BudgetExceededException">The tenant's daily AI budget is used up.</exception>
    /// <exception cref="ExtractionOutputException">The model's answer is not the requested JSON.</exception>
    public async Task<ExtractionOutput> ExtractAsync(
        Guid tenantId,
        VerticalPack pack,
        IReadOnlyList<ShopperText> texts,
        IReadOnlyList<MemoryFact> knownFacts,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        string? promptVersion = null)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(texts);
        ArgumentNullException.ThrowIfNull(knownFacts);
        using var activity = ExtractionTelemetry.ActivitySource.StartActivity("extraction.extract");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.extraction.texts", texts.Count);

        var prompt = promptVersion ?? pack.ExtractionPrompt;
        var described = PromptLibrary.Describe(prompt, pack.PromptFragment);
        activity?.SetTag("memorith.extraction.prompt", described);
        var actor = FactActors.Model(roles.Describe(AiRole.Extraction).Model, described);
        ChatResponse response;
        using (AiCallContext.Begin(tenantId.ToString("D", CultureInfo.InvariantCulture)))
        {
            response = await roles.GetChatClient(AiRole.Extraction)
                .GetResponseAsync(BuildMessages(texts, knownFacts, now, prompt, pack), BuildOptions(prompt, pack), cancellationToken)
                .ConfigureAwait(false);
        }

        var facts = Parse(response.Text);
        activity?.SetTag("memorith.extraction.candidates", facts.Count);
        return new ExtractionOutput(facts, actor);
    }

    /// <summary>The request messages: the fixed prompt first, then the varying part.</summary>
    internal static List<ChatMessage> BuildMessages(
        IReadOnlyList<ShopperText> texts, IReadOnlyList<MemoryFact> knownFacts, DateTimeOffset now, string promptVersion, VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var withAbout = PromptLibrary.TakesFragment(promptVersion);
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
                .Append(Defuse(fact.Value));
            if (withAbout && fact.About != FactAbout.Self)
            {
                // Who it is about, so a change or retraction can name the same person ("about companion husband").
                // The guest's own facts stay unannotated: the template says an unannotated fact is about the visitor.
                user.Append(" (about ").Append(AboutName(fact.About));
                if (fact.AboutRelation is not null)
                {
                    user.Append(' ').Append(Defuse(fact.AboutRelation));
                }

                user.Append(')');
            }

            user.Append(": ").Append(Defuse(fact.Text)).Append('\n');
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
            new ChatMessage(ChatRole.System, PromptLibrary.Compose(promptVersion, pack.PromptFragment)),
            new ChatMessage(ChatRole.User, user.ToString()),
        ];
    }

    internal static ChatOptions BuildOptions(string promptVersion, VerticalPack pack) => new()
    {
        ResponseFormat = ChatResponseFormat.ForJsonSchema(SchemaFor(promptVersion, pack), SchemaName, "Facts about the visitor extracted from the visitor's texts."),

        // Strict structured output (OpenAI): the answer always matches the schema.
        AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = true },
    };

    /// <summary>
    /// The response schema: the fixed retail schema for templates without a pack fragment, otherwise the v3 schema
    /// with the pack's extractable predicates (sorted, so the schema is byte-identical on every start) and the
    /// <c>about</c> / <c>about_relation</c> fields.
    /// </summary>
    internal static JsonElement SchemaFor(string promptVersion, VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (!PromptLibrary.TakesFragment(promptVersion))
        {
            return LegacySchema;
        }

        var predicates = pack.Predicates.Extractable;
        return PackSchemas.GetOrAdd(string.Join(',', predicates), static (_, list) => BuildSchema(list), predicates);
    }

    private static JsonElement BuildSchema(IReadOnlyList<string> predicates)
    {
        var schema = JsonNode.Parse(LegacySchema.GetRawText())!.AsObject();
        var item = schema["properties"]!["facts"]!["items"]!.AsObject();
        var properties = item["properties"]!.AsObject();
        properties["subject"]!["description"] = "snake_case subject naming the dimension, not the value.";
        properties["predicate"]!["enum"] = new JsonArray([.. predicates.Select(p => (JsonNode?)JsonValue.Create(p))]);
        properties["text"]!["description"] = "The fact as one short third-person sentence.";
        properties["about"] = new JsonObject
        {
            ["type"] = "string",
            ["enum"] = new JsonArray("self", "companion", "other"),
            ["description"] = "Who the fact is about: the visitor, a companion, or another person.",
        };
        properties["about_relation"] = new JsonObject
        {
            ["type"] = new JsonArray("string", "null"),
            ["description"] = "Who that person is to the visitor (partner, child, ...); null for self.",
        };
        var required = item["required"]!.AsArray();
        required.Add("about");
        required.Add("about_relation");
        return JsonDocument.Parse(schema.ToJsonString()).RootElement.Clone();
    }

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

    private static string AboutName(FactAbout about) => about switch
    {
        FactAbout.Companion => "companion",
        FactAbout.Other => "other",
        _ => "self",
    };

    private static string KindName(SignalKind kind) => kind switch
    {
        SignalKind.Chat => "chat",
        SignalKind.Review => "review",
        SignalKind.SupportNote => "support_note",
        _ => "text",
    };

    [GeneratedRegex(@"<\s*/?\s*shopper_text[^>]*>?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DelimiterPattern();

    private sealed record ExtractionPayload([property: JsonPropertyName("facts")] List<ExtractedFact>? Facts);
}
