using System.Security.Claims;
using System.Text.Json;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Admin.Guests;

/// <summary>A fact a staff member adds for a guest (the explorer's form).</summary>
public sealed class AdminFactInput
{
    public const int MaxSubjectLength = 128;
    public const int MaxPredicateLength = 64;
    public const int MaxTextLength = 1024;
    public const int MaxValueLength = 1024;

    public FactType Type { get; set; } = FactType.Preference;

    public string? Subject { get; set; }

    public string? Predicate { get; set; }

    /// <summary>The value as typed; stored as a JSON string.</summary>
    public string? Value { get; set; }

    /// <summary>The fact in one sentence ("Prefers aisle seats").</summary>
    public string? Text { get; set; }

    public double Confidence { get; set; } = 1.0;

    public DateTimeOffset? ExpiresAt { get; set; }
}

/// <summary>
/// What an admin action did: <see cref="Succeeded"/>, a <see cref="Code"/> the page can carry across a redirect
/// (<c>added</c>, <c>unchanged</c>, <c>deleted</c>, <c>already_deleted</c>, <c>erasure_requested</c>, <c>erasure_pending</c>,
/// <c>already_erased</c>; <c>failed</c> otherwise) and a message.
/// </summary>
public sealed record AdminActionResult(bool Succeeded, string Code, string Message, Guid? FactId = null)
{
    public const string FailedCode = "failed";

    /// <summary>The messages of the success codes, for the page after the redirect.</summary>
    public static IReadOnlyDictionary<string, string> SuccessMessages { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["added"] = "Fact added.",
        ["unchanged"] = "An equal active fact already exists; nothing was added.",
        ["deleted"] = "Fact deleted.",
        ["already_deleted"] = "The fact was already deleted.",
        ["erasure_requested"] = "Erasure started: the guest is blocked now, and the Workers delete its data and clear its CDP traits.",
        ["erasure_pending"] = "This guest is already being erased.",
        ["already_erased"] = "This guest was already erased.",
    };

    public static AdminActionResult Failed(string message) => new(false, FailedCode, message);

    public static AdminActionResult Done(string code, Guid factId) => new(true, code, SuccessMessages[code], factId);

    public static AdminActionResult Done(string code) => new(true, code, SuccessMessages[code]);
}

/// <summary>
/// The explorer's write actions (Editor only, architecture §10.1): add a fact and delete (forget) one, both through
/// <see cref="IFactWriter"/>, so the change runs the write cycle under the guest lock and commits its <c>fact_audit</c>
/// row and <c>MemoryChanged</c> message in one transaction (actor <c>admin/{user}</c>). The access is written to
/// <c>admin_access_log</c> first; if that fails, nothing is changed.
/// </summary>
/// <remarks>
/// An added fact passes the same gates as one from the Memory API: no sensitive categories, emails redacted, and no
/// fact for a guest who refused personalization or profiling (the extraction rule).
/// </remarks>
public sealed class GuestFactActions(IServiceScopeFactory scopes, IAdminAudit audit, TimeProvider clock)
{
    public async Task<AdminActionResult> AddAsync(
        ClaimsPrincipal staff, Guid tenantId, Guid guestId, AdminFactInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staff);
        ArgumentNullException.ThrowIfNull(input);
        var (_, userName) = StaffIdentity.Of(staff);

        var (fact, problem) = Validate(input, clock.GetUtcNow());
        if (fact is null)
        {
            return AdminActionResult.Failed(problem!);
        }

        if (SensitiveCategories.Detect(fact.Text, fact.Subject, fact.Predicate, fact.Value) is { } category)
        {
            return AdminActionResult.Failed($"Facts in sensitive categories ({category}) are never stored.");
        }

        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        if (await GuestProblemAsync(db, guestId, cancellationToken).ConfigureAwait(false) is { } guestProblem)
        {
            return AdminActionResult.Failed(guestProblem);
        }

        if (await db.Consents.AnyAsync(
                c => c.GuestId == guestId && !c.Granted && (c.Purpose == ConsentPurpose.Personalization || c.Purpose == ConsentPurpose.Profiling),
                cancellationToken).ConfigureAwait(false))
        {
            return AdminActionResult.Failed("The guest refused personalization or profiling, so no fact is stored.");
        }

        // Logged before the change: what was done and to which fact, never the fact's value or text.
        await audit.RecordAsync(staff, AdminAccessAction.Edit, tenantId, guestId, new Dictionary<string, object?>
        {
            ["operation"] = "add_fact",
            ["type"] = Display.Name(fact.Type),
            ["subject"] = fact.Subject,
            ["predicate"] = fact.Predicate,
        }, cancellationToken).ConfigureAwait(false);

        FactWriteResult result;
        try
        {
            var writer = scope.ServiceProvider.GetRequiredService<IFactWriter>();
            result = await writer.AddExplicitAsync(tenantId, guestId, fact, FactActors.Admin(userName), cancellationToken).ConfigureAwait(false);
        }
        catch (BudgetExceededException)
        {
            return AdminActionResult.Failed("The tenant's daily AI budget is used up, so the fact can't be embedded; try again later.");
        }
        catch (AiConfigurationException)
        {
            return AdminActionResult.Failed("The Embedding model role is not available, so the fact can't be embedded.");
        }

        return result switch
        {
            { Outcome: FactWriteOutcome.Added, Fact: { } added } => AdminActionResult.Done("added", added.Id),
            { Outcome: FactWriteOutcome.Unchanged, Fact: { } existing } => AdminActionResult.Done("unchanged", existing.Id),
            _ => AdminActionResult.Failed("The guest is not active."),
        };
    }

    public async Task<AdminActionResult> DeleteAsync(
        ClaimsPrincipal staff, Guid tenantId, Guid guestId, Guid factId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staff);
        var (_, userName) = StaffIdentity.Of(staff);

        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        if (await GuestProblemAsync(db, guestId, cancellationToken).ConfigureAwait(false) is { } guestProblem)
        {
            return AdminActionResult.Failed(guestProblem);
        }

        await audit.RecordAsync(staff, AdminAccessAction.Edit, tenantId, guestId, new Dictionary<string, object?>
        {
            ["operation"] = "delete_fact",
            ["factId"] = factId,
        }, cancellationToken).ConfigureAwait(false);

        var writer = scope.ServiceProvider.GetRequiredService<IFactWriter>();
        var result = await writer.EraseAsync(tenantId, guestId, factId, FactActors.Admin(userName), cancellationToken).ConfigureAwait(false);
        return result.Outcome switch
        {
            FactWriteOutcome.Erased => AdminActionResult.Done("deleted", factId),
            FactWriteOutcome.AlreadyErased => AdminActionResult.Done("already_deleted", factId),
            FactWriteOutcome.NotErasable => AdminActionResult.Failed("Only facts that were active can be deleted."),
            _ => AdminActionResult.Failed("No such fact for this guest."),
        };
    }

    /// <summary>Why the guest can't be changed (unknown, merged away, being erased), or null.</summary>
    private static async Task<string?> GuestProblemAsync(MemorithDbContext db, Guid guestId, CancellationToken cancellationToken)
    {
        var guest = await db.Guests.AsNoTracking().Where(g => g.Id == guestId)
            .Select(g => new { g.Status, g.MergedInto })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return guest switch
        {
            null => "No such guest in this tenant.",
            { MergedInto: not null } => "The guest was merged into another guest; change that guest instead.",
            { Status: not GuestStatus.Active } => "The guest is being erased or was erased.",
            _ => null,
        };
    }

    internal static (ExplicitFact? Fact, string? Problem) Validate(AdminFactInput input, DateTimeOffset now)
    {
        var subject = input.Subject?.Trim();
        var predicate = input.Predicate?.Trim();
        var value = input.Value?.Trim();
        var text = input.Text?.Trim();
        var problems = new List<string>();
        Require(subject, "Subject", AdminFactInput.MaxSubjectLength, problems);
        Require(predicate, "Predicate", AdminFactInput.MaxPredicateLength, problems);
        Require(value, "Value", AdminFactInput.MaxValueLength, problems);
        Require(text, "Text", AdminFactInput.MaxTextLength, problems);
        if (!Enum.IsDefined(input.Type))
        {
            problems.Add("Type is not a fact type.");
        }

        if (double.IsNaN(input.Confidence) || input.Confidence is < 0.0 or > 1.0)
        {
            problems.Add("Confidence must be between 0 and 1.");
        }

        if (input.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            problems.Add("Expires at must be in the future.");
        }

        if (problems.Count > 0)
        {
            return (null, string.Join(" ", problems));
        }

        return (new ExplicitFact(
            input.Type,
            subject!,
            predicate!,
            JsonSerializer.Serialize(EmailScrubber.RedactText(value!)),
            EmailScrubber.RedactText(text!),
            input.Confidence,
            input.ExpiresAt?.ToUniversalTime()), null);
    }

    private static void Require(string? value, string field, int maxLength, List<string> problems)
    {
        if (string.IsNullOrEmpty(value))
        {
            problems.Add($"{field} is required.");
        }
        else if (value.Length > maxLength)
        {
            problems.Add($"{field} is at most {maxLength} characters.");
        }
    }
}
