using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Projector.ApiClient;

namespace Projector.Mcp.Server.Auth;

/// <summary>
/// Ties a sign-in to the browser that started it. Every redirect to a sign-in page (Microsoft Entra, then Projector)
/// leaves a short-lived cookie that belongs to that redirect's <c>state</c>; the callback is accepted only from a
/// browser that has it. Without this, a person could start a sign-in, send the Projector page to somebody else and
/// receive that person's Projector session. The cookie holds no secret: it only has to come from this server, which
/// the <c>__Host-</c> prefix guarantees. <c>Projector:RequireSameBrowserSignIn</c> = false switches the check off.
/// </summary>
internal static class SignInBrowser
{
    public const string Refusal =
        "This sign-in was started in another browser, or its cookie is missing. Start Connect again and finish it in the same browser window.";

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>Marks this browser as the one that started the sign-in step with this state.</summary>
    public static void Remember(HttpContext context, ProjectorOptions options, string state) =>
        context.Response.Cookies.Append(CookieName(options, state), Hash(state), new CookieOptions
        {
            HttpOnly = true,
            Secure = IsHttps(options),
            // Lax: the callback is a top-level GET that comes from the sign-in page's site.
            SameSite = SameSiteMode.Lax,
            Path = "/",
            // It runs out by itself and is not deleted on use: a callback page that is loaded twice then says that the
            // sign-in is already used, not that it came from another browser.
            MaxAge = Lifetime,
            IsEssential = true
        });

    /// <summary>True when this browser started the step, or when the check is switched off.</summary>
    public static bool Started(HttpContext context, ProjectorOptions options, string? state)
    {
        if (!options.RequireSameBrowserSignIn)
        {
            return true;
        }

        return !string.IsNullOrEmpty(state)
            && context.Request.Cookies.TryGetValue(CookieName(options, state), out var value)
            && string.Equals(value, Hash(state), StringComparison.Ordinal);
    }

    // One cookie per state, so two sign-ins in two tabs don't disturb each other.
    private static string CookieName(ProjectorOptions options, string state) =>
        (IsHttps(options) ? "__Host-" : string.Empty) + "projector-signin-" + Hash(state)[..16];

    private static string Hash(string state) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state)));

    private static bool IsHttps(ProjectorOptions options) =>
        options.PublicBaseUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true;
}
