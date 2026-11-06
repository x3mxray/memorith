using System.Security.Claims;

namespace Memorith.Admin.Identity;

/// <summary>Maps the role or group claims of an external (OpenID Connect) principal to Memorith Admin roles.</summary>
public static class SsoRoleMapper
{
    public static IReadOnlySet<string> Map(ClaimsPrincipal principal, AdminSsoOptions options)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(options);

        var roles = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var claim in principal.FindAll(options.RoleClaimType))
        {
            // Some providers send a JSON array as one claim value; most send one claim per value.
            foreach (var value in SplitValues(claim.Value))
            {
                var mapped = options.RoleMappings.TryGetValue(value, out var target) ? target : value;
                if (AdminRoles.Normalize(mapped) is { } role)
                {
                    roles.Add(role);
                }
            }
        }

        return roles;
    }

    private static IEnumerable<string> SplitValues(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            return trimmed[1..^1]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(v => v.Trim('"'));
        }

        return [trimmed];
    }
}
