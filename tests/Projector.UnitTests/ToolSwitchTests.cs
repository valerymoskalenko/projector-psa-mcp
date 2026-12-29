using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Projector.Mcp.Server.Auth;
using Projector.Mcp.Server.Hosting;
using Projector.Mcp.Server.Tools;

namespace Projector.UnitTests;

public class ToolSwitchTests : IClassFixture<ProjectorWebApplicationFactory>
{
    private readonly ProjectorWebApplicationFactory _factory;

    public ToolSwitchTests(ProjectorWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData("", "save_booking", "{}", false)]
    [InlineData("save_booking", "save_booking", "{}", true)]
    [InlineData("save_expenses; SAVE_BOOKING", "save_booking", "{}", true)]
    [InlineData("save_booking", "save_timecard", "{}", false)]
    [InlineData("save_booking.create_task", "save_booking", "{}", false)]
    [InlineData("save_booking.create_task", "save_booking", """{"create_task":false}""", false)]
    [InlineData("save_booking.create_task", "save_booking", """{"create_task":"False"}""", false)]
    [InlineData("save_booking.create_task", "save_booking", """{"create_task":null}""", false)]
    [InlineData("save_booking.create_task", "save_booking", """{"create_task":true}""", true)]
    [InlineData("save_booking.create_task", "save_booking", """{"create_task":"true"}""", true)]
    [InlineData("save_booking.create_task", "save_booking", """{"create_task":1}""", true)]
    public void Refusal_FollowsTheSetting(string setting, string tool, string arguments, bool refused) =>
        (ToolSwitchFilter.Refusal(setting, tool, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)) is not null)
            .Should().Be(refused);

    [Fact]
    public void Unknown_FindsTypingMistakes() =>
        ToolSwitchFilter.Unknown("save_booking, save_bookings; save_booking.create_task", ["save_booking", "save_timecard"])
            .Should().Equal("save_bookings");

    [Fact]
    public async Task DisabledTool_IsNotListed_AndACallIsRefused()
    {
        using var server = Server("save_booking");

        var tools = (await McpAsync(server, """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""")).GetProperty("tools");
        var names = tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        names.Should().HaveCount(19).And.NotContain("save_booking").And.Contain("save_timecard");

        var call = await McpAsync(server, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"save_booking","arguments":{}}}""");
        call.GetProperty("isError").GetBoolean().Should().BeTrue();
        call.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("tool_disabled");
    }

    [Fact]
    public async Task CreateTaskSwitch_KeepsTheTool()
    {
        using var server = Server("save_booking.create_task");
        (await McpAsync(server, """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}"""))
            .GetProperty("tools").GetArrayLength().Should().Be(20);
        var call = await McpAsync(server,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"save_booking","arguments":{"create_task":true}}}""");
        call.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("Creating project tasks is switched off");
    }

    [Theory]
    [InlineData("save_expenses", HttpStatusCode.Forbidden)]
    [InlineData("save_booking", HttpStatusCode.Unauthorized)]
    public async Task ReceiptUpload_GoesOffTogetherWithSaveExpenses(string disabled, HttpStatusCode expected)
    {
        using var server = Server(disabled);
        using var form = new MultipartFormDataContent { { new StringContent("not-a-ticket"), "ticket" } };
        (await server.CreateClient().PostAsync("/receipts/upload", form)).StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData("save_booking", "Healthy", "Switched off: save_booking.")]
    [InlineData("save_bookings", "Unhealthy", "names a tool that doesn't exist")]
    public async Task Health_ShowsTheSwitch(string setting, string status, string text)
    {
        // The Projector probe must not go to the internet from a test.
        using var server = Server(setting).WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddHttpClient(ComponentHealth.ProbeClient).ConfigurePrimaryHttpMessageHandler(() => new OkHandler())));
        using var response = await server.CreateClient().GetAsync("/health/components");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var configuration = doc.RootElement.GetProperty("components").GetProperty("configuration");
        configuration.GetProperty("status").GetString().Should().Be(status);
        configuration.GetProperty("description").GetString().Should().Contain(text);
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private WebApplicationFactory<Program> Server(string disabledTools) =>
        _factory.WithWebHostBuilder(b => b.UseSetting("Projector:DisabledTools", disabledTools));

    private static async Task<JsonElement> McpAsync(WebApplicationFactory<Program> server, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", server.Services.GetRequiredService<McpJwtIssuer>().CreateAccessToken("switch-test-connection"));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await server.CreateClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("data:", StringComparison.Ordinal))
            .Select(l => l["data:".Length..].Trim()).LastOrDefault() ?? text;
        return JsonDocument.Parse(json).RootElement.GetProperty("result").Clone();
    }
}
