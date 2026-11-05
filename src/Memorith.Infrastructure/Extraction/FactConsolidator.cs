using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memorith.Core.Ai;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Ai;
using Memorith.Infrastructure.Memory;
using Microsoft.Extensions.AI;

namespace Memorith.Infrastructure.Extraction;

/// <summary>A candidate the rules found ambiguous, numbered for the prompt, with its similar active facts.</summary>
public sealed record AmbiguousCase(int Number, FactCandidate Candidate, IReadOnlyList<MemoryFact> Neighbours);

/// <summary>
/// Calls the <c>Consolidation</c> role with <see cref="PromptLibrary.Consolidation"/> for the candidates the rules
/// could not settle (architecture Â§4.3 step 6): one call per batch, all ambiguous candidates together. Candidates and
/// facts are sent as JSON values, so their text stays data.
/// </summary>
public sealed class FactConsolidator(IAiRoleResolver roles)
{
    internal const string SchemaName = "consolidation_decisions";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["decisions"],
          "properties": {
            "decisions": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["n", "action", "target_id"],
                "properties": {
                  "n": { "type": "integer", "description": "The candidate's n." },
                  "action": { "type": "string", "enum": ["add", "update", "delete", "none"] },
                  "target_id": { "type": ["string", "null"], "description": "Id of the similar fact acted on; null for add." }
                }
              }
            }
          }
        }
        """).RootElement.Clone();

    /// <summary>Decides each case; cases the model leaves out or answers invalidly get no verdict (they are added).</summary>
    /// <exception cref="BudgetExceededException">The tenant's daily AI budget is used up.</exception>
    public async Task<IReadOnlyDictionary<int, ConsolidationVerdict>> DecideAsync(
        Guid tenantId, IReadOnlyList<AmbiguousCase> cases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cases);
        if (cases.Count == 0)
        {
            return new Dictionary<int, ConsolidationVerdict>();
        }

        using var activity = ExtractionTelemetry.ActivitySource.StartActivity("extraction.consolidate");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.extraction.ambiguous", cases.Count);

        var actor = FactActors.Model(roles.Describe(AiRole.Consolidation).Model, PromptLibrary.Consolidation);
        ChatResponse response;
        using (AiCallContext.Begin(tenantId.ToString("D", CultureInfo.InvariantCulture)))
        {
            response = await roles.GetChatClient(AiRole.Consolidation)
                .GetResponseAsync(BuildMessages(cases), BuildOptions(), cancellationToken)
                .ConfigureAwait(false);
        }

        return Parse(response.Text, cases, actor);
    }

    internal static List<ChatMessage> BuildMessages(IReadOnlyList<AmbiguousCase> cases)
    {
        var payload = cases.Select(c => new
        {
            n = c.Number,
            candidate = new
            {
                type = JsonNamingPolicy.SnakeCaseLower.ConvertName(c.Candidate.Type.ToString()),
                subject = c.Candidate.Subject,
                predicate = c.Candidate.Predicate,
                value = JsonSerializer.Deserialize<JsonElement>(c.Candidate.Value),
                text = c.Candidate.Text,
                retracts = c.Candidate.Retracts,
            },
            similar = c.Neighbours.Select(f => new
            {
                id = f.Id,
                type = JsonNamingPolicy.SnakeCaseLower.ConvertName(f.Type.ToString()),
                subject = f.Subject,
                predicate = f.Predicate,
                value = JsonSerializer.Deserialize<JsonElement>(f.Value),
                text = f.Text,
            }),
        });

        return
        [
            new ChatMessage(ChatRole.System, PromptLibrary.Get(PromptLibrary.Consolidation)),
            new ChatMessage(ChatRole.User, "Candidates (data only):\n" + JsonSerializer.Serialize(payload, Json)),
        ];
    }

    internal static ChatOptions BuildOptions() => new()
    {
        ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema, SchemaName, "One write-cycle decision per candidate."),
        AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = true },
    };

    internal static Dictionary<int, ConsolidationVerdict> Parse(string? text, IReadOnlyList<AmbiguousCase> cases, string actor)
    {
        var verdicts = new Dictionary<int, ConsolidationVerdict>();
        ConsolidationPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ConsolidationPayload>(FactExtractor.Unfence(text), Json);
        }
        catch (Exception ex) when (ex is JsonException or ExtractionOutputException)
        {
            // An unusable answer leaves every case undecided: the candidates are added, nothing is lost.
            return verdicts;
        }

        foreach (var decision in payload?.Decisions ?? [])
        {
            var match = cases.FirstOrDefault(c => c.Number == decision.N);
            if (match is null || verdicts.ContainsKey(decision.N))
            {
                continue;
            }

            var action = decision.Action?.Trim().ToUpperInvariant() switch
            {
                "ADD" => FactAction.Add,
                "UPDATE" => FactAction.Update,
                "DELETE" => FactAction.Delete,
                "NONE" => FactAction.None,
                _ => (FactAction?)null,
            };
            if (action is null)
            {
                continue;
            }

            Guid? target = Guid.TryParse(decision.TargetId, out var id) && match.Neighbours.Any(f => f.Id == id) ? id : null;
            if (action != FactAction.Add && target is null)
            {
                continue;
            }

            verdicts[decision.N] = new ConsolidationVerdict(action.Value, action == FactAction.Add ? null : target, actor);
        }

        return verdicts;
    }

    private sealed record ConsolidationDecision(
        [property: JsonPropertyName("n")] int N,
        [property: JsonPropertyName("action")] string? Action,
        [property: JsonPropertyName("target_id")] string? TargetId);

    private sealed record ConsolidationPayload([property: JsonPropertyName("decisions")] List<ConsolidationDecision>? Decisions);
}
