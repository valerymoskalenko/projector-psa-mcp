using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Projector.Domain.Auth;
using Projector.Mcp.Server.Auth;

namespace Projector.UnitTests;

/// <summary>A blocked or deleted person loses the connection at the next token renewal (invented tenants and users).</summary>
public class EntraUserCheckTests : IClassFixture<ProjectorWebApplicationFactory>
{
    private const string Home = "11111111-1111-1111-1111-111111111111";
    private const string SignIn = "33333333-3333-3333-3333-333333333333";
    private const string User = "22222222-2222-2222-2222-222222222222";
    private const string NotFound = """{"error":{"code":"Request_ResourceNotFound","message":"Resource does not exist"}}""";

    private readonly ProjectorWebApplicationFactory _factory;

    public EntraUserCheckTests(ProjectorWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData(200, """{"accountEnabled":true,"signInSessionsValidFromDateTime":"2026-01-01T00:00:00Z"}""", true)]
    [InlineData(200, """{"accountEnabled":false}""", false)]
    [InlineData(404, NotFound, false)]
    [InlineData(200, """{"accountEnabled":true,"signInSessionsValidFromDateTime":"2026-12-01T00:00:00Z"}""", false)]
    // No definite answer: the person keeps access.
    [InlineData(200, """{"id":"x"}""", true)]
    [InlineData(200, """{"accountEnabled":null}""", true)]
    [InlineData(403, """{"error":{"code":"Authorization_RequestDenied"}}""", true)]
    [InlineData(404, "<html>not found</html>", true)]
    [InlineData(404, """{"error":{"code":"ResourceNotFound"}}""", true)]
    [InlineData(429, "", true)]
    [InlineData(503, "", true)]
    public async Task Renewal_EndsOnlyOnADefiniteAnswer(int status, string body, bool keeps)
    {
        using var server = Server("enforce", new Graph(status, body));
        Connect(server, Home);

        var renewed = await RenewAsync(server, Home, signedInAt: new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));

        renewed.StatusCode.Should().Be(keeps ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        (Store(server).Get("c1") is not null).Should().Be(keeps);
        server.Services.GetRequiredService<Sessions>().Revoked.Should().Be(keeps ? 0 : 1);
        if (!keeps)
        {
            (await renewed.Content.ReadAsStringAsync()).Should().Contain("invalid_grant").And.Contain("Sign in again");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("off")]
    [InlineData("enforced")]
    [InlineData("2")]
    public async Task OffOrNotUnderstood_AsksNobody_AndEndsNothing(string mode)
    {
        var graph = new Graph(404, NotFound);
        using var server = Server(mode, graph);
        Connect(server, Home);
        (await RenewAsync(server, Home)).StatusCode.Should().Be(HttpStatusCode.OK);
        graph.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task LogMode_EndsNothing()
    {
        var graph = new Graph(404, NotFound);
        using var server = Server("log", graph);
        Connect(server, Home);
        (await RenewAsync(server, Home)).StatusCode.Should().Be(HttpStatusCode.OK);
        graph.Requests.Should().ContainSingle().Which.Should().Contain($"/users/{User}?");
        Store(server).Get("c1").Should().NotBeNull();
    }

    [Fact]
    public async Task EachUserIsAskedForInTheirOwnTenant()
    {
        using var server = Server("enforce", new Graph(200, """{"accountEnabled":true}"""));
        Connect(server, Home);
        await RenewAsync(server, Home);
        Connect(server, SignIn);
        await RenewAsync(server, SignIn);
        server.Services.GetRequiredService<Tokens>().Asked.Should().Equal(Home, SignIn);
    }

    [Fact]
    public async Task TokenOfAnotherTenant_IsNeverReadAsDeleted()
    {
        var graph = new Graph(404, NotFound);
        using var server = Server("enforce", graph, tokenTenant: SignIn);
        Connect(server, Home);
        (await RenewAsync(server, Home)).StatusCode.Should().Be(HttpStatusCode.OK);
        graph.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownTenant_AndGraphOutage_KeepAccess()
    {
        using var unknown = Server("enforce", new Graph(404, NotFound), noToken: true);
        Connect(unknown, "44444444-4444-4444-4444-444444444444");
        (await RenewAsync(unknown, "44444444-4444-4444-4444-444444444444")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var outage = Server("enforce", new Graph(0, ""));
        Connect(outage, Home);
        (await RenewAsync(outage, Home)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OldRefreshToken_WithoutASignInTime_IsNotEndedByRevokedSessions()
    {
        using var server = Server("enforce", new Graph(200, """{"accountEnabled":true,"signInSessionsValidFromDateTime":"2026-12-01T00:00:00Z"}"""));
        Connect(server, Home);
        (await RenewAsync(server, Home, signedInAt: null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SignInTime_IsHandedOnToTheNextRefreshToken()
    {
        var at = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        using var server = Server("off", new Graph(200, "{}"));
        Connect(server, Home);
        using var doc = JsonDocument.Parse(await (await RenewAsync(server, Home, at)).Content.ReadAsStringAsync());
        var next = server.Services.GetRequiredService<McpJwtIssuer>().ValidateRefreshToken(doc.RootElement.GetProperty("refresh_token").GetString()!);
        McpJwtIssuer.SignedInAt(next!).Should().Be(at);
    }

    [Theory]
    [InlineData("off", 200, "Healthy", "Off")]
    [InlineData("log", 200, "Healthy", "nobody loses access")]
    [InlineData("enforce", 200, "Healthy", "2 tenant(s)")]
    [InlineData("enforce", 403, "Unhealthy", "User.Read.All is missing")]
    [InlineData("enforced", 200, "Unhealthy", "not off, log or enforce")]
    public async Task Health_ShowsWhetherTheCheckWorks(string mode, int graphStatus, string status, string text)
    {
        using var server = Server(mode, new Graph(graphStatus, """{"value":[]}"""));
        using var response = await server.CreateClient().GetAsync("/health/components");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var users = doc.RootElement.GetProperty("components").GetProperty("entraUsers");
        users.GetProperty("status").GetString().Should().Be(status);
        users.GetProperty("description").GetString().Should().Contain(text);
    }

    private static IProjectorConnectionStore Store(WebApplicationFactory<Program> server) =>
        server.Services.GetRequiredService<IProjectorConnectionStore>();

    private static void Connect(WebApplicationFactory<Program> server, string tenant) => Store(server).Save(new ProjectorConnection
    {
        ConnectionId = "c1",
        TenantId = tenant,
        EntraObjectId = User,
        ProjectorAccountCode = "Contoso",
        SessionTicket = "ticket",
        RefreshToken = "refresh",
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
        GrantedScope = "allowFullPermissions",
        SoapServiceAuthority = "https://soap.example",
        RestServiceAuthority = "https://rest.example"
    });

    private static Task<HttpResponseMessage> RenewAsync(WebApplicationFactory<Program> server, string tenant, DateTimeOffset? signedInAt = null) =>
        server.CreateClient().PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = server.Services.GetRequiredService<McpJwtIssuer>()
                .CreateRefreshToken("c1", tenant, User, "Contoso", signedInAt: signedInAt)
        }));

    private WebApplicationFactory<Program> Server(string mode, Graph graph, string? tokenTenant = null, bool noToken = false) =>
        _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Projector:EntraUserCheck", mode);
            b.UseSetting("Projector:EntraClientId", "sign-in-app");
            b.UseSetting("Projector:EntraTenantId", SignIn);
            b.UseSetting("Projector:ManagedIdentityTenantId", Home);
            b.ConfigureServices(services =>
            {
                var tokens = new Tokens(tokenTenant, noToken);
                services.AddSingleton(tokens);
                services.RemoveAll<IGraphTokenSource>();
                services.AddSingleton<IGraphTokenSource>(tokens);
                services.AddHttpClient(EntraUserCheck.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => graph);
                services.AddHttpClient(Projector.Mcp.Server.Hosting.ComponentHealth.ProbeClient).ConfigurePrimaryHttpMessageHandler(() => new Graph(200, ""));
                services.AddSingleton<Sessions>();
                services.RemoveAll<IProjectorTokenClient>();
                services.AddSingleton<IProjectorTokenClient>(sp => sp.GetRequiredService<Sessions>());
            });
        });

    private sealed class Tokens(string? tenant, bool none) : IGraphTokenSource
    {
        public List<string> Asked { get; } = [];

        public Task<string?> GetTokenAsync(string tenantId, CancellationToken cancellationToken)
        {
            Asked.Add(tenantId);
            return Task.FromResult(none
                ? null
                : new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(claims: [new Claim("tid", tenant ?? tenantId)])));
        }
    }

    private sealed class Graph(int status, string body) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            return status == 0
                ? throw new HttpRequestException("no route")
                : Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Sessions : IProjectorTokenClient
    {
        public int Revoked { get; private set; }

        public Task RevokeAsync(ProjectorConnection connection, CancellationToken cancellationToken = default)
        {
            Revoked++;
            return Task.CompletedTask;
        }

        public Task<ProjectorTokenResponse> ExchangeAuthorizationCodeAsync(
            string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ProjectorTokenResponse> RefreshAsync(ProjectorConnection connection, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
