using System.Security.Claims;
using CloudVault.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CloudVault.Services;

/// <summary>Adds the "deactivated by admin" rule to Identity:
/// a deactivated user cannot sign in, and a session that is already open is rejected on its next request.</summary>
public class ActiveUserSignInManager : SignInManager<ApplicationUser>
{
    public ActiveUserSignInManager(UserManager<ApplicationUser> users, IHttpContextAccessor contextAccessor,
        IUserClaimsPrincipalFactory<ApplicationUser> claimsFactory, IOptions<IdentityOptions> options,
        ILogger<SignInManager<ApplicationUser>> logger, IAuthenticationSchemeProvider schemes,
        IUserConfirmation<ApplicationUser> confirmation)
        : base(users, contextAccessor, claimsFactory, options, logger, schemes, confirmation) { }

    // Runs before the password is checked, so PasswordSignInAsync returns NotAllowed for a deactivated user.
    public override async Task<bool> CanSignInAsync(ApplicationUser user) =>
        user.IsActive && await base.CanSignInAsync(user);

    // Runs on every request when the cookie is validated, so deactivation takes effect immediately.
    public override async Task<ApplicationUser?> ValidateSecurityStampAsync(ClaimsPrincipal? principal)
    {
        var user = await base.ValidateSecurityStampAsync(principal);
        return user is { IsActive: true } ? user : null;
    }
}
