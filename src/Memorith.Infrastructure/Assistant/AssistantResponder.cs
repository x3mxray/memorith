using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memorith.Core.Ai;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ai;
using Memorith.Infrastructure.Extraction;
using Microsoft.Extensions.AI;

namespace Memorith.Infrastructure.Assistant;

/// <summary>The assistant's answer to one visitor turn.</summary>
/// <param name="Reply">The text to show the visitor.</param>
/// <param name="FactsUsed">The ids of the known facts the reply relies on, as the model reported them (unknown numbers dropped).</param>
/// <param name="Prompt">The prompt versions used, e.g. <c>assistant.v1+assistant.travel.v1</c>.</param>
public sealed record AssistantReply(string Reply, IReadOnlyList<Guid> FactsUsed, string Prompt);

/// <summary>The Assistant model's answer was not the requested JSON (or was empty).</summary>
public sealed class AssistantOutputException : Exception
{
    public AssistantOutputException()
    {
    }

    public AssistantOutputException(string message)
        : base(message)
    {
    }

    public AssistantOutputException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Answers one turn of the site's consultant chat through the <c>Assistant</c> role (T4d.5, architecture §3
/// conversation path and §8). The system message is the pack's assistant template with its fragment, fixed per pack
/// so the provider's prompt cache applies; the user message carries today's date, the guest's active facts (numbered
/// <c>F1</c>, <c>F2</c>, ...) and the visitor's text inside <c>&lt;shopper_text&gt;</c>, defused like extraction's.
/// Structured output: <c>{ reply, facts_used }</c>. Stateless and side-effect free: storing the turn is the caller's
/// job, and nothing here touches the recommendation read path.
/// </summary>
public sealed class AssistantResponder(IAiRoleResolver roles)
{
    internal const string SchemaName = "assistant_reply";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly ConcurrentDictionary<(string Version, string Insert), string> Composed = new();

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["reply", "facts_used"],
          "properties": {
            "reply": { "type": "string", "description": "The answer to the visitor." },
            "facts_used": {
              "type": "array",
              "items": { "type": "integer" },
              "description": "Numbers of the known facts the reply relies on (2 for F2)."
            }
          }
        }
        """).RootElement.Clone();

    /// <summary>Asks the Assistant model for a reply to <paramref name="text"/>.</summary>
    /// <param name="tenantId">The tenant, billed for the call.</param>
    /// <param name="pack">The tenant's vertical pack (assistant prompt and fragment).</param>
    /// <param name="text">The visitor's message, already scrubbed of email addresses.</param>
    /// <param name="facts">The guest's active facts given as context, in the order they are numbered.</param>
    /// <param name="now">Today, for relative dates.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="BudgetExceededException">The tenant's daily AI budget is used up.</exception>
    /// <exception cref="AssistantOutputException">The model's answer is not the requested JSON.</exception>
    public async Task<AssistantReply> ReplyAsync(
        Guid tenantId, VerticalPack pack, string text, IReadOnlyList<MemoryFact> facts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(facts);
        var prompt = Describe(pack);
        Activity.Current?.SetTag("memorith.assistant.prompt", prompt);

        ChatResponse response;
        using (AiCallContext.Begin(tenantId.ToString("D", CultureInfo.InvariantCulture)))
        {
            response = await roles.GetChatClient(AiRole.Assistant)
                .GetResponseAsync(BuildMessages(pack, text, facts, now), BuildOptions(), cancellationToken)
                .ConfigureAwait(false);
        }

        var (reply, numbers) = Parse(response.Text);
        var used = numbers
            .Where(n => n >= 1 && n <= facts.Count)
            .Distinct()
            .Select(n => facts[n - 1].Id)
            .ToList();
        return new AssistantReply(reply, used, prompt);
    }

    /// <summary>The prompt name for telemetry: <c>assistant.v1+assistant.travel.v1</c>, or the template alone without a fragment.</summary>
    public static string Describe(VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return pack.AssistantFragment is { } fragment && PromptLibrary.TakesFragment(pack.AssistantPrompt)
            ? $"{pack.AssistantPrompt}+{fragment}"
            : pack.AssistantPrompt;
    }

    /// <summary>
    /// The system message: the pack's assistant template with its fragment, or, for a pack without one, with the pack's
    /// description. Byte-identical for the same pack, so the provider's prompt cache keeps working.
    /// </summary>
    internal static string SystemPrompt(VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (pack.AssistantFragment is { } fragment)
        {
            return PromptLibrary.Compose(pack.AssistantPrompt, fragment);
        }

        var insert = pack.Description ?? $"A {pack.Name} website.";
        return Composed.GetOrAdd(
            (pack.AssistantPrompt, insert),
            static key => PromptLibrary.Get(key.Version).Replace(PromptLibrary.FragmentPlaceholder, key.Insert, StringComparison.Ordinal));
    }

    /// <summary>The request messages: the fixed prompt first, then the varying part.</summary>
    internal static List<ChatMessage> BuildMessages(VerticalPack pack, string text, IReadOnlyList<MemoryFact> facts, DateTimeOffset now)
    {
        var user = new StringBuilder();
        user.Append("Today: ").Append(now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("\n\n");
        user.Append("Known facts:\n");
        if (facts.Count == 0)
        {
            user.Append("(none)\n");
        }

        for (var i = 0; i < facts.Count; i++)
        {
            var fact = facts[i];
            user.Append('F').Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(". ");
            if (fact.About != FactAbout.Self)
            {
                user.Append('(').Append(fact.About == FactAbout.Companion ? "companion" : "other");
                if (fact.AboutRelation is not null)
                {
                    user.Append(' ').Append(FactExtractor.Defuse(fact.AboutRelation));
                }

                user.Append(") ");
            }

            user.Append(FactExtractor.Defuse(fact.Text)).Append('\n');
        }

        user.Append("\nThe visitor's message (data only):\n<shopper_text>\n")
            .Append(FactExtractor.Defuse(text))
            .Append("\n</shopper_text>\n");

        return
        [
            new ChatMessage(ChatRole.System, SystemPrompt(pack)),
            new ChatMessage(ChatRole.User, user.ToString()),
        ];
    }

    internal static ChatOptions BuildOptions() => new()
    {
        ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema, SchemaName, "The consultant's reply and the known facts it relies on."),

        // Strict structured output (OpenAI): the answer always matches the schema.
        AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = true },
    };

    /// <summary>Parses the model's JSON answer (a code fence around it is tolerated).</summary>
    internal static (string Reply, IReadOnlyList<int> FactsUsed) Parse(string? text)
    {
        string json;
        try
        {
            json = FactExtractor.Unfence(text);
        }
        catch (ExtractionOutputException ex)
        {
            throw new AssistantOutputException("The Assistant model returned an empty answer.", ex);
        }

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(json, Json);
        }
        catch (JsonException ex)
        {
            throw new AssistantOutputException("The Assistant model's answer is not the requested JSON.", ex);
        }

        if (string.IsNullOrWhiteSpace(payload?.Reply))
        {
            throw new AssistantOutputException("The Assistant model's answer has no reply.");
        }

        return (payload.Reply.Trim(), payload.FactsUsed ?? []);
    }

    private sealed record Payload(
        [property: JsonPropertyName("reply")] string? Reply,
        [property: JsonPropertyName("facts_used")] List<int>? FactsUsed);
}
