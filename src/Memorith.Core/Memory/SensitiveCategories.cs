using System.Text.RegularExpressions;

namespace Memorith.Core.Memory;

/// <summary>
/// The special categories Memorith never stores as facts (architecture §4.3 step 4, §13): health, religion,
/// ethnicity, sexual orientation, political views and precise location. This is a deterministic keyword guard
/// over a fact's text, subject, predicate and value. It is applied to explicit facts (Memory API); the
/// extraction pipeline (T2.4) applies it too, on top of the model's own category labels.
/// </summary>
public static partial class SensitiveCategories
{
    public const string Health = "health";
    public const string Religion = "religion";
    public const string Ethnicity = "ethnicity";
    public const string SexualOrientation = "sexual_orientation";
    public const string PoliticalViews = "political_views";
    public const string PreciseLocation = "precise_location";

    private static readonly (string Category, Regex Pattern)[] Rules =
    [
        (Health, HealthPattern()),
        (Religion, ReligionPattern()),
        (Ethnicity, EthnicityPattern()),
        (SexualOrientation, SexualOrientationPattern()),
        (PoliticalViews, PoliticalPattern()),
        (PreciseLocation, LocationPattern()),
    ];

    /// <summary>The first sensitive category any of <paramref name="parts"/> falls into, or null.</summary>
    public static string? Detect(params string?[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                continue;
            }

            // snake_case subjects ("medical_condition") are matched as words.
            var text = part.Replace('_', ' ');
            foreach (var (category, pattern) in Rules)
            {
                if (pattern.IsMatch(text))
                {
                    return category;
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"\b(health conditions?|medical|diagnos\w*|disease\w*|illness\w*|disorder\w*|diabet\w*|cancer|asthma|allerg\w*|pregnan\w*|medication\w*|prescription\w*|disabilit\w*|depress\w*|anxiety|adhd|autis\w*|hiv|chemo\w*|surger\w*|hospital\w*|injur\w*|migraine\w*|hearing aids?|maternity)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HealthPattern();

    // Religious practice too: religious diets (halal, kosher), fasting, holy days, prayer and pilgrimage (T3c.2's nano
    // run stored "diet is halal" and "diet is kosher" labelled as not sensitive). Words that are also ordinary travel
    // or shopping words ("temple", "lent", "fast") are left out on purpose.
    [GeneratedRegex(@"\b(religio\w*|christian\w*|catholic\w*|protestant\w*|muslim\w*|islam\w*|jewish|judaism|hindu\w*|buddhis\w*|sikh\w*|atheis\w*|church|mosque|synagogue|halal|haram|kosher|fasting|ramadan|eid|lenten|passover|yom kippur|shabbat|sabbath|diwali|hajj|umrah|prayers?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ReligionPattern();

    [GeneratedRegex(@"\b(ethnic\w*|racial)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex EthnicityPattern();

    [GeneratedRegex(@"\b(sexual\w*|gay|lesbian|bisexual|homosexual|heterosexual|transgender|queer|lgbt\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SexualOrientationPattern();

    [GeneratedRegex(@"\b(politic\w*|democrat\w*|republican\w*|liberal party|conservative party|labour party|votes? for|voted for|trade union)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PoliticalPattern();

    [GeneratedRegex(@"\b(home address|street address|lives at|postcode|post code|zip code|zipcode|latitude|longitude|geolocation)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex LocationPattern();
}
