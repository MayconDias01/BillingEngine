using BillingEngine.Domain.Entities;

namespace BillingEngine.Domain.Interfaces;

public enum RefreshRevokeOutcome
{
    // The token was valid and we atomically flipped it to revoked.
    Revoked,
    // The token exists but was already revoked (previous use) — reuse signal.
    AlreadyRevoked,
    // The token hash is unknown or the row is past ExpiresAt.
    NotFoundOrExpired
}

public interface IRefreshTokenRepository
{
    Task<RefreshToken?> GetByTokenHashAsync(string tokenHash, CancellationToken ct);
    Task AddAsync(RefreshToken token, CancellationToken ct);
    Task UpdateAsync(RefreshToken token, CancellationToken ct);

    // Atomically flips IsRevoked=false → true using a conditional UPDATE.
    // Caller distinguishes the three outcomes to detect reuse / lost races.
    Task<(RefreshRevokeOutcome Outcome, Guid UserId)> TryRevokeAsync(
        string tokenHash, CancellationToken ct);

    // Revokes every non-revoked refresh token for a user (reuse cascade).
    Task RevokeAllForUserAsync(Guid userId, CancellationToken ct);
}
