using System.CommandLine;
using System.Reflection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Projector.Application.Auth;
using Projector.Mcp.Server.Cli;
using Projector.Mcp.Server.Hosting;
using Projector.Mcp.Server.Tools;
using ProjectorMcpHttpHost = Projector.Mcp.Server.ProjectorMcpHttpHost;

// WebApplicationFactory runs under testhost and must reach WebApplication.CreateBuilder.
var underTestHost = string.Equals(
    Assembly.GetEntryAssembly()?.GetName().Name,
    "testhost",
    StringComparison.OrdinalIgnoreCase);

if (underTestHost)
{
    var app = await ProjectorMcpHttpHost.CreateAsync(args);
    await app.RunAsync();
    return 0;
}

var root = new RootCommand("Projector PSA MCP Server — OAuth-only local MCP for Projector Web Services 2.0");

var authCommand = new Command("auth", "Manage local Projector OAuth session (DPAPI cache)");
var loginCommand = new Command("login", "Interactive PKCE login (writes %LOCALAPPDATA%\\ProjectorMcp\\oauth-sessions)");
var forceOption = new Option<bool>("--force") { Description = "Force a fresh browser login" };
loginCommand.Options.Add(forceOption);
loginCommand.SetAction(async (parseResult, ct) =>
{
    var force = parseResult.GetValue(forceOption);
    return await RunWithHostAsync(async sp =>
    {
        var login = sp.GetRequiredService<LocalOAuthLoginService>();
        var connection = await login.LoginAsync(forceLogin: force, openBrowser: true, ct);
        Console.Error.WriteLine($"Logged in. connectionId={connection.ConnectionId} granted={connection.GrantedScope}");
        return 0;
    }, ct);
});
var logoutCommand = new Command("logout", "Revoke and clear the local OAuth cache");
logoutCommand.SetAction(async (_, ct) =>
{
    return await RunWithHostAsync(async sp =>
    {
        var login = sp.GetRequiredService<LocalOAuthLoginService>();
        await login.LogoutAsync(ct);
        Console.Error.WriteLine("Logged out and cleared OAuth cache.");
        return 0;
    }, ct);
});
authCommand.Subcommands.Add(loginCommand);
authCommand.Subcommands.Add(logoutCommand);
root.Subcommands.Add(authCommand);

var toolCommand = new Command("tool", "Run a single MCP tool against the local OAuth cache (JSON on stdout)");
var toolNameArg = new Argument<string>("name") { Description = "Canonical or alias tool name (e.g. list_upcoming_pto)" };
toolCommand.Arguments.Add(toolNameArg);
var toolArgs = new Argument<string[]>("args") { Arity = ArgumentArity.ZeroOrMore };
toolCommand.Arguments.Add(toolArgs);
toolCommand.SetAction(async (parseResult, ct) =>
{
    var name = parseResult.GetValue(toolNameArg)!;
    var cliArgs = parseResult.GetValue(toolArgs) ?? [];
    return await RunWithHostAsync(async sp =>
    {
        var runner = sp.GetRequiredService<ToolCliRunner>();
        return await runner.RunAsync(name, cliArgs, ct);
    }, ct);
});
root.Subcommands.Add(toolCommand);

var pwsCommand = new Command("pws", "Dev only (Development environment): POST a raw PWS request body (file) with the local OAuth session and print the response XML. PwsGet*/PwsSearch* methods; expense document saves and deletes need --write");
var pwsMethodArg = new Argument<string>("method") { Description = "PWS method, e.g. PwsSearchProjects" };
var pwsBodyArg = new Argument<string>("body-file") { Description = "XML file with <pws:Method>…</pws:Method>; {{ticket}} is replaced by the session ticket" };
var pwsWriteOption = new Option<bool>("--write") { Description = "Allow PwsSaveExpenseDocument, PwsDeleteExpenseDocument and PwsDeleteDocument (sent once, never retried)" };
pwsCommand.Arguments.Add(pwsMethodArg);
pwsCommand.Arguments.Add(pwsBodyArg);
pwsCommand.Options.Add(pwsWriteOption);
pwsCommand.SetAction(async (parseResult, ct) =>
{
    var method = parseResult.GetValue(pwsMethodArg)!;
    var bodyFile = parseResult.GetValue(pwsBodyArg)!;
    var allowWrite = parseResult.GetValue(pwsWriteOption);
    return await RunWithHostAsync(async sp =>
    {
        var runner = sp.GetRequiredService<PwsCliRunner>();
        return await runner.RunAsync(method, bodyFile, allowWrite, ct);
    }, ct);
});
root.Subcommands.Add(pwsCommand);

var uploadCommand = new Command("upload-receipt", "Dev only (Development environment): upload one file into a Projector document folder (e.g. the receipt pool from PwsGetFolder UserReceiptPoolFolder) and print the JSON answer with the DocumentRefUid");
var uploadFileArg = new Argument<string>("file") { Description = "File to upload" };
var uploadFolderArg = new Argument<string>("folder-uid") { Description = "FolderUid from PwsGetFolder" };
uploadCommand.Arguments.Add(uploadFileArg);
uploadCommand.Arguments.Add(uploadFolderArg);
uploadCommand.SetAction(async (parseResult, ct) =>
{
    var file = parseResult.GetValue(uploadFileArg)!;
    var folderUid = parseResult.GetValue(uploadFolderArg)!;
    return await RunWithHostAsync(async sp =>
    {
        var runner = sp.GetRequiredService<PwsCliRunner>();
        return await runner.RunUploadAsync(file, folderUid, ct);
    }, ct);
});
root.Subcommands.Add(uploadCommand);

var asmxCommand = new Command("asmx", "Dev only (Development environment): POST a legacy (ASMX) report or export request with the local OAuth session and print the response XML. Read methods only; SubmitReportSpec and SubmitOlapGinsuExport need --run");
var asmxMethodArg = new Argument<string>("method") { Description = "Legacy method, e.g. GetReportStatus or ExportProjectList" };
var asmxParamsArg = new Argument<string>("params-file") { Description = "XML file with the parameter elements, e.g. <data:MaxRowsToReturn>10</data:MaxRowsToReturn>; may be empty" };
var asmxRunOption = new Option<bool>("--run") { Description = "Allow a method that starts a report run or an export batch" };
asmxCommand.Arguments.Add(asmxMethodArg);
asmxCommand.Arguments.Add(asmxParamsArg);
asmxCommand.Options.Add(asmxRunOption);
asmxCommand.SetAction(async (parseResult, ct) =>
{
    var method = parseResult.GetValue(asmxMethodArg)!;
    var paramsFile = parseResult.GetValue(asmxParamsArg)!;
    var allowRun = parseResult.GetValue(asmxRunOption);
    return await RunWithHostAsync(async sp =>
    {
        var runner = sp.GetRequiredService<PwsCliRunner>();
        return await runner.RunAsmxAsync(method, paramsFile, allowRun, ct);
    }, ct);
});
root.Subcommands.Add(asmxCommand);

var serveCommand = new Command("serve", "Run the MCP server");
var stdioOption = new Option<bool>("--stdio") { Description = "Serve over stdio (logs on stderr)" };
var httpOption = new Option<bool>("--http") { Description = "Serve Streamable HTTP on 127.0.0.1:5180" };
serveCommand.Options.Add(stdioOption);
serveCommand.Options.Add(httpOption);
serveCommand.SetAction(async (parseResult, ct) =>
{
    var stdio = parseResult.GetValue(stdioOption);
    var http = parseResult.GetValue(httpOption);
    if (!stdio && !http)
    {
        http = true;
    }

    if (stdio && http)
    {
        Console.Error.WriteLine("Choose either --stdio or --http, not both.");
        return 1;
    }

    if (stdio)
    {
        return await RunStdioAsync(ct);
    }

    var app = await ProjectorMcpHttpHost.CreateAsync(cancellationToken: ct);
    await app.RunAsync(ct);
    return 0;
});
root.Subcommands.Add(serveCommand);

root.SetAction(async (parseResult, ct) =>
{
    // App Service / bare `dotnet Projector.Mcp.Server.dll` has no args — default to HTTP MCP.
    Console.Error.WriteLine("No command specified; starting HTTP MCP server (serve --http).");
    var app = await ProjectorMcpHttpHost.CreateAsync(cancellationToken: ct);
    await app.RunAsync(ct);
    return 0;
});

return await root.Parse(args).InvokeAsync();

static async Task<int> RunWithHostAsync(Func<IServiceProvider, Task<int>> action, CancellationToken ct)
{
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = [],
        EnvironmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development"
    });
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    await ProjectorMcpHttpHost.ConfigureServicesAsync(builder.Services, builder.Configuration, builder.Environment);
    using var host = builder.Build();
    return await action(host.Services);
}

static async Task<int> RunStdioAsync(CancellationToken ct)
{
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        EnvironmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development"
    });
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    await ProjectorMcpHttpHost.ConfigureServicesAsync(builder.Services, builder.Configuration, builder.Environment);

    builder.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = ServerVersion.Name, Version = ServerVersion.Current };
        })
        .WithStdioServerTransport()
        .WithToolsFromAssembly()
        .WithRequestFilters(filters => filters.AddCallToolFilter(ToolCallLogFilter.Filter).AddCallToolFilter(CopilotToolNameFilter.Filter).AddCallToolFilter(ReportAccessFilter.CallFilter).AddCallToolFilter(ToolSwitchFilter.CallFilter).AddCallToolFilter(ToolArgumentFilter.Filter).AddListToolsFilter(ReportAccessFilter.ListFilter).AddListToolsFilter(ToolSwitchFilter.ListFilter))
        .WithResourcesFromAssembly()
        .WithPromptsFromAssembly();

    var host = builder.Build();
    await host.RunAsync(ct);
    return 0;
}

/// <summary>Marker for WebApplicationFactory / test discovery.</summary>
public partial class Program;
