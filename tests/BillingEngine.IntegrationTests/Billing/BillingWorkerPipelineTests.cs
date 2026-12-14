using BillingEngine.Application.DTOs;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Enums;
using BillingEngine.Domain.Events;
using BillingEngine.Domain.ValueObjects;
using BillingEngine.Infrastructure.DependencyInjection;
using BillingEngine.Infrastructure.Persistence;
using BillingEngine.Infrastructure.Persistence.Repositories;
using BillingEngine.IntegrationTests.Fixtures;
using BillingEngine.Worker.Consumers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using BillingEntity = BillingEngine.Domain.Entities.Billing;

namespace BillingEngine.IntegrationTests.Billing;

/// <summary>
/// Hosts the real Worker DI pipeline (same AddInfrastructure(..., consumer) call as
/// BillingEngine.Worker's Program.cs) against a real RabbitMQ + PostgreSQL + Redis,
/// and publishes BillingRequested through the real IMessageBus/RabbitMqMessageBus —
/// proving the actual broker wiring, not a mocked one. IPaymentGateway is swapped for
/// a counting spy so "duplicate message processing" (same event delivered twice) can
/// assert the gateway was charged exactly once.
/// </summary>
[Collection("Integration")]
public sealed class BillingWorkerPipelineTests : IAsyncLifetime
{
    private readonly InfrastructureFixture _infrastructure;
    private IHost _host = null!;
    private IPaymentGateway _gatewaySpy = null!;

    public BillingWorkerPipelineTests(InfrastructureFixture infrastructure) => _infrastructure = infrastructure;

    public async Task InitializeAsync()
    {
        _gatewaySpy = Substitute.For<IPaymentGateway>();
        _gatewaySpy.ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayResult(true, Guid.NewGuid().ToString(), null, null, FailureType.Transient));

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _infrastructure.PostgresConnectionString,
            ["Redis:ConnectionString"] = _infrastructure.RedisConnectionString,
            ["RabbitMQ:Host"] = $"rabbitmq://{_infrastructure.RabbitMqHost}:{_infrastructure.RabbitMqPort}",
            ["RabbitMQ:Username"] = _infrastructure.RabbitMqUsername,
            ["RabbitMQ:Password"] = _infrastructure.RabbitMqPassword,
            ["Encryption:Key"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        });

        // Same call the real Worker makes — registers BillingRequestedConsumer on the bus.
        builder.Services.AddInfrastructure(
            builder.Configuration,
            x => x.AddConsumer<BillingRequestedConsumer>());
        // Overrides FakePaymentGateway with our counting spy — the last registration wins.
        builder.Services.AddSingleton(_gatewaySpy);

        _host = builder.Build();
        using (var scope = _host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<(Subscription Subscription, BillingEntity Billing)> SeedBillingAsync()
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var plan = Plan.Create("Pro", 50m, "BRL", new BillingCycle(30));
        db.Plans.Add(plan);
        var subscription = Subscription.Create(
            Guid.NewGuid(), plan.Id, PaymentGateway.Fake, "cus_1", "pm_1");
        db.Subscriptions.Add(subscription);
        var idempotencyKey = $"billing:{subscription.Id}:{Guid.NewGuid():N}";
        var billing = BillingEntity.Create(
            subscription.Id, plan.Price, plan.Currency, subscription.NextBillingDate,
            idempotencyKey, subscription.Gateway);
        db.Billings.Add(billing);
        await db.SaveChangesAsync();

        return (subscription, billing);
    }

    private async Task<BillingStatus> PollBillingStatusAsync(Guid billingId, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            using var scope = _host.Services.CreateScope();
            var billings = new BillingRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            var billing = await billings.GetByIdAsync(billingId, CancellationToken.None);
            if (billing is { Status: BillingStatus.Paid or BillingStatus.Failed })
                return billing.Status;

            await Task.Delay(200, CancellationToken.None);
        }
        throw new TimeoutException($"Billing {billingId} did not reach a terminal status within {timeout}.");
    }

    [Fact]
    public async Task Publishing_BillingRequested_OverRealRabbitMq_DrivesTheConsumer_ToPaid()
    {
        var (_, billing) = await SeedBillingAsync();

        using (var scope = _host.Services.CreateScope())
        {
            var messageBus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
            await messageBus.PublishAsync(
                new BillingRequested(billing.SubscriptionId, billing.IdempotencyKey, DateTime.UtcNow),
                CancellationToken.None);
        }

        var status = await PollBillingStatusAsync(billing.Id, TimeSpan.FromSeconds(15));

        status.Should().Be(BillingStatus.Paid);
        await _gatewaySpy.Received(1).ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Publishing_TheSameBillingRequestedEvent_Twice_ChargesTheGatewayOnlyOnce()
    {
        var (_, billing) = await SeedBillingAsync();
        var message = new BillingRequested(billing.SubscriptionId, billing.IdempotencyKey, DateTime.UtcNow);

        using (var scope = _host.Services.CreateScope())
        {
            var messageBus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
            // Simulates RabbitMQ/MassTransit redelivering the same logical billing
            // request — e.g. a requeue after a transient consumer crash.
            await messageBus.PublishAsync(message, CancellationToken.None);
            await messageBus.PublishAsync(message, CancellationToken.None);
        }

        await PollBillingStatusAsync(billing.Id, TimeSpan.FromSeconds(15));
        // Give the (expected to be a no-op) second delivery time to be consumed too.
        await Task.Delay(TimeSpan.FromSeconds(3));

        await _gatewaySpy.Received(1).ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>());
        using var scope2 = _host.Services.CreateScope();
        var billings = new BillingRepository(scope2.ServiceProvider.GetRequiredService<AppDbContext>());
        var attempts = await billings.GetAttemptsByBillingIdAsync(billing.Id, CancellationToken.None);
        attempts.Should().HaveCount(1);
    }
}
