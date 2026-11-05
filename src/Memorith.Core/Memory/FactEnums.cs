namespace Memorith.Core.Memory;

/// <summary>What kind of statement a fact makes about a guest (architecture §4.1).</summary>
public enum FactType
{
    Preference,
    Constraint,
    Attribute,

    /// <summary>A time-bound goal such as "gift for daughter before 15 Dec"; usually carries an expiry.</summary>
    Intent,
    Relationship,
    LifeEvent,
}

/// <summary>Where a fact is in its lifecycle (diagram 16). Only <see cref="Active"/> facts are served.</summary>
public enum FactStatus
{
    /// <summary>Extracted, not yet checked by the guards.</summary>
    Candidate,

    /// <summary>Passed the policy and confidence guards; waiting for the write-cycle decision.</summary>
    Validated,

    /// <summary>Holds now (<c>valid_to</c> is null). Feeds recommendations and CDP traits.</summary>
    Active,

    /// <summary>Replaced by a newer fact (UPDATE). Kept as history with <c>valid_to</c> and <c>superseded_by</c> set.</summary>
    Superseded,

    /// <summary>Its <c>expires_at</c> passed (typically an intent). Kept as history until retention.</summary>
    Expired,

    /// <summary>Removed by DELETE (contradiction), consent withdrawal or GDPR erasure. Terminal.</summary>
    Erased,

    /// <summary>Failed the guards (sensitive category or too weak). Terminal; never served.</summary>
    Rejected,
}

/// <summary>How a fact was produced.</summary>
public enum FactSource
{
    /// <summary>LLM extraction from text signals.</summary>
    Extraction,

    /// <summary>Thresholds over behaviour aggregates, computed in code.</summary>
    Behaviour,

    /// <summary>Written directly through the Memory API (<c>POST /v1/guests/{guestRef}/facts</c>).</summary>
    Explicit,
}

/// <summary>The change a <see cref="FactAudit"/> row records.</summary>
public enum FactAuditAction
{
    /// <summary>A new fact became active.</summary>
    Add,

    /// <summary>A fact was superseded by a newer one.</summary>
    Update,

    /// <summary>A fact was erased (contradiction or erasure request).</summary>
    Delete,

    /// <summary>A matching candidate reinforced an active fact (confidence changed).</summary>
    Reinforce,

    /// <summary>The expiry job moved a due fact to <see cref="FactStatus.Expired"/>.</summary>
    Expire,
}
