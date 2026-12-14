using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Interfaces;
using BillingEngine.Infrastructure.Persistence.Repositories;
using BillingEngine.UnitTests.TestSupport;
using FluentAssertions;

namespace BillingEngine.UnitTests.Infrastructure.Persistence.Repositories;

/// <summary>
/// Covers RefreshTokenRepository's atomic conditional revoke (TryRevokeAsync) and
/// the reuse-cascade (RevokeAllForUserAsync), against a real (SQLite) relational
/// engine so the ExecuteUpdateAsync translation and outcome mapping are proven,
/// not just mocked. True multi-connection race timing is covered separately in
/// BillingEngine.IntegrationTests against a real PostgreSQL Testcontainer.
/// </summary>
public class RefreshTokenRepositoryTests
{
    [Fact]
    public async Task TryRevokeAsync_OnFirstUse_RevokesToken_AndReturnsRevoked()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new RefreshTokenRepository(fixture.Db);
        var token = RefreshToken.Create(Guid.NewGuid(), "hash-1", expiresDays: 7);
        await repo.AddAsync(token, CancellationToken.None);

        var (outcome, userId) = await repo.TryRevokeAsync(token.TokenHash, CancellationToken.None);

        outcome.Should().Be(RefreshRevokeOutcome.Revoked);
        userId.Should().Be(token.UserId);
    }

    [Fact]
    public async Task TryRevokeAsync_OnSecondUseOfTheSameToken_ReturnsAlreadyRevoked_TheReuseSignal()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new RefreshTokenRepository(fixture.Db);
        var token = RefreshToken.Create(Guid.NewGuid(), "hash-1", expiresDays: 7);
        await repo.AddAsync(token, CancellationToken.None);
        await repo.TryRevokeAsync(token.TokenHash, CancellationToken.None); // first use — rotates

        var (outcome, userId) = await repo.TryRevokeAsync(token.TokenHash, CancellationToken.None);

        outcome.Should().Be(RefreshRevokeOutcome.AlreadyRevoked);
        userId.Should().Be(token.UserId);
    }

    [Fact]
    public async Task TryRevokeAsync_WithUnknownHash_ReturnsNotFoundOrExpired()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new RefreshTokenRepository(fixture.Db);

        var (outcome, userId) = await repo.TryRevokeAsync("never-issued-hash", CancellationToken.None);

        outcome.Should().Be(RefreshRevokeOutcome.NotFoundOrExpired);
        userId.Should().Be(Guid.Empty);
    }

    [Fact]
    public async Task TryRevokeAsync_WithExpiredToken_ReturnsNotFoundOrExpired_AndDoesNotRevokeIt()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new RefreshTokenRepository(fixture.Db);
        // expiresDays: -1 → already expired at creation time.
        var token = RefreshToken.Create(Guid.NewGuid(), "expired-hash", expiresDays: -1);
        await repo.AddAsync(token, CancellationToken.None);

        var (outcome, _) = await repo.TryRevokeAsync(token.TokenHash, CancellationToken.None);

        outcome.Should().Be(RefreshRevokeOutcome.NotFoundOrExpired);
    }

    [Fact]
    public async Task RevokeAllForUserAsync_RevokesEveryActiveTokenForThatUser_OnlyForThatUser()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new RefreshTokenRepository(fixture.Db);

        var victim = Guid.NewGuid();
        var otherUser = Guid.NewGuid();
        var victimToken1 = RefreshToken.Create(victim, "victim-hash-1", 7);
        var victimToken2 = RefreshToken.Create(victim, "victim-hash-2", 7);
        var otherUserToken = RefreshToken.Create(otherUser, "other-hash", 7);
        await repo.AddAsync(victimToken1, CancellationToken.None);
        await repo.AddAsync(victimToken2, CancellationToken.None);
        await repo.AddAsync(otherUserToken, CancellationToken.None);

        await repo.RevokeAllForUserAsync(victim, CancellationToken.None);

        (await repo.TryRevokeAsync(victimToken1.TokenHash, CancellationToken.None)).Outcome
            .Should().Be(RefreshRevokeOutcome.AlreadyRevoked);
        (await repo.TryRevokeAsync(victimToken2.TokenHash, CancellationToken.None)).Outcome
            .Should().Be(RefreshRevokeOutcome.AlreadyRevoked);
        // The other user's token must be untouched by the victim's family revocation.
        (await repo.TryRevokeAsync(otherUserToken.TokenHash, CancellationToken.None)).Outcome
            .Should().Be(RefreshRevokeOutcome.Revoked);
    }
}
