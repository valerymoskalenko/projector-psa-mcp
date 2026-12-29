using FluentAssertions;
using Projector.Application.Auth;
using Projector.Domain.Auth;
using Projector.Domain.Exceptions;

namespace Projector.UnitTests;

/// <summary>Projector's refresh token works once, so parallel calls must share one refresh.</summary>
public class ConnectionRefreshTests
{
    [Fact]
    public async Task ParallelCalls_WithAnExpiredTicket_RefreshOnce()
    {
        var (service, projector, _) = Create(expired: true);

        var calls = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => service.RequireConnectionAsync("c1", null))));

        projector.Refreshes.Should().Be(1);
        calls.Select(c => c.SessionTicket).Distinct().Should().Equal("ticket-2");
    }

    [Fact]
    public async Task ParallelCalls_WhoseTicketWasRefused_RefreshOnce()
    {
        var (service, projector, store) = Create(expired: false);
        var held = store.Get("c1")!;

        var calls = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => service.RefreshConnectionAsync(held))));

        projector.Refreshes.Should().Be(1);
        calls.Select(c => c.SessionTicket).Distinct().Should().Equal("ticket-2");
        held.SessionTicket.Should().Be("ticket-1", "a call has to be able to see that its ticket is the old one");
        store.Get("c1")!.RefreshToken.Should().Be("refresh-2");
    }

    [Fact]
    public async Task NextExpiry_RefreshesAgain_WithTheNewRefreshToken()
    {
        var (service, projector, _) = Create(expired: false);
        var first = await service.RefreshConnectionAsync(await service.RequireConnectionAsync("c1", null));
        var second = await service.RefreshConnectionAsync(first);
        projector.Refreshes.Should().Be(2);
        second.SessionTicket.Should().Be("ticket-3");
    }

    [Fact]
    public async Task ClientGivesUp_TheNewTokensAreStoredAllTheSame()
    {
        var (service, projector, store) = Create(expired: true);
        using var client = new CancellationTokenSource();
        projector.OnRefresh = client.Cancel;

        await service.RequireConnectionAsync("c1", null, client.Token);

        projector.TokenSeen.CanBeCanceled.Should().BeFalse();
        store.Get("c1")!.RefreshToken.Should().Be("refresh-2");
    }

    [Fact]
    public async Task FailedRefresh_DoesNotBlockTheNextCall()
    {
        var (service, projector, _) = Create(expired: true);
        projector.FailNext = true;
        await FluentActions.Awaiting(() => service.RequireConnectionAsync("c1", null)).Should().ThrowAsync<ProjectorApiException>();
        (await service.RequireConnectionAsync("c1", null)).SessionTicket.Should().Be("ticket-2");
    }

    [Fact]
    public async Task RevokedMeanwhile_IsNotBroughtBack()
    {
        var (service, projector, store) = Create(expired: false);
        var held = store.Get("c1")!;
        store.Remove("c1");

        await FluentActions.Awaiting(() => service.RefreshConnectionAsync(held)).Should().ThrowAsync<ProjectorAuthorizationException>();

        projector.Refreshes.Should().Be(0);
        store.Get("c1").Should().BeNull();
    }

    private static (ProjectorConnectionService Service, OneTimeTokens Projector, InMemoryProjectorConnectionStore Store) Create(bool expired)
    {
        var store = new InMemoryProjectorConnectionStore();
        store.Save(new ProjectorConnection
        {
            ConnectionId = "c1",
            TenantId = "tenant",
            EntraObjectId = "user",
            ProjectorAccountCode = "Contoso",
            SessionTicket = "ticket-1",
            RefreshToken = "refresh-1",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(expired ? -1 : 24),
            GrantedScope = "allowFullPermissions",
            SoapServiceAuthority = "https://soap.example",
            RestServiceAuthority = "https://rest.example"
        });
        var projector = new OneTimeTokens();
        return (new ProjectorConnectionService(store, projector), projector, store);
    }

    /// <summary>Like Projector: a refresh token that was used before is not found any more.</summary>
    private sealed class OneTimeTokens : IProjectorTokenClient
    {
        private int _generation = 1;

        public int Refreshes => _generation - 1;

        public bool FailNext { get; set; }

        public Action? OnRefresh { get; set; }

        public CancellationToken TokenSeen { get; private set; }

        public async Task<ProjectorTokenResponse> RefreshAsync(ProjectorConnection connection, CancellationToken cancellationToken = default)
        {
            TokenSeen = cancellationToken;
            OnRefresh?.Invoke();
            var expected = Volatile.Read(ref _generation);
            await Task.Delay(30, cancellationToken);
            if (FailNext)
            {
                FailNext = false;
                throw new ProjectorApiException("Token request failed: ServiceUnavailable.");
            }

            if (connection.RefreshToken != $"refresh-{expected}"
                || Interlocked.CompareExchange(ref _generation, expected + 1, expected) != expected)
            {
                throw new ProjectorApiException("Token request failed: BadRequest. Refresh Token not Found");
            }

            return new ProjectorTokenResponse
            {
                AccessToken = $"ticket-{expected + 1}",
                RefreshToken = $"refresh-{expected + 1}",
                ExpiresIn = 604800,
                Scope = "allowFullPermissions",
                SoapServiceAuthority = "https://soap.example",
                RestServiceAuthority = "https://rest.example"
            };
        }

        public Task<ProjectorTokenResponse> ExchangeAuthorizationCodeAsync(
            string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RevokeAsync(ProjectorConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
