using BillingEngine.Application.DTOs;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Enums;
using BillingEngine.Domain.Events;
using BillingEngine.Domain.Interfaces;
using BillingEngine.Infrastructure.Persistence;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BillingEngine.Worker.Consumers;

public class BillingRequestedConsumer : IConsumer<BillingRequested>
{
    // Short-lived guard just to collapse concurrent deliveries of the same message —
    // the *permanent* idempotency marker is Billing.Status == Paid in the DB.
    private static readonly TimeSpan ConcurrencyGuardTtl = TimeSpan.FromMinutes(5);

    private readonly AppDbContext _db;
    private readonly IBillingRepository _billings;
    private readonly ISubscriptionRepository _subscriptions;
    private readonly IPlanRepository _plans;
    private readonly IIdempotencyService _idempotency;
    private readonly IPaymentGateway _gateway;
    private readonly ILogger<BillingRequestedConsumer> _logger;

    public BillingRequestedConsumer(
        AppDbContext db,
        IBillingRepository billings,
        ISubscriptionRepository subscriptions,
        IPlanRepository plans,
        IIdempotencyService idempotency,
        IPaymentGateway gateway,
        ILogger<BillingRequestedConsumer> logger)
    {
        _db            = db;
        _billings      = billings;
        _subscriptions = subscriptions;
        _plans         = plans;
        _idempotency   = idempotency;
        _gateway       = gateway;
        _logger        = logger;
    }

    public async Task Consume(ConsumeContext<BillingRequested> context)
    {
        var msg = context.Message;
        var ct  = context.CancellationToken;

        var billing = await _billings.GetByIdempotencyKeyAsync(msg.IdempotencyKey, ct);
        if (billing is null)
        {
            _logger.LogWarning(
                "Billing record not found for idempotency key {Key}", msg.IdempotencyKey);
            return;
        }

        // Permanent idempotency marker: once a billing is Paid, further deliveries are no-ops.
        // We do NOT short-circuit on Failed, because operations may requeue to retry.
        if (billing.Status == BillingStatus.Paid)
        {
            _logger.LogInformation(
                "Billing {Key} already paid — skipping", msg.IdempotencyKey);
            return;
        }

        // Collapse concurrent deliveries. If another consumer instance is actively processing
        // this same message, let MassTransit retry us later instead of double-charging.
        var concurrencyKey = $"billing-inflight:{msg.IdempotencyKey}";
        var acquired = await _idempotency.SetIfNotExistsAsync(concurrencyKey, ConcurrencyGuardTtl, ct);
        if (!acquired)
        {
            _logger.LogInformation(
                "Billing {Key} already in-flight — throwing to trigger MassTransit retry",
                msg.IdempotencyKey);
            throw new InvalidOperationException(
                $"Concurrent processing of billing {msg.IdempotencyKey}");
        }

        var subscription = await _subscriptions.GetByIdAsync(billing.SubscriptionId, ct);
        if (subscription is null)
        {
            _logger.LogWarning(
                "Subscription {Id} not found for billing {Key}",
                billing.SubscriptionId, msg.IdempotencyKey);
            return;
        }

        var plan = await _plans.GetByIdAsync(subscription.PlanId, ct);
        if (plan is null)
        {
            _logger.LogWarning(
                "Plan {Id} not found for subscription {SubId}",
                subscription.PlanId, subscription.Id);
            return;
        }

        var attempts = await _billings.GetAttemptsByBillingIdAsync(billing.Id, ct);
        var attemptNumber = attempts.Count() + 1;

        var attempt = BillingAttempt.Create(billing.Id, attemptNumber, billing.Gateway);
        await _billings.AddAttemptAsync(attempt, ct);

        var chargeRequest = new ChargeRequest(
            subscription.Id,
            billing.Amount,
            billing.Currency,
            msg.IdempotencyKey,
            subscription.GatewayCustomerId,
            subscription.GatewayPaymentMethodId);

        GatewayResult result;
        try
        {
            result = await _gateway.ChargeAsync(chargeRequest, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gateway threw for billing {Key}", msg.IdempotencyKey);
            attempt.Fail("GATEWAY_EXCEPTION", ex.Message);
            await _billings.UpdateAttemptAsync(attempt, ct);
            billing.MarkAsFailed();
            await _billings.UpdateAsync(billing, ct);
            return;
        }

        if (result.Success)
        {
            attempt.Complete(result.TransactionId!);
            billing.MarkAsPaid();
            // Advance next billing date by the plan's interval (cycle-aligned, no drift).
            subscription.UpdateNextBillingDate(
                subscription.NextBillingDate.AddDays(plan.BillingCycle.IntervalDays));

            // Atomic commit of attempt + billing + subscription — a crash between the
            // gateway success and any of these saves would otherwise wedge the subscription.
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            _db.BillingAttempts.Update(attempt);
            _db.Billings.Update(billing);
            _db.Subscriptions.Update(subscription);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            _logger.LogInformation(
                "Billing {Key} succeeded — txn {TxnId}", msg.IdempotencyKey, result.TransactionId);
        }
        else
        {
            attempt.Fail(result.FailureCode ?? "UNKNOWN", result.FailureReason ?? "Unknown failure");
            await _billings.UpdateAttemptAsync(attempt, ct);

            billing.MarkAsFailed();
            await _billings.UpdateAsync(billing, ct);

            _logger.LogWarning(
                "Billing {Key} failed — code {Code}: {Reason}",
                msg.IdempotencyKey, result.FailureCode, result.FailureReason);
        }
    }
}
