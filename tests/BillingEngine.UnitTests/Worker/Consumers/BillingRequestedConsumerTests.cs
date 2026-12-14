using BillingEngine.Application.DTOs;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Enums;
using BillingEngine.Domain.Events;
using BillingEngine.Domain.ValueObjects;
using BillingEngine.Infrastructure.Persistence.Repositories;
using BillingEngine.UnitTests.TestSupport;
using BillingEngine.Worker.Consumers;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using BillingEntity = BillingEngine.Domain.Entities.Billing;

namespace BillingEngine.UnitTests.Worker.Consumers;

/// <summary>
/// Covers BillingRequestedConsumer's idempotency and concurrency rules:
///   - a billing already marked Paid is never reprocessed (permanent marker),
///   - a concurrently in-flight delivery of the same message throws instead of
///     double-charging (collapsed via IIdempotencyService, then mocked here),
///   - a successful charge commits attempt + billing + subscription atomically,
///   - a failed charge (returned failure, or a thrown exception) marks the
///     billing Failed without advancing the subscription.
///
/// Repositories are the REAL implementations over an in-memory SQLite AppDbContext
/// (not mocks), so the transactional commit in the success path genuinely runs.
/// IIdempotencyService and IPaymentGateway are mocked — they are what each
/// scenario below is choosing to control.
/// </summary>
public class BillingRequestedConsumerTests
{
    private static async Task<(SqliteAppDbContext Fixture, BillingRepository Billings,
            BillingEntity Billing, Subscription Subscription, Plan Plan)>
        SeedPendingBilling()
    {
        var fixture = new SqliteAppDbContext();
        var billings = new BillingRepository(fixture.Db);
        var subscriptions = new SubscriptionRepository(fixture.Db);
        var plans = new PlanRepository(fixture.Db);

        var plan = Plan.Create("Pro", 99.90m, "BRL", new BillingCycle(30));
        fixture.Db.Plans.Add(plan);
        await fixture.Db.SaveChangesAsync();

        var subscription = Subscription.Create(Guid.NewGuid(), plan.Id, PaymentGateway.Fake, "cus_1", "pm_1");
        await subscriptions.AddAsync(subscription, CancellationToken.None);

        var idempotencyKey = $"billing:{subscription.Id}:{DateTime.UtcNow:yyyyMMdd}";
        var billing = BillingEntity.Create(
            subscription.Id, plan.Price, plan.Currency, subscription.NextBillingDate,
            idempotencyKey, subscription.Gateway);
        await billings.AddAsync(billing, CancellationToken.None);

        return (fixture, billings, billing, subscription, plan);
    }

    private static ConsumeContext<BillingRequested> BuildContext(string idempotencyKey)
    {
        var context = Substitute.For<ConsumeContext<BillingRequested>>();
        context.Message.Returns(new BillingRequested(Guid.NewGuid(), idempotencyKey, DateTime.UtcNow));
        context.CancellationToken.Returns(CancellationToken.None);
        return context;
    }

    private static BillingRequestedConsumer BuildConsumer(
        SqliteAppDbContext fixture,
        IIdempotencyService idempotency,
        IPaymentGateway gateway) =>
        new(
            fixture.Db,
            new BillingRepository(fixture.Db),
            new SubscriptionRepository(fixture.Db),
            new PlanRepository(fixture.Db),
            idempotency,
            gateway,
            Substitute.For<ILogger<BillingRequestedConsumer>>());

    [Fact]
    public async Task Consume_WhenBillingNotFound_ReturnsQuietly_WithoutCallingTheGateway()
    {
        using var fixture = new SqliteAppDbContext();
        var idempotency = Substitute.For<IIdempotencyService>();
        var gateway = Substitute.For<IPaymentGateway>();
        var consumer = BuildConsumer(fixture, idempotency, gateway);

        await consumer.Consume(BuildContext("billing:unknown:20261214"));

        await gateway.DidNotReceive().ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consume_WhenBillingAlreadyPaid_SkipsReprocessing_PermanentIdempotencyMarker()
    {
        var (fixture, billings, billing, _, _) = await SeedPendingBilling();
        using var _ = fixture;
        billing.MarkAsPaid();
        await billings.UpdateAsync(billing, CancellationToken.None);

        var idempotency = Substitute.For<IIdempotencyService>();
        var gateway = Substitute.For<IPaymentGateway>();
        var consumer = BuildConsumer(fixture, idempotency, gateway);

        await consumer.Consume(BuildContext(billing.IdempotencyKey));

        // Already Paid in the DB — must never reach the gateway again, even if the
        // short-lived Redis concurrency guard had already expired.
        await gateway.DidNotReceive().ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>());
        await idempotency.DidNotReceive().SetIfNotExistsAsync(
            Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consume_WhenAnotherDeliveryIsAlreadyInFlight_ThrowsToTriggerRetry_WithoutCharging()
    {
        var (fixture, _, billing, _, _) = await SeedPendingBilling();
        using var _ = fixture;

        var idempotency = Substitute.For<IIdempotencyService>();
        // Simulates a concurrent/duplicate delivery of the same message already holding the guard.
        idempotency.SetIfNotExistsAsync(
            $"billing-inflight:{billing.IdempotencyKey}", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);
        var gateway = Substitute.For<IPaymentGateway>();
        var consumer = BuildConsumer(fixture, idempotency, gateway);

        var act = () => consumer.Consume(BuildContext(billing.IdempotencyKey));

        await act.Should().ThrowAsync<InvalidOperationException>();
        await gateway.DidNotReceive().ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consume_OnSuccessfulCharge_CommitsAttemptBillingAndSubscription_InOneTransaction()
    {
        var (fixture, billings, billing, subscription, plan) = await SeedPendingBilling();
        using var _ = fixture;
        // Captured before Consume runs: the consumer's repository shares this same
        // DbContext, so EF's identity map hands back this very instance — reading
        // NextBillingDate afterwards would observe the already-mutated value.
        var originalNextBillingDate = subscription.NextBillingDate;

        var idempotency = Substitute.For<IIdempotencyService>();
        idempotency.SetIfNotExistsAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayResult(true, "txn_123", null, null, FailureType.Transient));
        var consumer = BuildConsumer(fixture, idempotency, gateway);

        await consumer.Consume(BuildContext(billing.IdempotencyKey));

        var reloadedBilling = await billings.GetByIdAsync(billing.Id, CancellationToken.None);
        reloadedBilling!.Status.Should().Be(BillingStatus.Paid);
        reloadedBilling.PaidAt.Should().NotBeNull();

        var attempts = await billings.GetAttemptsByBillingIdAsync(billing.Id, CancellationToken.None);
        attempts.Should().ContainSingle(a =>
            a.Status == AttemptStatus.Succeeded && a.GatewayTransactionId == "txn_123");

        var reloadedSubscription = await new SubscriptionRepository(fixture.Db)
            .GetByIdAsync(subscription.Id, CancellationToken.None);
        reloadedSubscription!.NextBillingDate.Should().Be(
            originalNextBillingDate.AddDays(plan.BillingCycle.IntervalDays));
    }

    [Fact]
    public async Task Consume_OnFailedCharge_MarksBillingFailed_AndDoesNotAdvanceNextBillingDate()
    {
        var (fixture, billings, billing, subscription, _) = await SeedPendingBilling();
        using var _ = fixture;

        var idempotency = Substitute.For<IIdempotencyService>();
        idempotency.SetIfNotExistsAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayResult(false, null, "CARD_DECLINED", "Insufficient funds", FailureType.Permanent));
        var consumer = BuildConsumer(fixture, idempotency, gateway);

        await consumer.Consume(BuildContext(billing.IdempotencyKey));

        var reloadedBilling = await billings.GetByIdAsync(billing.Id, CancellationToken.None);
        reloadedBilling!.Status.Should().Be(BillingStatus.Failed);

        var reloadedSubscription = await new SubscriptionRepository(fixture.Db)
            .GetByIdAsync(subscription.Id, CancellationToken.None);
        reloadedSubscription!.NextBillingDate.Should().Be(subscription.NextBillingDate);
    }

    [Fact]
    public async Task Consume_WhenGatewayThrows_MarksAttemptAndBillingFailed_WithoutPropagatingTheException()
    {
        var (fixture, billings, billing, _, _) = await SeedPendingBilling();
        using var _ = fixture;

        var idempotency = Substitute.For<IIdempotencyService>();
        idempotency.SetIfNotExistsAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<GatewayResult>(new TimeoutException("gateway unreachable")));
        var consumer = BuildConsumer(fixture, idempotency, gateway);

        // A gateway exception is handled internally — it must not bubble up as an
        // unhandled consumer failure that MassTransit would otherwise retry forever.
        await consumer.Consume(BuildContext(billing.IdempotencyKey));

        var reloadedBilling = await billings.GetByIdAsync(billing.Id, CancellationToken.None);
        reloadedBilling!.Status.Should().Be(BillingStatus.Failed);
        var attempts = await billings.GetAttemptsByBillingIdAsync(billing.Id, CancellationToken.None);
        attempts.Should().ContainSingle(a => a.FailureCode == "GATEWAY_EXCEPTION");
    }

    [Fact]
    public async Task Consume_CalledTwiceAfterSuccess_SecondCallIsANoOp_NoDoubleCharge()
    {
        var (fixture, billings, billing, _, _) = await SeedPendingBilling();
        using var _ = fixture;

        var idempotency = Substitute.For<IIdempotencyService>();
        idempotency.SetIfNotExistsAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var gateway = Substitute.For<IPaymentGateway>();
        gateway.ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayResult(true, "txn_123", null, null, FailureType.Transient));
        var consumer = BuildConsumer(fixture, idempotency, gateway);

        // Simulates RabbitMQ/MassTransit redelivering the same BillingRequested message.
        await consumer.Consume(BuildContext(billing.IdempotencyKey));
        await consumer.Consume(BuildContext(billing.IdempotencyKey));

        await gateway.Received(1).ChargeAsync(Arg.Any<ChargeRequest>(), Arg.Any<CancellationToken>());
        var attempts = await billings.GetAttemptsByBillingIdAsync(billing.Id, CancellationToken.None);
        attempts.Should().HaveCount(1);
    }
}
