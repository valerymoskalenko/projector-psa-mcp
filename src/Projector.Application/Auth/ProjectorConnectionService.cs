using System.Collections.Concurrent;
using Projector.Domain.Auth;
using Projector.Domain.Exceptions;

namespace Projector.Application.Auth;

public sealed class ProjectorConnectionService
{
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(5);

    // One refresh at a time per connection. Projector's refresh token works once: when parallel tool calls all find the
    // ticket expired, the first refresh succeeds and the others would get "Refresh Token not Found". In this process
    // only, which is enough while the server runs as one instance.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshLocks = new(StringComparer.Ordinal);

    private readonly IProjectorConnectionStore _store;
    private readonly IProjectorTokenClient _tokenClient;

    public ProjectorConnectionService(
        IProjectorConnectionStore store,
        IProjectorTokenClient tokenClient)
    {
        _store = store;
        _tokenClient = tokenClient;
    }

    public async Task<ProjectorConnection> RequireConnectionAsync(
        string connectionId,
        string? requiredScope,
        CancellationToken cancellationToken = default)
    {
        var connection = _store.Get(connectionId)
            ?? throw new ProjectorAuthorizationException(
                "No Projector connection for this caller. Reconnect via OAuth.");

        if (connection.IsExpired(RefreshSkew))
        {
            connection = await RefreshConnectionAsync(connection, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(requiredScope) && !connection.HasScope(requiredScope))
        {
            throw new ProjectorAuthorizationException(
                $"The connected Projector user has not granted the required permission '{requiredScope}'.");
        }

        return connection;
    }

    /// <summary>
    /// A connection with a new ticket. <paramref name="connection"/> is the one whose ticket expired or was refused; it
    /// is not changed. When another call has refreshed it in the meantime, its result is returned and Projector is not
    /// asked again.
    /// </summary>
    public async Task<ProjectorConnection> RefreshConnectionAsync(
        ProjectorConnection connection,
        CancellationToken cancellationToken = default)
    {
        var gate = _refreshLocks.GetOrAdd(connection.ConnectionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Gone from the store = revoked in the meantime: storing a new ticket would bring it back.
            var current = _store.Get(connection.ConnectionId)
                ?? throw new ProjectorAuthorizationException(
                    "No Projector connection for this caller. Reconnect via OAuth.");
            if (!string.Equals(current.SessionTicket, connection.SessionTicket, StringComparison.Ordinal)
                && !current.IsExpired(RefreshSkew))
            {
                return current;
            }

            // Not the caller's token: if the client gives up now, Projector has already replaced the refresh token, and
            // an answer that isn't stored would end the connection.
            var token = await _tokenClient.RefreshAsync(current, CancellationToken.None);
            var refreshed = WithToken(current, token);
            _store.Save(refreshed);
            return refreshed;
        }
        finally
        {
            gate.Release();
        }
    }

    public ProjectorConnection CreateFromToken(
        string connectionId,
        ProjectorTokenResponse token,
        string? displayName = null)
    {
        var connection = new ProjectorConnection
        {
            ConnectionId = connectionId,
            SessionTicket = token.AccessToken,
            RefreshToken = token.RefreshToken,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn),
            GrantedScope = token.Scope,
            SoapServiceAuthority = token.SoapServiceAuthority.TrimEnd('/'),
            RestServiceAuthority = token.RestServiceAuthority.TrimEnd('/'),
            DisplayName = displayName
        };
        _store.Save(connection);
        return connection;
    }

    /// <summary>
    /// Upsert Projector tickets for an Entra owner. Reuses the existing connection id when
    /// (tid, oid, account) already exists so reconnect does not violate UX_ProjectorConnections_Owner.
    /// </summary>
    public ProjectorConnection UpsertFromToken(
        string proposedConnectionId,
        ProjectorTokenResponse token,
        string? tenantId,
        string? entraObjectId,
        string? projectorAccountCode,
        string? displayName = null)
    {
        var connectionId = proposedConnectionId;
        if (!string.IsNullOrWhiteSpace(tenantId)
            && !string.IsNullOrWhiteSpace(entraObjectId)
            && !string.IsNullOrWhiteSpace(projectorAccountCode))
        {
            var existing = _store.GetByOwner(tenantId, entraObjectId, projectorAccountCode);
            if (existing is not null)
            {
                connectionId = existing.ConnectionId;
            }
        }

        var connection = new ProjectorConnection
        {
            ConnectionId = connectionId,
            TenantId = tenantId,
            EntraObjectId = entraObjectId,
            ProjectorAccountCode = projectorAccountCode,
            SessionTicket = token.AccessToken,
            RefreshToken = token.RefreshToken,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn),
            GrantedScope = token.Scope,
            SoapServiceAuthority = token.SoapServiceAuthority.TrimEnd('/'),
            RestServiceAuthority = token.RestServiceAuthority.TrimEnd('/'),
            DisplayName = displayName,
            ConnectionStatus = "Active"
        };
        _store.Save(connection);
        return connection;
    }

    public void Save(ProjectorConnection connection) => _store.Save(connection);

    // A copy: the stores hand out shared objects, and a call that still holds the old ticket has to be able to see that
    // it is the old one.
    private static ProjectorConnection WithToken(ProjectorConnection connection, ProjectorTokenResponse token) => new()
    {
        ConnectionId = connection.ConnectionId,
        TenantId = connection.TenantId,
        EntraObjectId = connection.EntraObjectId,
        ProjectorAccountCode = connection.ProjectorAccountCode,
        SessionTicket = token.AccessToken,
        RefreshToken = token.RefreshToken,
        ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn),
        GrantedScope = token.Scope,
        SoapServiceAuthority = token.SoapServiceAuthority.TrimEnd('/'),
        RestServiceAuthority = token.RestServiceAuthority.TrimEnd('/'),
        DisplayName = connection.DisplayName,
        ConnectionStatus = connection.ConnectionStatus,
        EncryptionKeyVersion = connection.EncryptionKeyVersion,
        RowVersion = connection.RowVersion,
        RefreshInProgressUntil = connection.RefreshInProgressUntil
    };
}
