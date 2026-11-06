using Microsoft.AspNetCore.Identity;

namespace Memorith.Admin.Identity;

/// <summary>A staff account for Memorith Admin (never a shopper), stored in the <c>admin_identity</c> schema.</summary>
public sealed class AdminUser : IdentityUser
{
    public AdminUser()
    {
    }

    public AdminUser(string userName)
        : base(userName)
    {
    }

    /// <summary>When the account was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
