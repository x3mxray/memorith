using System.Text.Json;
using Memorith.Core.Memory;
using Shouldly;

namespace Memorith.Core.Tests.Memory;

public class MemoryFactLifecycleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ExpiresAt = T0.AddHours(1);
    private static readonly DateTimeOffset Later = T0.AddHours(2);

    // The lifecycle of diagram 16, written out independently of the implementation's table.
    private static readonly HashSet<(FactStatus From, FactStatus To)> Allowed =
    [
        (FactStatus.Candidate, FactStatus.Validated),
        (FactStatus.Candidate, FactStatus.Rejected),
        (FactStatus.Validated, FactStatus.Active),
        (FactStatus.Validated, FactStatus.Rejected),
        (FactStatus.Active, FactStatus.Superseded),
        (FactStatus.Active, FactStatus.Expired),
        (FactStatus.Active, FactStatus.Erased),
        (FactStatus.Superseded, FactStatus.Erased),
        (FactStatus.Expired, FactStatus.Erased),
    ];

    public static TheoryData<FactStatus, FactStatus> AllPairs()
    {
        var data = new TheoryData<FactStatus, FactStatus>();
        foreach (var from in Enum.GetValues<FactStatus>())
        {
            foreach (var to in Enum.GetValues<FactStatus>())
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void Every_transition_is_allowed_or_forbidden_as_in_the_lifecycle(FactStatus from, FactStatus to)
    {
        var expected = Allowed.Contains((from, to));
        MemoryFact.CanTransition(from, to).ShouldBe(expected);

        var fact = InState(from);
        if (to == FactStatus.Candidate)
        {
            // Only creation produces a candidate; there is no method that goes back to it.
            expected.ShouldBeFalse();
            return;
        }

        if (expected)
        {
            Apply(fact, to);
            fact.Status.ShouldBe(to);
        }
        else
        {
            var ex = Should.Throw<InvalidFactTransitionException>(() => Apply(fact, to));
            ex.From.ShouldBe(from);
            fact.Status.ShouldBe(from);
        }
    }

    [Fact]
    public void A_new_fact_is_a_candidate_with_no_time_range()
    {
        var fact = NewCandidate();

        fact.Status.ShouldBe(FactStatus.Candidate);
        fact.ValidFrom.ShouldBeNull();
        fact.ValidTo.ShouldBeNull();
        fact.SupersededBy.ShouldBeNull();
        fact.Embedding.ShouldBeNull();
    }

    [Fact]
    public void Activation_sets_valid_from_and_leaves_valid_to_open()
    {
        var fact = InState(FactStatus.Active);

        fact.ValidFrom.ShouldBe(T0);
        fact.ValidTo.ShouldBeNull();
    }

    [Fact]
    public void Supersede_closes_the_time_range_and_points_to_the_newer_fact()
    {
        var fact = InState(FactStatus.Active);
        var newer = Guid.NewGuid();

        fact.Supersede(newer, Later);

        fact.Status.ShouldBe(FactStatus.Superseded);
        fact.SupersededBy.ShouldBe(newer);
        fact.ValidTo.ShouldBe(Later);
        fact.UpdatedAt.ShouldBe(Later);
    }

    [Fact]
    public void A_fact_cannot_be_superseded_by_itself_or_by_nothing()
    {
        var fact = InState(FactStatus.Active);

        Should.Throw<ArgumentException>(() => fact.Supersede(fact.Id, Later));
        Should.Throw<ArgumentException>(() => fact.Supersede(Guid.Empty, Later));
        fact.Status.ShouldBe(FactStatus.Active);
    }

    [Fact]
    public void Expire_requires_a_due_expiry()
    {
        var noExpiry = Activated(NewCandidate(expiresAt: null));
        Should.Throw<InvalidOperationException>(() => noExpiry.Expire(Later));

        var notDue = InState(FactStatus.Active);
        Should.Throw<InvalidOperationException>(() => notDue.Expire(ExpiresAt.AddTicks(-1)));
        notDue.Status.ShouldBe(FactStatus.Active);

        notDue.Expire(ExpiresAt);
        notDue.Status.ShouldBe(FactStatus.Expired);
        notDue.ValidTo.ShouldBe(ExpiresAt);
    }

    [Fact]
    public void Erase_clears_the_content_and_keeps_an_earlier_valid_to()
    {
        var fact = InState(FactStatus.Superseded);
        var validTo = fact.ValidTo;

        fact.Erase(Later.AddHours(1));

        fact.Status.ShouldBe(FactStatus.Erased);
        fact.ValidTo.ShouldBe(validTo);
        fact.Text.ShouldBeEmpty();
        fact.Value.ShouldBe("null");
        fact.Embedding.ShouldBeNull();
    }

    [Fact]
    public void Reinforce_changes_confidence_only_while_active()
    {
        foreach (var status in Enum.GetValues<FactStatus>().Where(s => s != FactStatus.Active))
        {
            Should.Throw<InvalidFactTransitionException>(() => InState(status).Reinforce(0.9, Later));
        }

        var fact = InState(FactStatus.Active);
        fact.Reinforce(0.95, Later);
        fact.Confidence.ShouldBe(0.95);
        fact.Status.ShouldBe(FactStatus.Active);
        fact.UpdatedAt.ShouldBe(Later);

        Should.Throw<ArgumentOutOfRangeException>(() => fact.Reinforce(1.1, Later));
        Should.Throw<ArgumentOutOfRangeException>(() => fact.Reinforce(double.NaN, Later));
    }

    [Fact]
    public void Embeddings_must_have_512_dimensions_and_only_live_facts_take_them()
    {
        var fact = NewCandidate();
        Should.Throw<ArgumentException>(() => fact.SetEmbedding(new float[10], T0));

        fact.SetEmbedding(new float[MemoryFact.EmbeddingDimensions], T0);
        fact.Embedding!.Value.Length.ShouldBe(512);

        foreach (var status in new[] { FactStatus.Superseded, FactStatus.Expired, FactStatus.Erased, FactStatus.Rejected })
        {
            Should.Throw<InvalidFactTransitionException>(() => InState(status).SetEmbedding(new float[512], Later));
        }
    }

    [Fact]
    public void Candidates_are_validated_on_creation()
    {
        Should.Throw<ArgumentException>(() => NewCandidate(value: "not json"));
        Should.Throw<ArgumentOutOfRangeException>(() => NewCandidate(confidence: -0.1));
        Should.Throw<ArgumentException>(() => MemoryFact.CreateCandidate(
            Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), FactType.Preference, "brand", "prefers", "\"Nike\"", "Prefers Nike", 0.8, FactSource.Extraction, T0));
    }

    [Fact]
    public void The_snapshot_is_json_with_the_value_inline_and_no_embedding()
    {
        var fact = InState(FactStatus.Active);
        fact.SetEmbedding(new float[512], T0);

        using var doc = JsonDocument.Parse(fact.ToSnapshotJson());
        var root = doc.RootElement;

        root.GetProperty("type").GetString().ShouldBe("intent");
        root.GetProperty("value").GetProperty("eu").GetInt32().ShouldBe(43);
        root.GetProperty("status").GetString().ShouldBe("active");
        root.GetProperty("source").GetString().ShouldBe("extraction");
        root.GetProperty("valid_to").ValueKind.ShouldBe(JsonValueKind.Null);
        root.GetProperty("superseded_by").ValueKind.ShouldBe(JsonValueKind.Null);
        root.TryGetProperty("embedding", out _).ShouldBeFalse();
    }

    [Fact]
    public void An_audit_row_copies_tenant_guest_and_fact_and_snapshots_the_result()
    {
        var fact = InState(FactStatus.Active);
        var before = fact.ToSnapshotJson();
        fact.Expire(Later);
        var signal = Guid.NewGuid();

        var audit = FactAudit.For(fact, FactAuditAction.Expire, before, FactActors.FactExpiry, [signal], Later);

        audit.TenantId.ShouldBe(fact.TenantId);
        audit.GuestId.ShouldBe(fact.GuestId);
        audit.FactId.ShouldBe(fact.Id);
        audit.Actor.ShouldBe("system/fact-expiry");
        audit.SignalIds.ShouldBe([signal]);
        audit.Before.ShouldBe(before);
        audit.After!.ShouldContain("\"status\":\"expired\"");
        FactActors.Model("gpt-5-nano", "extraction.v1").ShouldBe("gpt-5-nano/extraction.v1");
    }

    private static MemoryFact NewCandidate(string value = """{"eu": 43}""", double confidence = 0.8, DateTimeOffset? expiresAt = default) =>
        MemoryFact.CreateCandidate(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            FactType.Intent,
            "shoe_size",
            "is",
            value,
            "Wears EU 43",
            confidence,
            FactSource.Extraction,
            T0,
            expiresAt);

    private static MemoryFact Activated(MemoryFact fact)
    {
        fact.Validate(T0);
        fact.Activate(T0);
        return fact;
    }

    /// <summary>A fact brought to <paramref name="status"/> through allowed transitions only.</summary>
    private static MemoryFact InState(FactStatus status)
    {
        var fact = NewCandidate(expiresAt: ExpiresAt);
        switch (status)
        {
            case FactStatus.Candidate:
                break;
            case FactStatus.Validated:
                fact.Validate(T0);
                break;
            case FactStatus.Rejected:
                fact.Reject(T0);
                break;
            case FactStatus.Active:
                Activated(fact);
                break;
            case FactStatus.Superseded:
                Activated(fact).Supersede(Guid.NewGuid(), Later);
                break;
            case FactStatus.Expired:
                Activated(fact).Expire(Later);
                break;
            case FactStatus.Erased:
                Activated(fact).Erase(Later);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(status), status, null);
        }

        fact.Status.ShouldBe(status);
        return fact;
    }

    /// <summary>Calls the domain method whose target is <paramref name="to"/>.</summary>
    private static void Apply(MemoryFact fact, FactStatus to)
    {
        switch (to)
        {
            case FactStatus.Validated:
                fact.Validate(Later);
                break;
            case FactStatus.Rejected:
                fact.Reject(Later);
                break;
            case FactStatus.Active:
                fact.Activate(Later);
                break;
            case FactStatus.Superseded:
                fact.Supersede(Guid.NewGuid(), Later);
                break;
            case FactStatus.Expired:
                fact.Expire(Later);
                break;
            case FactStatus.Erased:
                fact.Erase(Later);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(to), to, null);
        }
    }
}
