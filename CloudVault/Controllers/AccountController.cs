using System.ComponentModel.DataAnnotations;
using CloudVault.Models;
using CloudVault.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using System.Text;
 
namespace CloudVault.Controllers;
 
public class RegisterVm
{
    [Required, StringLength(100)] public string FullName { get; set; } = "";
    [Required, EmailAddress] public string Email { get; set; } = "";
    [Required, DataType(DataType.Password)] public string Password { get; set; } = "";
    [Compare(nameof(Password)), DataType(DataType.Password)] public string ConfirmPassword { get; set; } = "";
}
public class LoginVm
{
    [Required, EmailAddress] public string Email { get; set; } = "";
    [Required, DataType(DataType.Password)] public string Password { get; set; } = "";
    public bool RememberMe { get; set; }
}
 
public class EmailVm { [Required, EmailAddress] public string Email { get; set; } = ""; }
public class ResetVm
{
    public string UserId { get; set; } = "";
    public string Token { get; set; } = "";
    [Required, DataType(DataType.Password)] public string Password { get; set; } = "";
    [Compare(nameof(Password)), DataType(DataType.Password)] public string ConfirmPassword { get; set; } = "";
}

public class ProfileVm
{
    [Required, StringLength(100)] public string FullName { get; set; } = "";
    [Phone, StringLength(20)] public string? PhoneNumber { get; set; }
    [StringLength(100)] public string? Department { get; set; }
    public string Email { get; set; } = "";          // read-only, shown for information
    public string Role { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
public class ChangePasswordVm
{
    [Required, DataType(DataType.Password)] public string CurrentPassword { get; set; } = "";
    [Required, DataType(DataType.Password)] public string NewPassword { get; set; } = "";
    [Compare(nameof(NewPassword), ErrorMessage = "The new passwords do not match."), DataType(DataType.Password)] public string ConfirmPassword { get; set; } = "";
}

public class AccountController : Controller
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly SignInManager<ApplicationUser> _signIn;
    private readonly ActivityLogger _log;
    private readonly EmailQueue _mail;
    public AccountController(UserManager<ApplicationUser> u, SignInManager<ApplicationUser> s, ActivityLogger l, EmailQueue mail)
    { _users = u; _signIn = s; _log = l; _mail = mail; }
 
    [HttpGet] public IActionResult Register() => View(new RegisterVm());
 
    private static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
    private static string Decode(string token) => Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));

    private async Task SendConfirmationAsync(ApplicationUser user)
    {
        var token = Encode(await _users.GenerateEmailConfirmationTokenAsync(user));
        var link = Url.Action(nameof(ConfirmEmail), "Account", new { userId = user.Id, token }, Request.Scheme)!;
        _mail.Enqueue(new EmailMessage(user.Email!, "Confirm your CloudVault account",
            $"<p>Hi {System.Net.WebUtility.HtmlEncode(user.FullName)},</p><p><a href=\"{link}\">Confirm your email</a> to activate your account.</p>"));
    }

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> Register(RegisterVm vm)
    {
        if (!ModelState.IsValid) return View(vm);
        var user = new ApplicationUser { UserName = vm.Email, Email = vm.Email, FullName = vm.FullName };   // must confirm email before login
        var result = await _users.CreateAsync(user, vm.Password);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError("", e.Description);
            return View(vm);
        }
        await _users.AddToRoleAsync(user, Roles.Student);   // self-registration is always Student
        await _log.LogAsync(user.Id, "Registered");
        await SendConfirmationAsync(user);
        return View("Info", ("Check your email", "We sent a confirmation link. Click it, then log in."));
    }

    [HttpGet]
    public async Task<IActionResult> ConfirmEmail(string? userId, string? token)
    {
        var user = userId is null ? null : await _users.FindByIdAsync(userId);
        if (user is null || token is null) return View("Info", ("Invalid link", "This confirmation link is not valid."));
        string raw;
        try { raw = Decode(token); } catch (FormatException) { return View("Info", ("Invalid link", "This confirmation link is not valid.")); }
        var result = await _users.ConfirmEmailAsync(user, raw);
        return result.Succeeded
            ? View("Info", ("Email confirmed", "Your account is active. You can log in now."))
            : View("Info", ("Link expired", "This link has expired. Use 'Resend confirmation' on the login page."));
    }

    [HttpGet] public IActionResult ResendConfirmation() => View("EmailForm", new EmailVm());

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> ResendConfirmation(EmailVm vm)
    {
        if (!ModelState.IsValid) return View("EmailForm", vm);
        var user = await _users.FindByEmailAsync(vm.Email);
        if (user is not null && !user.EmailConfirmed) await SendConfirmationAsync(user);
        // same answer whether or not the account exists, so emails cannot be probed
        return View("Info", ("Check your email", "If that account exists and is unconfirmed, a new link was sent."));
    }

    [HttpGet] public IActionResult Login() => View(new LoginVm());
 
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginVm vm)
    {
        if (!ModelState.IsValid) return View(vm);
        var result = await _signIn.PasswordSignInAsync(vm.Email, vm.Password, vm.RememberMe, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            var u = await _users.FindByEmailAsync(vm.Email);
            await _log.LogAsync(u?.Id, "Logged in");
            return RedirectToAction("Dashboard", "Home");
        }
        var attempted = result.IsNotAllowed ? await _users.FindByEmailAsync(vm.Email) : null;
        ModelState.AddModelError("", result.IsLockedOut ? "Account locked for 10 minutes."
            : attempted is { IsActive: false } ? "This account has been deactivated. Please contact the administrator."
            : result.IsNotAllowed ? "Please confirm your email first (use 'Resend confirmation' below)."
            : "Invalid email or password.");
        return View(vm);
    }
 
    [HttpPost, ValidateAntiForgeryToken, Authorize]
    public async Task<IActionResult> Logout()
    {
        await _signIn.SignOutAsync();
        return RedirectToAction("Index", "Home");
    }
 
    [HttpGet] public IActionResult ForgotPassword() => View("EmailForm", new EmailVm());

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> ForgotPassword(EmailVm vm)
    {
        if (!ModelState.IsValid) return View("EmailForm", vm);
        var user = await _users.FindByEmailAsync(vm.Email);
        if (user is not null && await _users.IsEmailConfirmedAsync(user))
        {
            var token = Encode(await _users.GeneratePasswordResetTokenAsync(user));
            var link = Url.Action(nameof(ResetPassword), "Account", new { userId = user.Id, token }, Request.Scheme)!;
            _mail.Enqueue(new EmailMessage(user.Email!, "Reset your CloudVault password",
                $"<p><a href=\"{link}\">Choose a new password</a>. If you did not ask for this, ignore this email.</p>"));
        }
        return View("Info", ("Check your email", "If that account exists, a reset link was sent."));
    }

    [HttpGet]
    public IActionResult ResetPassword(string? userId, string? token) =>
        userId is null || token is null ? View("Info", ("Invalid link", "This reset link is not valid.")) : View(new ResetVm { UserId = userId, Token = token });

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(ResetVm vm)
    {
        if (!ModelState.IsValid) return View(vm);
        var user = await _users.FindByIdAsync(vm.UserId);
        string raw;
        try { raw = Decode(vm.Token); } catch (FormatException) { return View("Info", ("Invalid link", "This reset link is not valid.")); }
        if (user is null) return View("Info", ("Password updated", "You can log in with your new password."));   // do not reveal unknown ids
        var result = await _users.ResetPasswordAsync(user, raw, vm.Password);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError("", e.Description);
            return View(vm);
        }
        await _log.LogAsync(user.Id, "Password reset");
        return View("Info", ("Password updated", "You can log in with your new password."));
    }

    // ---------- User profile ----------
    [Authorize, HttpGet]
    public async Task<IActionResult> Profile()
    {
        var user = await _users.GetUserAsync(User);
        if (user is null) return NotFound();
        return View(await ToProfileVmAsync(user));
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Profile(ProfileVm vm)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null) return NotFound();
        if (!ModelState.IsValid)
        {
            vm.Email = user.Email ?? ""; vm.Role = string.Join(", ", await _users.GetRolesAsync(user)); vm.CreatedAt = user.CreatedAt;
            return View(vm);
        }
        user.FullName = vm.FullName.Trim();
        user.Department = string.IsNullOrWhiteSpace(vm.Department) ? null : vm.Department.Trim();
        user.PhoneNumber = string.IsNullOrWhiteSpace(vm.PhoneNumber) ? null : vm.PhoneNumber.Trim();
        var result = await _users.UpdateAsync(user);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError("", e.Description);
            vm.Email = user.Email ?? ""; vm.Role = string.Join(", ", await _users.GetRolesAsync(user)); vm.CreatedAt = user.CreatedAt;
            return View(vm);
        }
        await _log.LogAsync(user.Id, "Updated profile");
        TempData["Msg"] = "Profile updated.";
        return RedirectToAction(nameof(Profile));
    }

    private async Task<ProfileVm> ToProfileVmAsync(ApplicationUser u) => new()
    {
        FullName = u.FullName, PhoneNumber = u.PhoneNumber, Department = u.Department,
        Email = u.Email ?? "", Role = string.Join(", ", await _users.GetRolesAsync(u)), CreatedAt = u.CreatedAt
    };

    // ---------- Change password (signed in) ----------
    [Authorize, HttpGet] public IActionResult ChangePassword() => View(new ChangePasswordVm());

    [Authorize, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> ChangePassword(ChangePasswordVm vm)
    {
        if (!ModelState.IsValid) return View(vm);
        var user = await _users.GetUserAsync(User);
        if (user is null) return NotFound();
        var result = await _users.ChangePasswordAsync(user, vm.CurrentPassword, vm.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError("", e.Description);
            return View(vm);
        }
        await _signIn.RefreshSignInAsync(user);          // password change rotates the security stamp; keep this session signed in
        await _log.LogAsync(user.Id, "Changed password");
        TempData["Msg"] = "Password changed. Other devices have been signed out.";
        return RedirectToAction(nameof(Profile));
    }

    public IActionResult Denied() => View();
}
