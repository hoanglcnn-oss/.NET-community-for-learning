using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace CrmCommunity.Web.Features.Auth;

public sealed class AuthController(
    UserManager<CommunityUser> userManager,
    SignInManager<CommunityUser> signInManager,
    IValidator<LoginViewModel> loginValidator,
    ICurrentUser currentUser,
    IWebHostEnvironment environment) : Controller
{
    [HttpGet]
    [AllowAnonymous]
    public IActionResult Login(string? returnUrl = null)
    {
        if (currentUser.IsAuthenticated)
        {
            return RedirectToSafeLocalUrl(returnUrl);
        }

        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken ct)
    {
        var validation = await loginValidator.ValidateAsync(model, ct);
        if (!validation.IsValid)
        {
            foreach (var error in validation.Errors)
            {
                ModelState.AddModelError(error.PropertyName, error.ErrorMessage);
            }

            return View(model);
        }

        var normalizedEmail = model.Email.Trim();
        var user = await userManager.FindByEmailAsync(normalizedEmail);
        if (user is null || !user.IsActive)
        {
            ModelState.AddModelError(string.Empty, "Email hoặc mật khẩu không đúng.");
            return View(model);
        }

        var result = await signInManager.PasswordSignInAsync(
            user,
            model.Password,
            model.RememberMe,
            lockoutOnFailure: true);

        if (result.Succeeded)
        {
            return RedirectToSafeLocalUrl(model.ReturnUrl);
        }

        if (result.IsLockedOut)
        {
            ModelState.AddModelError(string.Empty, "Tài khoản tạm thời bị khóa do đăng nhập sai nhiều lần.");
            return View(model);
        }

        ModelState.AddModelError(string.Empty, "Email hoặc mật khẩu không đúng.");
        return View(model);
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await signInManager.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    [AllowAnonymous]
    public IActionResult AccessDenied()
    {
        if (Response is not null)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
        }

        return View();
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DevSwitch(string persona, string? returnUrl = null)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var target = DevPersonas.FindByKey(persona);
        if (target is null)
        {
            return BadRequest("Unknown dev persona.");
        }

        var user = await userManager.FindByEmailAsync(target.Email);
        if (user is null || !user.IsActive)
        {
            return NotFound($"Seeded persona '{target.Email}' was not found or is inactive.");
        }

        await signInManager.SignOutAsync();
        await signInManager.SignInAsync(user, isPersistent: false);

        return RedirectToSafeLocalUrl(returnUrl);
    }

    private IActionResult RedirectToSafeLocalUrl(string? returnUrl)
    {
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url is not null && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToAction("Index", "Home");
    }
}
