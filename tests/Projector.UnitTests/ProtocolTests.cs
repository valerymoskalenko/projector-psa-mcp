using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Projector.Domain.Exceptions;
using Projector.Mcp.Server;
using Projector.Mcp.Server.Cli;
using Projector.Mcp.Server.Tools;

namespace Projector.UnitTests;

public class ProtocolTests : IClassFixture<ProjectorWebApplicationFactory>
{
    private readonly ProjectorWebApplicationFactory _factory;

    public ProtocolTests(ProjectorWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void AgentTools_ToError_SetsIsErrorPayload()
    {
        var result = AgentTools.ToError(new ArgumentException("bad arg"));
        result.IsError.Should().BeTrue();
        var text = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Single().Text;
        using var doc = JsonDocument.Parse(text!);
        doc.RootElement.GetProperty("error").GetString().Should().Be("invalid_argument");
        doc.RootElement.GetProperty("message").GetString().Should().Contain("bad arg");
    }

    [Fact]
    public void AgentTools_ToError_ProjectorApiUsesErrorCode()
    {
        var result = AgentTools.ToError(new ProjectorApiException("missing", "AtLeastOneItemNotFound"));
        var text = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Single().Text;
        using var doc = JsonDocument.Parse(text!);
        doc.RootElement.GetProperty("error").GetString().Should().Be("AtLeastOneItemNotFound");
    }

    [Theory]
    [InlineData("ViewPermissionDenied")]
    [InlineData("AccessPermissionDenied")]
    public void AgentTools_ToError_PermissionDenied_SaysDoNotRetry(string projectorCode)
    {
        var result = AgentTools.ToError(new ProjectorApiException("You do not have permission to view this item.", projectorCode));
        var text = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Single().Text;
        using var doc = JsonDocument.Parse(text!);
        doc.RootElement.GetProperty("error").GetString().Should().Be("projector_permission_denied");
        doc.RootElement.GetProperty("message").GetString().Should()
            .Contain(projectorCode).And.Contain("do not retry").And.Contain("administrator");
    }

    [Fact]
    public void ToolCliRunner_ParseArgs_SupportsResourceId()
    {
        var map = ToolCliRunner.ParseArgs(["--resource-id", "10001", "--start-date", "2026-09-01"]);
        map["resource_id"].Should().Be("10001");
        map["start_date"].Should().Be("2026-09-01");
    }

    [Fact]
    public async Task Http_Mcp_WithoutAuth_Returns401WithWwwAuthenticate()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Http_Mcp_InvalidOrigin_Returns403()
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Invalid Origin");
    }

    [Fact]
    public async Task AuthorizationServerMetadata_AdvertisesRegistrationEndpoint()
    {
        var client = _factory.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/.well-known/oauth-authorization-server"));
        doc.RootElement.GetProperty("registration_endpoint").GetString().Should().EndWith("/oauth/register");
        doc.RootElement.GetProperty("code_challenge_methods_supported")[0].GetString().Should().Be("S256");
    }

    [Theory]
    [InlineData("https://claude.ai/api/mcp/auth_callback")]
    [InlineData("http://localhost:3118/callback")]
    [InlineData("http://127.0.0.1:33418")]
    public async Task Register_AllowlistedRedirect_Returns201WithClientId(string redirectUri)
    {
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { client_name = "Test", redirect_uris = new[] { redirectUri } });
        var response = await client.PostAsync("/oauth/register", new StringContent(body, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("client_id").GetString().Should().StartWith("mcp-");
        doc.RootElement.GetProperty("token_endpoint_auth_method").GetString().Should().Be("none");
        doc.RootElement.GetProperty("redirect_uris")[0].GetString().Should().Be(redirectUri);
    }

    [Fact]
    public async Task Register_UnknownRedirect_Returns400()
    {
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { redirect_uris = new[] { "https://evil.example/callback" } });
        var response = await client.PostAsync("/oauth/register", new StringContent(body, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("invalid_redirect_uri");
    }

    [Fact]
    public async Task Http_Initialize_AdvertisesTools_AndToolsListReturnsThem()
    {
        var client = _factory.CreateClient();
        var token = _factory.Services.GetRequiredService<Projector.Mcp.Server.Auth.McpJwtIssuer>()
            .CreateAccessToken("protocol-test-connection");

        var init = await PostMcpAsync(client, token,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"protocol-test","version":"1.0"}}}""");
        init.GetProperty("result").GetProperty("capabilities").TryGetProperty("tools", out _)
            .Should().BeTrue("clients such as VS Code only call tools/list when initialize advertises tools");

        var list = await PostMcpAsync(client, token, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        // Development opens get_report to everyone (Projector:GetReportUsers = *).
        list.GetProperty("result").GetProperty("tools").GetArrayLength().Should().Be(20);
    }

    [Fact]
    public async Task ToolsList_MarksReceiptContentAsBase64File_ForCowork()
    {
        // Copilot Cowork turns a string with contentEncoding base64 into a workspace file input.
        var client = _factory.CreateClient();
        var token = _factory.Services.GetRequiredService<Projector.Mcp.Server.Auth.McpJwtIssuer>()
            .CreateAccessToken("protocol-test-connection");
        var tools = (await PostMcpAsync(client, token, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}"""))
            .GetProperty("result").GetProperty("tools");
        var save = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "save_expenses");
        var receipt = save.GetProperty("inputSchema").GetProperty("properties").GetProperty("cards")
            .GetProperty("items").GetProperty("properties").GetProperty("receipt");
        var file = receipt.GetProperty("properties").GetProperty("content_base64");
        file.GetProperty("contentEncoding").GetString().Should().Be("base64");
        file.GetProperty("type").GetString().Should().Be("string");
        file.GetProperty("description").GetString().Should().Contain("Cowork");
        receipt.GetProperty("properties").GetProperty("file_name").GetProperty("type").ValueKind
            .Should().Be(JsonValueKind.Array, "only the file content parameter changes");
    }

    [Fact]
    public async Task GetReport_IsListedAndCallableOnlyForTheUsersInTheSetting()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Projector:GetReportUsers", "oid-allowed"));
        var client = factory.CreateClient();
        var issuer = factory.Services.GetRequiredService<Projector.Mcp.Server.Auth.McpJwtIssuer>();
        const string listRequest = """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""";
        const string callRequest = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_report","arguments":{}}}""";

        var allowed = issuer.CreateAccessToken("protocol-test-connection", tenantId: "tenant", entraObjectId: "oid-allowed");
        var allowedTools = (await PostMcpAsync(client, allowed, listRequest)).GetProperty("result").GetProperty("tools");
        allowedTools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Contain("get_report");

        var other = issuer.CreateAccessToken("protocol-test-connection", tenantId: "tenant", entraObjectId: "oid-other");
        var otherTools = (await PostMcpAsync(client, other, listRequest)).GetProperty("result").GetProperty("tools");
        otherTools.GetArrayLength().Should().Be(19);
        otherTools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().NotContain("get_report");

        var refused = (await PostMcpAsync(client, other, callRequest)).GetProperty("result");
        refused.GetProperty("isError").GetBoolean().Should().BeTrue();
        refused.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("unknown_tool");
    }

    private static async Task<JsonElement> PostMcpAsync(HttpClient client, string token, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        // Streamable HTTP may answer as SSE ("data: {...}") or plain JSON.
        var json = text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("data:", StringComparison.Ordinal))
            .Select(l => l["data:".Length..].Trim()).LastOrDefault() ?? text;
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Theory]
    [InlineData("https://mcp.example.com", true)]
    [InlineData("http://localhost:5180", false)]
    public async Task EveryAnswer_CarriesTheSecurityHeaders(string publicBaseUrl, bool hsts)
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Projector:PublicBaseUrl", publicBaseUrl));
        var client = factory.CreateClient();
        var answers = new[]
        {
            await client.GetAsync("/health"),
            await client.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"))
        };

        answers[1].StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var answer in answers)
        {
            answer.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
            answer.Headers.GetValues("X-Frame-Options").Should().Equal("DENY");
            answer.Headers.GetValues("Content-Security-Policy").Should().Equal("frame-ancestors 'none'");
            answer.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");
            answer.Headers.Contains("Strict-Transport-Security").Should().Be(hsts);
        }
    }

    [Fact]
    public void LogText_KeepsOneLine_WithoutControlCharacters()
    {
        Projector.Mcp.Server.Hosting.LogText.Clean("a\r\nTool call ok\u001b[31m\u2028b").Should().Be("a  Tool call ok [31m b");
        Projector.Mcp.Server.Hosting.LogText.Clean(null).Should().BeEmpty();
        Projector.Mcp.Server.Hosting.LogText.Clean(new string('x', 5000)).Should().HaveLength(Projector.Mcp.Server.Hosting.LogText.MaxLength);
        ToolCallLogFilter.ClientName(null, null, "agent\nfake line").Should().Be("ua:agent fake line");
    }

    [Fact]
    public async Task Health_ReturnsOk_AndTheServerVersion()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("status").GetString().Should().Be("ok");
        body.GetProperty("version").GetString().Should().Be(Projector.Mcp.Server.Hosting.ServerVersion.Current);
    }

    [Fact]
    public async Task Health_LinksToComponents_WithoutRunningThem()
    {
        using var factory = WithProjectorProbe(HttpStatusCode.OK);
        var client = factory.CreateClient();
        var body = JsonDocument.Parse(await client.GetStringAsync("/health")).RootElement;
        body.GetProperty("components").GetString().Should().Be("/health/components");
        factory.Services.GetRequiredService<Projector.Mcp.Server.Hosting.ComponentHealthRunner>().Runs.Should().Be(0);
    }

    [Fact]
    public async Task HealthComponents_ReportsEveryComponent_AndSharesOneRun()
    {
        using var factory = WithProjectorProbe(HttpStatusCode.OK);
        var client = factory.CreateClient();
        var response = await client.GetAsync("/health/components");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("status").GetString().Should().Be("Healthy");
        body.GetProperty("cached").GetBoolean().Should().BeFalse();
        var components = body.GetProperty("components");
        components.EnumerateObject().Select(p => p.Name).Should()
            .BeEquivalentTo("service", "configuration", "sql", "keyVault", "projector", "entraUsers", "appInsights");
        components.GetProperty("projector").GetProperty("description").GetString().Should().Contain("HTTP 200");

        var again = JsonDocument.Parse(await client.GetStringAsync("/health/components")).RootElement;
        again.GetProperty("cached").GetBoolean().Should().BeTrue();
        factory.Services.GetRequiredService<Projector.Mcp.Server.Hosting.ComponentHealthRunner>().Runs.Should().Be(1);
    }

    [Fact]
    public async Task HealthComponents_ProjectorDown_Returns503()
    {
        using var factory = WithProjectorProbe(HttpStatusCode.BadGateway);
        var response = await factory.CreateClient().GetAsync("/health/components");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("status").GetString().Should().Be("Unhealthy");
        body.GetProperty("components").GetProperty("projector").GetProperty("status").GetString().Should().Be("Unhealthy");
    }

    /// <summary>The Projector probe answers with <paramref name="status"/> instead of going to the internet.</summary>
    private WebApplicationFactory<Program> WithProjectorProbe(HttpStatusCode status) =>
        _factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddHttpClient(Projector.Mcp.Server.Hosting.ComponentHealth.ProbeClient)
                .ConfigurePrimaryHttpMessageHandler(() => new FixedStatusHandler(status))));

    private sealed class FixedStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    [Fact]
    public async Task Root_And_Initialize_ReportTheSameVersion()
    {
        var client = _factory.CreateClient();
        var root = JsonDocument.Parse(await client.GetStringAsync("/")).RootElement;
        root.GetProperty("version").GetString().Should().Be(Projector.Mcp.Server.Hosting.ServerVersion.Current);

        var token = _factory.Services.GetRequiredService<Projector.Mcp.Server.Auth.McpJwtIssuer>()
            .CreateAccessToken("protocol-test-connection");
        var init = await PostMcpAsync(client, token,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"protocol-test","version":"1.0"}}}""");
        init.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString()
            .Should().Be(Projector.Mcp.Server.Hosting.ServerVersion.Current);
    }
}

/// <summary>In-memory HTTP host for protocol checks (no live Projector / no Key Vault).</summary>
public sealed class ProjectorWebApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting(WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.UseSetting("Projector:KeyVaultUri", "");
        builder.UseSetting("Projector:AccountCode", "Contoso");
        builder.UseSetting("Projector:ClientId", "protocol-test-client");
        builder.UseSetting("Projector:ClientSecret", "protocol-test-secret");
    }
}
