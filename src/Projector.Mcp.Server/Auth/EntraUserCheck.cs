using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Projector.ApiClient;

namespace Projector.Mcp.Server.Auth;

/// <summary>What <c>Projector:EntraUserCheck</c> asks for.</summary>
public enum EntraUserCheckMode
{
    /// <summary>No check (default): the server needs no Microsoft Graph permission.</summary>
    Off,

    /// <summary>Check and write the result to the log; nobody loses access.</summary>
    Log,

    /// <summary>End the connection of a user who is deleted, blocked or whose sessions were revoked.</summary>
    Enforce
}

public enum EntraUserState
{
    /// <summary>The account exists and is enabled.</summary>
    Active,

    /// <summary>The check is off, or this server has no way to ask the user's tenant.</summary>
    NotChecked,

    /// <summary>No definite answer (Graph not reachable, permission missing). The user keeps access.</summary>
    Unknown,

    Deleted,
    Blocked,
    SessionsRevoked
}

/// <summary>An app-only Microsoft Graph token for one tenant; null when the server has no identity there.</summary>
public interface IGraphTokenSource
{
    Task<string?> GetTokenAsync(string tenantId, CancellationToken cancellationToken);
}

/// <summary>
/// The managed identity in the tenant of the Azure subscription, the sign-in app (client id and secret) in its own
/// tenant when that is another one. Both need the Graph application permission <c>User.Read.All</c>.
/// </summary>
internal sealed class GraphTokenSource(IOptions<ProjectorOptions> options) : IGraphTokenSource
{
    private static readonly TokenRequestContext Scope = new(["https://graph.microsoft.com/.default"]);

    // The credentials cache their tokens, so they are kept.
    private readonly ConcurrentDictionary<string, TokenCredential> _credentials = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string?> GetTokenAsync(string tenantId, CancellationToken cancellationToken)
    {
        var o = options.Value;
        TokenCredential credential;
        if (string.Equals(tenantId, o.ManagedIdentityTenantId, StringComparison.OrdinalIgnoreCase))
        {
            credential = _credentials.GetOrAdd(tenantId, _ => KeyVaultSecretsLoader.CreateCredential());
        }
        else if (string.Equals(tenantId, o.EntraTenantId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(o.EntraClientId)
            && !string.IsNullOrWhiteSpace(o.EntraClientSecret))
        {
            credential = _credentials.GetOrAdd(tenantId, id => new ClientSecretCredential(id, o.EntraClientId, o.EntraClientSecret));
        }
        else
        {
            return null;
        }

        return (await credential.GetTokenAsync(Scope, cancellationToken)).Token;
    }
}

/// <summary>
/// Asks Microsoft Graph, when an MCP client renews its token (about once an hour), whether the person behind the
/// connection still has an enabled account. The Entra sign-in itself runs only at the first connect, so without this a
/// person who left keeps access for as long as a client renews. Only a definite answer ends a connection.
/// </summary>
public sealed class EntraUserCheck(
    IOptions<ProjectorOptions> options,
    IGraphTokenSource tokens,
    IHttpClientFactory http,
    ILogger<EntraUserCheck> logger)
{
    public const string HttpClientName = "Graph";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>A setting that is not understood must not end anybody's access: it counts as Off (health shows it).</summary>
    public EntraUserCheckMode Mode => TryMode(options.Value.EntraUserCheck, out var mode) ? mode : EntraUserCheckMode.Off;

    internal static bool TryMode(string? setting, out EntraUserCheckMode mode)
    {
        mode = EntraUserCheckMode.Off;
        return string.IsNullOrWhiteSpace(setting)
            || (Enum.TryParse(setting.Trim(), ignoreCase: true, out mode) && Enum.IsDefined(mode) && !char.IsAsciiDigit(setting.Trim()[0]));
    }

    /// <param name="signedInAt">When this connection was signed in; null for tokens issued before the server kept it.</param>
    public async Task<EntraUserState> CheckAsync(
        string? tenantId, string? objectId, DateTimeOffset? signedInAt, CancellationToken cancellationToken = default)
    {
        if (Mode == EntraUserCheckMode.Off || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId))
        {
            return EntraUserState.NotChecked;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            var token = await tokens.GetTokenAsync(tenantId, limit.Token);
            if (token is null)
            {
                return EntraUserState.NotChecked;
            }

            // Asked in the wrong tenant, Graph answers "not found" for everybody. Never read that as "deleted".
            if (!string.Equals(TenantOf(token), tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Entra user check: the Graph token belongs to another tenant than {TenantId}; check the settings.", tenantId);
                return EntraUserState.Unknown;
            }

            using var response = await SendAsync(
                $"users/{Uri.EscapeDataString(objectId)}?$select=accountEnabled,signInSessionsValidFromDateTime", token, limit.Token);
            var body = await response.Content.ReadAsStringAsync(limit.Token);
            return Read(response.StatusCode, body, signedInAt);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Entra user check: no answer ({Error}); the user keeps access.", ex.GetType().Name);
            return EntraUserState.Unknown;
        }
    }

    /// <summary>For the health check: null when Graph lets this server read users of the tenant, else what is wrong.</summary>
    internal async Task<string?> ProblemAsync(string tenantId, CancellationToken cancellationToken)
    {
        var token = await tokens.GetTokenAsync(tenantId, cancellationToken);
        if (token is null)
        {
            return "no identity to ask this tenant with";
        }

        if (!string.Equals(TenantOf(token), tenantId, StringComparison.OrdinalIgnoreCase))
        {
            return "the identity belongs to another tenant";
        }

        using var response = await SendAsync("users?$top=1&$select=id,accountEnabled", token, cancellationToken);
        return response.StatusCode switch
        {
            HttpStatusCode.OK => null,
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "the Graph application permission User.Read.All is missing",
            _ => $"Graph answers HTTP {(int)response.StatusCode}"
        };
    }

    internal EntraUserState Read(HttpStatusCode status, string body, DateTimeOffset? signedInAt)
    {
        JsonElement json;
        try
        {
            using var doc = JsonDocument.Parse(body);
            json = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            json = default;
        }

        if (status == HttpStatusCode.NotFound
            && json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("error", out var error)
            && error.TryGetProperty("code", out var code)
            && code.GetString() == "Request_ResourceNotFound")
        {
            return EntraUserState.Deleted;
        }

        // accountEnabled is missing when the permission is too small: that is no answer either.
        if (status != HttpStatusCode.OK
            || json.ValueKind != JsonValueKind.Object
            || !json.TryGetProperty("accountEnabled", out var enabled)
            || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            logger.LogWarning("Entra user check: no usable answer (HTTP {Status}); the user keeps access.", (int)status);
            return EntraUserState.Unknown;
        }

        if (enabled.ValueKind == JsonValueKind.False)
        {
            return EntraUserState.Blocked;
        }

        return signedInAt is { } since
            && json.TryGetProperty("signInSessionsValidFromDateTime", out var validFrom)
            && validFrom.ValueKind == JsonValueKind.String
            && validFrom.TryGetDateTimeOffset(out var from)
            && from > since
                ? EntraUserState.SessionsRevoked
                : EntraUserState.Active;
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
    }

    private static string? TenantOf(string token)
    {
        var handler = new JwtSecurityTokenHandler();
        return handler.CanReadToken(token) ? handler.ReadJwtToken(token).Claims.FirstOrDefault(c => c.Type == "tid")?.Value : null;
    }
}
