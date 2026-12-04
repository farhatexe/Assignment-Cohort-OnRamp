using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Scraper.Web.Api;

namespace Scraper.Web;

/// <summary>Base page: knows the user's role and turns API failures into an on-page error message.</summary>
public abstract class ApiPage : PageModel
{
    public string? Error { get; protected set; }

    [TempData]
    public string? Message { get; set; }

    public bool IsAdmin => User.IsInRole("admin");

    /// <summary>Runs an API call; on failure shows the message instead of crashing the page.</summary>
    protected async Task<bool> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (ApiException ex) when (ex.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            Error = ex.Message;
            return false;
        }
    }
}

/// <summary>
/// If the API says 401 (token expired / API restarted with a new key), log the user out of the UI
/// and send them to the login page; if it says 403, show "access denied".
/// </summary>
public sealed class ApiSessionFilter : IAsyncPageFilter
{
    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        var executed = await next();
        if (executed.Exception is ApiException { Status: HttpStatusCode.Unauthorized })
        {
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            executed.Result = new RedirectToPageResult("/Login", new { expired = true });
            executed.ExceptionHandled = true;
        }
        else if (executed.Exception is ApiException { Status: HttpStatusCode.Forbidden })
        {
            executed.Result = new RedirectToPageResult("/AccessDenied");
            executed.ExceptionHandled = true;
        }
    }
}
