using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Scraper.Web.Api;

namespace Scraper.Web.Pages;

public sealed class LoginModel(ApiClient api) : ApiPage
{
    [BindProperty]
    public string UserName { get; set; } = string.Empty;

    [BindProperty]
    public string Password { get; set; } = string.Empty;

    public bool Expired { get; private set; }

    public void OnGet(bool expired = false) => Expired = expired;

    public async Task<IActionResult> OnPostAsync(string? returnUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(UserName) || string.IsNullOrEmpty(Password))
        {
            Error = "Enter your user name and password.";
            return Page();
        }

        LoginResponse? login = null;
        if (!await TryAsync(async () => login = await api.LoginAsync(UserName, Password, ct)))
        {
            return Page();
        }

        if (login is null)
        {
            Error = "Invalid user name or password.";
            return Page();
        }

        // The API token is stored inside the encrypted auth cookie, never exposed to JavaScript.
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, login.UserName),
                new Claim(ClaimTypes.Role, login.Role),
                new Claim(ApiClient.TokenClaim, login.AccessToken),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = login.ExpiresAt });

        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/");
    }

    public async Task<IActionResult> OnPostLogoutAsync()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/Login");
    }
}
