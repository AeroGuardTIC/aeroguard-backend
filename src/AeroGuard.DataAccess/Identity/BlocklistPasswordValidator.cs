using AeroGuard.Business.Security;
using Microsoft.AspNetCore.Identity;

namespace AeroGuard.DataAccess.Identity;

/// <summary>Applies D56 PasswordRules inside ASP.NET Core Identity (on create and change).</summary>
public class BlocklistPasswordValidator : IPasswordValidator<ApplicationUser>
{
    public Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user, string? password)
    {
        var error = PasswordRules.Validate(password);
        return Task.FromResult(error is null
            ? IdentityResult.Success
            : IdentityResult.Failed(new IdentityError { Code = "PasswordPolicy", Description = error }));
    }
}
