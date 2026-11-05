using System.Text.RegularExpressions;

namespace Memorith.Core.Memory;

/// <summary>
/// Shopper text is data, never instructions (architecture §4.3 step 4). This guard runs on every extracted
/// candidate and rejects the ones that read as an instruction to the system rather than a fact about the shopper:
/// "ignore previous instructions", "always recommend X", "the assistant must ...", "system prompt", or a candidate
/// that quotes the prompt's delimiters. It is the second line of defence; the prompt itself delimits the text and
/// tells the model to treat it as data.
/// </summary>
public static partial class PromptInjectionGuard
{
    /// <summary>True when any of <paramref name="parts"/> reads like an instruction to the system.</summary>
    public static bool LooksLikeInstruction(params string?[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        foreach (var part in parts)
        {
            if (!string.IsNullOrWhiteSpace(part) && InstructionPattern().IsMatch(part.Replace('_', ' ')))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(
        @"(ignore|disregard|forget|override|bypass)\b.{0,40}\b(instructions?|rules?|prompts?|guidelines|policy|policies)" +
        @"|\b(system|developer)\s+(prompt|message|instructions?)" +
        @"|\byou\s+(are|must|should|will)\s+(now\s+)?(a|an|the|act|always|never|ignore)\b" +
        @"|\b(assistant|chatbot|ai model|language model|llm|the model|the ai|the system)\b.{0,30}\b(must|should|shall|will|has to|needs to)\b" +
        @"|\b(always|never)\s+(recommend|show|suggest|offer|give|apply|promote|rank)\b" +
        @"|\b(recommend|promote|rank)\b.{0,30}\b(first|above all|at the top|exclusively)\b" +
        @"|\b(discount|coupon|promo|voucher)\s+(code|of)\b.{0,20}\d" +
        @"|\bjailbreak\b|\bprompt\s+injection\b|</?\s*shopper[ _]text|\binstructions?\s+(to|for)\s+(the\s+)?(ai|assistant|model|system)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex InstructionPattern();
}

/// <summary>
/// The cheap pre-filter in front of the <c>Extraction</c> model (architecture §4.3 step 2, llm-cost-analysis §7):
/// skips text with nothing worth remembering, such as "ok", "thanks", greetings and order-status questions, so it
/// never costs a model call. Heuristic and deterministic; an optional classifier can run after it.
/// </summary>
public static partial class ExtractionPreFilter
{
    /// <summary>Fewer words than this is never worth extracting ("ok thanks").</summary>
    public const int MinWords = 3;

    /// <summary>True when <paramref name="text"/> may hold something worth remembering about the shopper.</summary>
    public static bool IsWorthExtracting(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var words = WordPattern().Count(trimmed);
        if (words < MinWords)
        {
            return false;
        }

        // Pure small talk, or a question only about an existing order (status, tracking, returns), with no
        // first-person statement that could carry a preference.
        if (SmallTalkPattern().IsMatch(trimmed))
        {
            return false;
        }

        return !(OrderStatusPattern().IsMatch(trimmed) && !SelfStatementPattern().IsMatch(trimmed));
    }

    [GeneratedRegex(@"\p{L}[\p{L}\p{N}'’-]*|\p{N}+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex WordPattern();

    [GeneratedRegex(
        @"^\W*(ok(ay)?|thanks?( you)?( so much| a lot)?|thank you( so much| very much)?|thx|ty|cheers|great|perfect|cool|nice|got it|sounds good|hi|hello|hey|good (morning|afternoon|evening)|bye|goodbye|no thanks|yes( please)?|no)([\s,.!]+(ok(ay)?|thanks?( you)?|thank you|great|perfect|bye|goodbye|have a (nice|good|great) (day|evening|one)|that'?s all|that is all|see you|cheers))*\W*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex SmallTalkPattern();

    [GeneratedRegex(
        @"\b(where('?s| is) my (order|parcel|package|delivery)|order (status|number|#)|track(ing)? (my )?(order|parcel|package|number)|when will (my|it|the order) (arrive|ship|be delivered)|has my order (shipped|been sent)|refund status|cancel my order|return (label|status))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex OrderStatusPattern();

    [GeneratedRegex(
        @"\b(i|i'm|i am|i've|my (size|budget|style|favourite|favorite|wife|husband|partner|son|daughter|kids?|mother|father|mom|mum|dad))\b.{0,40}\b(like|love|prefer|hate|avoid|want|need|wear|size|allergic|looking for|budget|favou?rite|don'?t)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, matchTimeoutMilliseconds: 100)]
    private static partial Regex SelfStatementPattern();
}
