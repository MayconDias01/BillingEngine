using BillingEngine.Domain.Entities;

namespace BillingEngine.Domain.Interfaces;

public interface IBillingRepository
{
    Task<Billing?> GetByIdAsync(Guid id, CancellationToken ct);
    Task<Billing?> GetByIdempotencyKeyAsync(string key, CancellationToken ct);
    Task AddAsync(Billing billing, CancellationToken ct);
    // Returns true if the row was inserted, false if a concurrent caller inserted
    // the same IdempotencyKey first (unique-constraint violation on IX_Billings_IdempotencyKey).
    // Lets the handler return an idempotent 202 instead of surfacing a 500.
    Task<bool> AddIfAbsentByIdempotencyKeyAsync(Billing billing, CancellationToken ct);
    Task UpdateAsync(Billing billing, CancellationToken ct);
    Task<IEnumerable<BillingAttempt>> GetAttemptsByBillingIdAsync(Guid billingId, CancellationToken ct);
    Task<IEnumerable<BillingAttempt>> GetAttemptsBySubscriptionIdAsync(Guid subscriptionId, CancellationToken ct);
    Task AddAttemptAsync(BillingAttempt attempt, CancellationToken ct);
    Task UpdateAttemptAsync(BillingAttempt attempt, CancellationToken ct);
}
