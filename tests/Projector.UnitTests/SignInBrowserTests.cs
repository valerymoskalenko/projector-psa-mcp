using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Projector.Domain.Auth;

namespace Projector.UnitTests;

/// <summary>A sign-in can be finished only in the browser that started it (invented tenant, user and account).</summary>
public class SignInBrowserTests : IClassFixture<ProjectorWebApplicationFactory>
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string User = "22222222-2222-2222-2222-222222222222";
    private const string ClientRedirect = "http://localhost:3118/callback";

    private readonly ProjectorWebApplicationFactory _factory;

    public SignInBrowserTests(ProjectorWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task OneBrowser_SignsInThroughBothSteps()
    {
        using var server = Server();
        var browser = new Browser(server);

        var entra = await browser.GetAsync(AuthorizeUrl);
        entra.Location.Should().StartWith($"https://login.microsoftonline.com/{Tenant}/");

        var projector = await browser.GetAsync($"/oauth/entra/callback?code=entra-code&state={State(entra)}");
        projector.Location.Should().StartWith("https://app.projectorpsa.com/");

        var done = await browser.GetAsync($"/oauth/projector/callback?code=projector-code&state={State(projector)}");
        done.Location.Should().StartWith(ClientRedirect + "?code=").And.EndWith("&state=client-state");

        var again = await browser.GetAsync($"/oauth/projector/callback?code=projector-code&state={State(projector)}");
        again.Status.Should().Be(HttpStatusCode.BadRequest);
        again.Body.Should().Contain("do not refresh").And.NotContain("another browser");
    }

    [Fact]
    public async Task ProjectorPageSentToSomebodyElse_IsRefused_AndLeavesNoSession()
    {
        using var server = Server();
        var sender = new Browser(server);
        var projector = await sender.GetAsync($"/oauth/entra/callback?code=entra-code&state={State(await sender.GetAsync(AuthorizeUrl))}");
        var callback = $"/oauth/projector/callback?code=projector-code&state={State(projector)}";

        var colleague = await new Browser(server).GetAsync(callback);

        colleague.Status.Should().Be(HttpStatusCode.BadRequest);
        colleague.Body.Should().Contain("another browser");
        server.Services.GetRequiredService<FakeTokenClient>().Exchanges.Should().Be(0, "the colleague's Projector code must not be used");
        server.Services.GetRequiredService<IProjectorConnectionStore>().GetByOwner(Tenant, User, "Contoso").Should().BeNull();

        // The refused callback did not use up the sign-in: its own browser can still finish.
        (await sender.GetAsync(callback)).Location.Should().StartWith(ClientRedirect);
    }

    [Fact]
    public async Task MicrosoftStepFromAnotherBrowser_IsRefused()
    {
        using var server = Server();
        var entra = await new Browser(server).GetAsync(AuthorizeUrl);

        var other = await new Browser(server).GetAsync($"/oauth/entra/callback?code=entra-code&state={State(entra)}");

        other.Status.Should().Be(HttpStatusCode.BadRequest);
        other.Body.Should().Contain("another browser");
    }

    [Fact]
    public async Task CookieOfAnotherSignIn_DoesNotCount()
    {
        using var server = Server();
        var first = new Browser(server);
        var second = new Browser(server);
        var projector = await first.GetAsync($"/oauth/entra/callback?code=entra-code&state={State(await first.GetAsync(AuthorizeUrl))}");
        await second.GetAsync($"/oauth/entra/callback?code=entra-code&state={State(await second.GetAsync(AuthorizeUrl))}");

        var mixed = await second.GetAsync($"/oauth/projector/callback?code=projector-code&state={State(projector)}");

        mixed.Status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TwoTabsOfOneBrowser_BothFinish()
    {
        using var server = Server();
        var browser = new Browser(server);
        var tabA = await browser.GetAsync(AuthorizeUrl);
        var tabB = await browser.GetAsync(AuthorizeUrl);
        var projectorB = await browser.GetAsync($"/oauth/entra/callback?code=entra-code&state={State(tabB)}");
        var projectorA = await browser.GetAsync($"/oauth/entra/callback?code=entra-code&state={State(tabA)}");

        (await browser.GetAsync($"/oauth/projector/callback?code=code-a&state={State(projectorA)}")).Location.Should().StartWith(ClientRedirect);
        (await browser.GetAsync($"/oauth/projector/callback?code=code-b&state={State(projectorB)}")).Location.Should().StartWith(ClientRedirect);
    }

    [Fact]
    public async Task WithoutTheMicrosoftStep_TheProjectorStepIsCheckedToo()
    {
        using var server = Server(entra: false);
        var sender = new Browser(server);
        var projector = await sender.GetAsync(AuthorizeUrl);
        var callback = $"/oauth/projector/callback?code=projector-code&state={State(projector)}";

        (await new Browser(server).GetAsync(callback)).Status.Should().Be(HttpStatusCode.BadRequest);
        (await sender.GetAsync(callback)).Location.Should().StartWith(ClientRedirect);
    }

    [Fact]
    public async Task SwitchedOff_AcceptsAnyBrowser()
    {
        using var server = Server(sameBrowser: false);
        var entra = await new Browser(server).GetAsync(AuthorizeUrl);
        var projector = await new Browser(server).GetAsync($"/oauth/entra/callback?code=entra-code&state={State(entra)}");
        var done = await new Browser(server).GetAsync($"/oauth/projector/callback?code=projector-code&state={State(projector)}");
        done.Location.Should().StartWith(ClientRedirect);
    }

    [Theory]
    [InlineData("https://projector-mcp.example", "__Host-projector-signin-", true)]
    [InlineData("http://localhost:5180", "projector-signin-", false)]
    public async Task Cookie_IsShortLived_AndClosedToScripts(string publicBaseUrl, string prefix, bool secure)
    {
        using var server = Server(publicBaseUrl: publicBaseUrl);
        var cookie = (await new Browser(server).GetAsync(AuthorizeUrl)).SetCookies.Should().ContainSingle().Subject;

        cookie.Should().StartWith(prefix).And.Contain("max-age=900").And.Contain("path=/").And.Contain("samesite=lax").And.Contain("httponly");
        cookie.Contains("; secure", StringComparison.Ordinal).Should().Be(secure);
        cookie.Should().NotContain("domain=", "a __Host- cookie must not name a domain");
    }

    private static string AuthorizeUrl =>
        "/oauth/authorize?response_type=code&client_id=test&state=client-state&code_challenge=abc&code_challenge_method=S256" +
        $"&redirect_uri={Uri.EscapeDataString(ClientRedirect)}";

    private static string State(Answer answer) => QueryHelpers.ParseQuery(new Uri(answer.Location!).Query)["state"].ToString();

    private WebApplicationFactory<Program> Server(bool entra = true, bool sameBrowser = true, string publicBaseUrl = "https://projector-mcp.example") =>
        _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Projector:PublicBaseUrl", publicBaseUrl);
            b.UseSetting("Projector:EntraClientId", entra ? "entra-client" : "");
            b.UseSetting("Projector:EntraClientSecret", "entra-secret");
            b.UseSetting("Projector:EntraTenantId", entra ? Tenant : "");
            b.UseSetting("Projector:RequireSameBrowserSignIn", sameBrowser ? "true" : "false");
            b.ConfigureServices(services =>
            {
                services.AddHttpClient("EntraToken").ConfigurePrimaryHttpMessageHandler(() => new EntraTokenEndpoint());
                services.AddSingleton<FakeTokenClient>();
                services.RemoveAll<IProjectorTokenClient>();
                services.AddSingleton<IProjectorTokenClient>(sp => sp.GetRequiredService<FakeTokenClient>());
            });
        });

    private sealed record Answer(HttpStatusCode Status, string? Location, string Body, IReadOnlyList<string> SetCookies);

    /// <summary>A cookie jar of its own on the same server: one browser. Follows no redirect.</summary>
    private sealed class Browser(WebApplicationFactory<Program> server)
    {
        private readonly HttpClient _client = server.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost")
        });

        public Dictionary<string, string> Cookies { get; } = [];

        public async Task<Answer> GetAsync(string url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (Cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));
            }

            using var response = await _client.SendAsync(request);
            var set = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
            foreach (var cookie in set)
            {
                var pair = cookie.Split(';')[0].Split('=', 2);
                if (pair[1].Length == 0)
                {
                    Cookies.Remove(pair[0]);
                }
                else
                {
                    Cookies[pair[0]] = pair[1];
                }
            }

            return new Answer(response.StatusCode, response.Headers.Location?.OriginalString, await response.Content.ReadAsStringAsync(), set);
        }
    }

    private sealed class EntraTokenEndpoint : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var idToken = new JwtSecurityTokenHandler().WriteToken(
                new JwtSecurityToken(claims: [new Claim("tid", Tenant), new Claim("oid", User)]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { id_token = idToken }), Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FakeTokenClient : IProjectorTokenClient
    {
        private int _exchanges;

        public int Exchanges => _exchanges;

        public Task<ProjectorTokenResponse> ExchangeAuthorizationCodeAsync(
            string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _exchanges);
            return Task.FromResult(new ProjectorTokenResponse
            {
                AccessToken = "ticket-" + code,
                RefreshToken = "refresh-" + code,
                ExpiresIn = 604800,
                Scope = "allowFullPermissions",
                SoapServiceAuthority = "https://soap.example",
                RestServiceAuthority = "https://rest.example"
            });
        }

        public Task<ProjectorTokenResponse> RefreshAsync(ProjectorConnection connection, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RevokeAsync(ProjectorConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
