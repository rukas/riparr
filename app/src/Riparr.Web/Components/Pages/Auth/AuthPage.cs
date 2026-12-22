using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Riparr.Infrastructure.Auth;
using Riparr.Web.Auth;

namespace Riparr.Web.Components.Pages.Auth;

/// <summary>What the sign-in, setup and account pages share: the request, and signing in from it.</summary>
public abstract class AuthPage : ComponentBase
{
    [CascadingParameter] protected HttpContext HttpContext { get; set; } = default!;
    [Inject] protected AccountService Accounts { get; set; } = default!;
    [Inject] protected NavigationManager Nav { get; set; } = default!;

    protected bool IsGet => HttpMethods.IsGet(HttpContext.Request.Method);

    protected Task SignInAsync(RiparrAccount account, bool remember) =>
        HttpContext.SignInAsync(RiparrAuth.CookieScheme, AccountService.Principal(account),
            new AuthenticationProperties { IsPersistent = remember });

    /// <summary>A redirect to a page of this site only: never another host (<c>//evil</c>, <c>/\evil</c>).</summary>
    public static string SafeReturn(string? returnUrl) =>
        returnUrl is { Length: > 0 } url && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'))
        // Browsers drop tabs and newlines, so "/\t/evil" would become "//evil".
        && !url.Any(char.IsControl)
            ? url
            : "/";

    /// <summary>A full load (the static pages' redirect), so the app starts with the new cookie.</summary>
    protected void Go(string url) => Nav.NavigateTo(url, forceLoad: true);
}
