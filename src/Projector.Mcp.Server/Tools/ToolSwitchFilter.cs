using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Projector.ApiClient;

namespace Projector.Mcp.Server.Tools;

/// <summary>
/// Switches single tools off for everyone without a release: <c>Projector:DisabledTools</c> lists tool names (comma or
/// semicolon separated). A disabled tool is left out of the tool list and a call to it is refused.
/// <c>save_booking.create_task</c> switches off only the creation of project tasks; bookings go on.
/// </summary>
internal static class ToolSwitchFilter
{
    public const string CreateTask = "save_booking.create_task";

    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListFilter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            var disabled = Names(Setting(context.Services));
            if (disabled.Count > 0)
            {
                result.Tools = result.Tools.Where(t => !disabled.Contains(t.Name)).ToList();
            }

            return result;
        };

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CallFilter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (context, cancellationToken) =>
        {
            var problem = Refusal(Setting(context.Services), context.Params?.Name, context.Params?.Arguments);
            if (problem is null)
            {
                return next(context, cancellationToken);
            }

            context.Services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(ToolSwitchFilter))
                .LogWarning("Tool call refused: tool_disabled {Tool}", context.Params?.Name);
            return ValueTask.FromResult(new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { error = "tool_disabled", message = problem }) }]
            });
        };

    /// <summary>Why this call is switched off, or null when it may run.</summary>
    internal static string? Refusal(string? setting, string? tool, IDictionary<string, JsonElement>? arguments)
    {
        var disabled = Names(setting);
        if (disabled.Count == 0 || string.IsNullOrEmpty(tool))
        {
            return null;
        }

        if (disabled.Contains(tool))
        {
            return $"The tool {tool} is switched off on this server. Nothing was read or saved. Do not retry; tell the user.";
        }

        return tool == "save_booking" && disabled.Contains(CreateTask) && AsksForNewTask(arguments)
            ? "Creating project tasks is switched off on this server. Nothing was saved. Book on an existing task, or let the user create the task in Projector."
            : null;
    }

    internal static IReadOnlySet<string> Names(string? setting) =>
        (setting ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names in the setting that match no tool: a switch with a typing mistake switches nothing off.</summary>
    internal static IReadOnlyList<string> Unknown(string? setting, IEnumerable<string> tools) =>
        Names(setting).Except(tools.Append(CreateTask), StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();

    // Anything but a clear "no" counts as asking: this runs before the argument filter has turned "true" into true.
    private static bool AsksForNewTask(IDictionary<string, JsonElement>? arguments) =>
        arguments is not null
        && arguments.TryGetValue("create_task", out var value)
        && value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined)
        && !(value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), "false", StringComparison.OrdinalIgnoreCase));

    private static string? Setting(IServiceProvider? services) =>
        services?.GetService<IOptions<ProjectorOptions>>()?.Value.DisabledTools;
}
