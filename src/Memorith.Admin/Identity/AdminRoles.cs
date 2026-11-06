namespace Memorith.Admin.Identity;

/// <summary>The staff roles of Memorith Admin (architecture §10.3). A person can hold several.</summary>
public static class AdminRoles
{
    /// <summary>Sees guests and facts with PII masked; no actions.</summary>
    public const string Viewer = "Viewer";

    /// <summary>Unmasked view, add/delete facts, playgrounds and personas.</summary>
    public const string Editor = "Editor";

    /// <summary>Erasure and data export (subject access requests).</summary>
    public const string PrivacyOfficer = "PrivacyOfficer";

    /// <summary>Admin users, tenants and settings.</summary>
    public const string Admin = "Admin";

    public static IReadOnlyList<string> All { get; } = [Viewer, Editor, PrivacyOfficer, Admin];

    /// <summary>Returns the canonical role name for <paramref name="name"/> (case-insensitive), or null if it is not a role.</summary>
    public static string? Normalize(string? name) =>
        All.FirstOrDefault(role => string.Equals(role, name?.Trim(), StringComparison.OrdinalIgnoreCase));
}
