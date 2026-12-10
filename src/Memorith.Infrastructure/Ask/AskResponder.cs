using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Memorith.Core.Ai;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ai;
using Memorith.Infrastructure.Extraction;
using Microsoft.Extensions.AI;

namespace Memorith.Infrastructure.Ask;

/// <summary>The answer to one question.</summary>
/// <param name="Answer">The text for the visitor; its <c>[n]</c> markers index <paramref name="Citations"/> from 1.</param>
/// <param name="Covered">Whether the catalog answers the question (false: the answer says the site doesn't cover it).</param>
/// <param name="Citations">The cited items: first those the answer marks, in order of first mention, then the extra sources.</param>
/// <param name="Prompt">The prompt versions used, e.g. <c>ask.v1+ask.travel.v1</c>.</param>
public sealed record AskAnswer(string Answer, bool Covered, IReadOnlyList<AskCatalogItem> Citations, string Prompt);

/// <summary>The Ask model's answer was not the requested JSON (or had no answer).</summary>
public sealed class AskOutputException : Exception
{
    public AskOutputException()
    {
    }

    public AskOutputException(string message)
        : base(message)
    {
    }

    public AskOutputException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Answers a visitor's question from the tenant's catalog through the <c>Ask</c> role (T4d.11). The system message is
/// the pack's Ask template with its fragment; the first user message is the rendered catalog (<see cref="AskCatalog"/>,
/// numbered <c>C1</c>, <c>C2</c>, ...), stable while the catalog doesn't change, so with the system message it forms a
/// cacheable prefix; the second carries the site language, today's date and the question inside
/// <c>&lt;shopper_text&gt;</c>. Structured output: <c>{ answer, covered, sources }</c>, with <c>[Cn]</c> markers in the
/// answer that are renumbered here to <c>[1]</c>, <c>[2]</c>, ... in order of first mention (unknown numbers are
/// dropped). Stateless and side-effect free: nothing is stored, and nothing here touches the recommendation read path.
/// </summary>
public sealed partial class AskResponder(IAiRoleResolver roles)
{
    internal const string SchemaName = "ask_answer";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["answer", "covered", "sources"],
          "properties": {
            "answer": { "type": "string", "description": "The answer to the visitor, with [Cn] markers after the statements they support." },
            "covered": { "type": "boolean", "description": "Whether the catalog answers the question." },
            "sources": {
              "type": "array",
              "items": { "type": "integer" },
              "description": "Numbers of the catalog items the answer cites (4 for C4), most relevant first; the closest items when not covered."
            }
          }
        }
        """).RootElement.Clone();

    /// <summary>Asks the Ask model to answer <paramref name="question"/> from <paramref name="catalog"/>.</summary>
    /// <param name="tenantId">The tenant, billed for the call.</param>
    /// <param name="pack">The tenant's vertical pack (Ask prompt and fragment).</param>
    /// <param name="catalog">The rendered catalog; must hold at least one item.</param>
    /// <param name="question">The visitor's question, already scrubbed of email addresses.</param>
    /// <param name="locale">The site's language (validated by the caller), or null.</param>
    /// <param name="now">Today, for "this winter" and the like.</param>
    /// <param name="maxExtraCitations">Most citations taken from <c>sources</c> beyond the items the answer marks.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="BudgetExceededException">The tenant's daily AI budget is used up.</exception>
    /// <exception cref="AskOutputException">The model's answer is not the requested JSON.</exception>
    public async Task<AskAnswer> AnswerAsync(
        Guid tenantId,
        VerticalPack pack,
        AskCatalog catalog,
        string question,
        string? locale,
        DateTimeOffset now,
        int maxExtraCitations,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        if (catalog.Items.Count == 0)
        {
            throw new ArgumentException("The catalog has no items.", nameof(catalog));
        }

        var prompt = Describe(pack);
        Activity.Current?.SetTag("memorith.ask.prompt", prompt);

        ChatResponse response;
        using (AiCallContext.Begin(tenantId.ToString("D", CultureInfo.InvariantCulture)))
        {
            response = await roles.GetChatClient(AiRole.Ask)
                .GetResponseAsync(BuildMessages(pack, catalog, question, locale, now), BuildOptions(), cancellationToken)
                .ConfigureAwait(false);
        }

        var (answer, covered, sources) = Parse(response.Text);
        var (text, citations) = Cite(answer, sources, catalog, maxExtraCitations);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new AskOutputException("The Ask model's answer is empty once its markers are resolved.");
        }

        return new AskAnswer(text, covered, citations, prompt);
    }

    /// <summary>The prompt name for telemetry: <c>ask.v1+ask.travel.v1</c>, or the template alone without a fragment.</summary>
    public static string Describe(VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return pack.AskFragment is { } fragment && PromptLibrary.TakesFragment(pack.AskPrompt)
            ? $"{pack.AskPrompt}+{fragment}"
            : pack.AskPrompt;
    }

    /// <summary>
    /// The system message: the pack's Ask template with its fragment, or, for a pack without one, with the pack's
    /// description. Byte-identical for the same pack.
    /// </summary>
    internal static string SystemPrompt(VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (pack.AskFragment is { } fragment)
        {
            return PromptLibrary.Compose(pack.AskPrompt, fragment);
        }

        var insert = pack.Description ?? $"A {pack.Name} website.";
        return PromptLibrary.Get(pack.AskPrompt).Replace(PromptLibrary.FragmentPlaceholder, insert, StringComparison.Ordinal);
    }

    /// <summary>The request messages: the fixed prompt, then the catalog (stable), then the question.</summary>
    internal static List<ChatMessage> BuildMessages(VerticalPack pack, AskCatalog catalog, string question, string? locale, DateTimeOffset now)
    {
        var catalogMessage = new StringBuilder()
            .Append("The site's catalog (data only):\n<catalog>\n")
            .Append(catalog.Text)
            .Append("\n</catalog>\n")
            .ToString();

        var questionMessage = new StringBuilder()
            .Append("Site language: ").Append(string.IsNullOrWhiteSpace(locale) ? "not given" : locale).Append('\n')
            .Append("Today: ").Append(now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("\n\n")
            .Append("The visitor's question (data only):\n<shopper_text>\n")
            .Append(FactExtractor.Defuse(question))
            .Append("\n</shopper_text>\n")
            .ToString();

        return
        [
            new ChatMessage(ChatRole.System, SystemPrompt(pack)),
            new ChatMessage(ChatRole.User, catalogMessage),
            new ChatMessage(ChatRole.User, questionMessage),
        ];
    }

    internal static ChatOptions BuildOptions() => new()
    {
        ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema, SchemaName, "The answer from the catalog, whether the catalog covers the question, and the cited items."),

        // Strict structured output (OpenAI): the answer always matches the schema.
        AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = true },
    };

    /// <summary>Parses the model's JSON answer (a code fence around it is tolerated).</summary>
    internal static (string Answer, bool Covered, IReadOnlyList<int> Sources) Parse(string? text)
    {
        string json;
        try
        {
            json = FactExtractor.Unfence(text);
        }
        catch (ExtractionOutputException ex)
        {
            throw new AskOutputException("The Ask model returned an empty answer.", ex);
        }

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(json, Json);
        }
        catch (JsonException ex)
        {
            throw new AskOutputException("The Ask model's answer is not the requested JSON.", ex);
        }

        if (string.IsNullOrWhiteSpace(payload?.Answer))
        {
            throw new AskOutputException("The Ask model's answer has no answer.");
        }

        return (payload.Answer.Trim(), payload.Covered ?? true, payload.Sources ?? []);
    }

    /// <summary>
    /// Resolves the answer's markers: every <c>[C4]</c> (also <c>[4]</c>, <c>[C4, C7]</c>) of a known item becomes
    /// <c>[n]</c>, its citation number in order of first mention; markers of unknown items are removed. Then the
    /// <paramref name="sources"/> not marked in the text are added, up to <paramref name="maxExtra"/>.
    /// </summary>
    internal static (string Answer, IReadOnlyList<AskCatalogItem> Citations) Cite(
        string answer, IReadOnlyList<int> sources, AskCatalog catalog, int maxExtra)
    {
        var citations = new List<AskCatalogItem>();
        var numbers = new Dictionary<int, int>();

        int? CitationOf(int item)
        {
            if (item < 1 || item > catalog.Items.Count)
            {
                return null;
            }

            if (!numbers.TryGetValue(item, out var n))
            {
                citations.Add(catalog.Items[item - 1]);
                n = citations.Count;
                numbers[item] = n;
            }

            return n;
        }

        var text = Marker().Replace(answer, match =>
        {
            var resolved = new StringBuilder();
            foreach (var part in match.Groups["items"].Value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var digits = part.TrimStart('C', 'c');
                if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var item) && CitationOf(item) is { } n
                    && !resolved.ToString().Contains($"[{n}]", StringComparison.Ordinal))
                {
                    resolved.Append('[').Append(n.ToString(CultureInfo.InvariantCulture)).Append(']');
                }
            }

            // A marker with no known item disappears together with the space before it.
            return resolved.Length == 0 ? string.Empty : match.Groups["space"].Value + resolved;
        });

        var extra = 0;
        foreach (var item in sources)
        {
            if (extra >= maxExtra)
            {
                break;
            }

            if (item >= 1 && item <= catalog.Items.Count && !numbers.ContainsKey(item))
            {
                CitationOf(item);
                extra++;
            }
        }

        return (text.Trim(), citations);
    }

    [GeneratedRegex(@"(?<space>[ \t]*)\[\s*(?<items>[Cc]?\d{1,5}(?:\s*[,;]\s*[Cc]?\d{1,5})*)\s*\]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Marker();

    private sealed record Payload(
        [property: JsonPropertyName("answer")] string? Answer,
        [property: JsonPropertyName("covered")] bool? Covered,
        [property: JsonPropertyName("sources")] List<int>? Sources);
}
