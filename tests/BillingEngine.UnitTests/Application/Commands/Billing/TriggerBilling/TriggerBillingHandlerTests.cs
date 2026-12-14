using BillingEngine.Application.Commands.Billing.TriggerBilling;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Enums;
using BillingEngine.Domain.Events;
using BillingEngine.Domain.Exceptions;
using BillingEngine.Domain.Interfaces;
using BillingEngine.Domain.ValueObjects;
using FluentAssertions;
using NSubstitute;
using BillingEntity = BillingEngine.Domain.Entities.Billing;

namespace BillingEngine.UnitTests.Application.Commands.Billing.TriggerBilling;

/// <summary>
/// Covers TriggerBillingHandler's three critical rules: the IDOR ownership
/// check when triggered from the API, the same-day idempotency check, and
/// the conditional-insert race (a concurrent caller inserting the same
/// IdempotencyKey first must not surface as an error).
/// </summary>
public class TriggerBillingHandlerTests
{
    private readonly ISubscriptionRepository _subscriptions = Substitute.For<ISubscriptionRepository>();
    private readonly ICustomerRepository _customers = Substitute.For<ICustomerRepository>();
    private readonly IPlanRepository _plans = Substitute.For<IPlanRepository>();
    private readonly IBillingRepository _billings = Substitute.For<IBillingRepository>();
    private readonly IMessageBus _messageBus = Substitute.For<IMessageBus>();

    private TriggerBillingHandler BuildHandler() =>
        new(_subscriptions, _customers, _plans, _billings, _messageBus);

    private static Subscription CreateActiveSubscription(Guid customerId) =>
        Subscription.Create(customerId, Guid.NewGuid(), PaymentGateway.Fake, "cus_1", "pm_1");

    private static Plan CreatePlan() =>
        Plan.Create("Pro", 99.90m, "BRL", new BillingCycle(30));

    [Fact]
    public async Task Handle_HappyPath_InsertsBilling_AndPublishesEvent()
    {
        var customerId = Guid.NewGuid();
        var subscription = CreateActiveSubscription(customerId);
        var plan = CreatePlan();

        _subscriptions.GetByIdAsync(subscription.Id, Arg.Any<CancellationToken>()).Returns(subscription);
        _plans.GetByIdAsync(subscription.PlanId, Arg.Any<CancellationToken>()).Returns(plan);
        _billings.GetByIdempotencyKeyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((BillingEntity?)null);
        _billings.AddIfAbsentByIdempotencyKeyAsync(Arg.Any<BillingEntity>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await BuildHandler().Handle(
            new TriggerBillingCommand(subscription.Id), CancellationToken.None);

        await _messageBus.Received(1).PublishAsync(
            Arg.Is<BillingRequested>(e => e.SubscriptionId == subscription.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenRequestingUserDoesNotOwnTheCustomer_ThrowsNotFound_NotLeakingExistence()
    {
        var subscription = CreateActiveSubscription(Guid.NewGuid());
        var someoneElsesUserId = Guid.NewGuid();

        _subscriptions.GetByIdAsync(subscription.Id, Arg.Any<CancellationToken>()).Returns(subscription);
        // IDOR check: this caller does not own the subscription's customer.
        _customers.GetByIdForUserAsync(subscription.CustomerId, someoneElsesUserId, Arg.Any<CancellationToken>())
            .Returns((Customer?)null);

        var act = () => BuildHandler().Handle(
            new TriggerBillingCommand(subscription.Id, someoneElsesUserId), CancellationToken.None);

        // Same exception as "subscription truly does not exist" — must not reveal
        // that the subscription exists but belongs to someone else.
        await act.Should().ThrowAsync<SubscriptionNotFoundException>();
        await _billings.DidNotReceive().AddIfAbsentByIdempotencyKeyAsync(
            Arg.Any<BillingEntity>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SystemTriggered_WithNoRequestingUser_SkipsOwnershipCheck()
    {
        var subscription = CreateActiveSubscription(Guid.NewGuid());
        var plan = CreatePlan();
        _subscriptions.GetByIdAsync(subscription.Id, Arg.Any<CancellationToken>()).Returns(subscription);
        _plans.GetByIdAsync(subscription.PlanId, Arg.Any<CancellationToken>()).Returns(plan);
        _billings.GetByIdempotencyKeyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((BillingEntity?)null);
        _billings.AddIfAbsentByIdempotencyKeyAsync(Arg.Any<BillingEntity>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // RequestingUserId omitted — this is how the Worker scanner triggers billing.
        await BuildHandler().Handle(new TriggerBillingCommand(subscription.Id), CancellationToken.None);

        await _customers.DidNotReceive().GetByIdForUserAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithInactiveSubscription_ThrowsDomainException()
    {
        var subscription = CreateActiveSubscription(Guid.NewGuid());
        subscription.Cancel();
        _subscriptions.GetByIdAsync(subscription.Id, Arg.Any<CancellationToken>()).Returns(subscription);

        var act = () => BuildHandler().Handle(
            new TriggerBillingCommand(subscription.Id), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
    }

    [Fact]
    public async Task Handle_WhenAlreadyBilledToday_IsIdempotent_AndPublishesNothing()
    {
        var subscription = CreateActiveSubscription(Guid.NewGuid());
        var plan = CreatePlan();
        _subscriptions.GetByIdAsync(subscription.Id, Arg.Any<CancellationToken>()).Returns(subscription);
        _plans.GetByIdAsync(subscription.PlanId, Arg.Any<CancellationToken>()).Returns(plan);

        var existingBilling = BillingEntity.Create(
            subscription.Id, plan.Price, plan.Currency, subscription.NextBillingDate,
            $"billing:{subscription.Id}:{DateTime.UtcNow:yyyyMMdd}", subscription.Gateway);
        _billings.GetByIdempotencyKeyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(existingBilling);

        await BuildHandler().Handle(new TriggerBillingCommand(subscription.Id), CancellationToken.None);

        await _billings.DidNotReceive().AddIfAbsentByIdempotencyKeyAsync(
            Arg.Any<BillingEntity>(), Arg.Any<CancellationToken>());
        await _messageBus.DidNotReceive().PublishAsync(Arg.Any<object>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenConcurrentCallerWinsTheInsertRace_IsIdempotent_AndPublishesNothing()
    {
        // Simulates two concurrent TriggerBilling calls for the same subscription/day:
        // both pass the initial GetByIdempotencyKeyAsync check (neither sees the other's
        // row yet), but only one wins the unique-constraint race on insert.
        var subscription = CreateActiveSubscription(Guid.NewGuid());
        var plan = CreatePlan();
        _subscriptions.GetByIdAsync(subscription.Id, Arg.Any<CancellationToken>()).Returns(subscription);
        _plans.GetByIdAsync(subscription.PlanId, Arg.Any<CancellationToken>()).Returns(plan);
        _billings.GetByIdempotencyKeyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((BillingEntity?)null);
        _billings.AddIfAbsentByIdempotencyKeyAsync(Arg.Any<BillingEntity>(), Arg.Any<CancellationToken>())
            .Returns(false); // lost the race

        await BuildHandler().Handle(new TriggerBillingCommand(subscription.Id), CancellationToken.None);

        await _messageBus.DidNotReceive().PublishAsync(Arg.Any<object>(), Arg.Any<CancellationToken>());
    }
}
