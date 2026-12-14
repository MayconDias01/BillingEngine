using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Enums;
using BillingEngine.Domain.Interfaces;
using BillingEngine.Domain.ValueObjects;
using BillingEngine.Infrastructure.Persistence;
using BillingEngine.Infrastructure.Persistence.Repositories;
using BillingEngine.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using BillingEntity = BillingEngine.Domain.Entities.Billing;

namespace BillingEngine.IntegrationTests.Billing;

/// <summary>
/// Proves, against a real PostgreSQL instance (not SQLite, not a mock), the two
/// behaviors that genuinely depend on PostgreSQL semantics:
///   - BillingRepository.AddIfAbsentByIdempotencyKeyAsync's unique-violation catch,
///     which inspects the concrete Npgsql.PostgresException/SQLSTATE 23505 — a
///     SQLite constraint violation is a different exception type, so this path can
///     only be proven here.
///   - RefreshTokenRepository.TryRevokeAsync's atomic conditional UPDATE under true
///     concurrent access from two separate connections/DbContexts, racing for real
///     (not just called twice sequentially on one context, as the SQLite unit tests do).
/// </summary>
[Collection("Integration")]
public sealed class PostgresRepositoryConcurrencyTests : IAsyncLifetime
{
    private readonly InfrastructureFixture _infrastructure;

    public PostgresRepositoryConcurrencyTests(InfrastructureFixture infrastructure) =>
        _infrastructure = infrastructure;

    public async Task InitializeAsync()
    {
        using var db = NewDbContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private AppDbContext NewDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_infrastructure.PostgresConnectionString)
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task AddIfAbsentByIdempotencyKeyAsync_WithTwoConcurrentCallers_OnlyOneWins()
    {
        // Two separate DbContexts/connections — a true race, not a sequential call
        // on one context like the SQLite unit test exercises.
        using var dbA = NewDbContext();
        using var dbB = NewDbContext();
        var reposA = new BillingRepository(dbA);
        var reposB = new BillingRepository(dbB);

        var subscriptionId = Guid.NewGuid();
        var idempotencyKey = $"billing:{subscriptionId}:{DateTime.UtcNow:yyyyMMdd}";
        var billingA = BillingEntity.Create(
            subscriptionId, 10m, "BRL", DateTime.UtcNow, idempotencyKey, PaymentGateway.Fake);
        var billingB = BillingEntity.Create(
            subscriptionId, 10m, "BRL", DateTime.UtcNow, idempotencyKey, PaymentGateway.Fake);

        var results = await Task.WhenAll(
            reposA.AddIfAbsentByIdempotencyKeyAsync(billingA, CancellationToken.None),
            reposB.AddIfAbsentByIdempotencyKeyAsync(billingB, CancellationToken.None));

        results.Should().ContainSingle(r => r == true);
        results.Should().ContainSingle(r => r == false);

        using var verifyDb = NewDbContext();
        var count = await verifyDb.Billings.CountAsync(b => b.IdempotencyKey == idempotencyKey);
        count.Should().Be(1); // exactly one row made it in, despite the race
    }

    [Fact]
    public async Task TryRevokeAsync_WithTwoConcurrentCallersOnTheSameToken_OnlyOneGetsRevoked()
    {
        using (var seedDb = NewDbContext())
        {
            await new RefreshTokenRepository(seedDb).AddAsync(
                RefreshToken.Create(Guid.NewGuid(), "race-hash", expiresDays: 7), CancellationToken.None);
        }

        using var dbA = NewDbContext();
        using var dbB = NewDbContext();
        var reposA = new RefreshTokenRepository(dbA);
        var reposB = new RefreshTokenRepository(dbB);

        var results = await Task.WhenAll(
            reposA.TryRevokeAsync("race-hash", CancellationToken.None),
            reposB.TryRevokeAsync("race-hash", CancellationToken.None));

        results.Should().ContainSingle(r => r.Outcome == RefreshRevokeOutcome.Revoked);
        results.Should().ContainSingle(r => r.Outcome == RefreshRevokeOutcome.AlreadyRevoked);
    }
}
