using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace BillingEngine.Infrastructure.Persistence.Repositories;

public class RefreshTokenRepository : IRefreshTokenRepository
{
    private readonly AppDbContext _db;

    public RefreshTokenRepository(AppDbContext db) => _db = db;

    public Task<RefreshToken?> GetByTokenHashAsync(string tokenHash, CancellationToken ct) =>
        _db.RefreshTokens.FirstOrDefaultAsync(r => r.TokenHash == tokenHash, ct);

    public async Task AddAsync(RefreshToken token, CancellationToken ct)
    {
        await _db.RefreshTokens.AddAsync(token, ct);
        await _db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(RefreshToken token, CancellationToken ct)
    {
        _db.RefreshTokens.Update(token);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<(RefreshRevokeOutcome Outcome, Guid UserId)> TryRevokeAsync(
        string tokenHash, CancellationToken ct)
    {
        // Snapshot first to distinguish "unknown" from "already revoked" (reuse signal).
        var snapshot = await _db.RefreshTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.TokenHash == tokenHash, ct);

        if (snapshot is null)
            return (RefreshRevokeOutcome.NotFoundOrExpired, Guid.Empty);

        if (snapshot.IsRevoked)
            return (RefreshRevokeOutcome.AlreadyRevoked, snapshot.UserId);

        if (snapshot.ExpiresAt <= DateTime.UtcNow)
            return (RefreshRevokeOutcome.NotFoundOrExpired, snapshot.UserId);

        // Conditional UPDATE — atomic against concurrent refreshes with the same token.
        // If zero rows were flipped, another transaction revoked between our SELECT and UPDATE.
        var now = DateTime.UtcNow;
        var rows = await _db.RefreshTokens
            .Where(r => r.TokenHash == tokenHash && !r.IsRevoked && r.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.IsRevoked, true)
                .SetProperty(r => r.RevokedAt, (DateTime?)now), ct);

        return rows == 1
            ? (RefreshRevokeOutcome.Revoked, snapshot.UserId)
            : (RefreshRevokeOutcome.AlreadyRevoked, snapshot.UserId); // race → treat as reuse
    }

    public async Task RevokeAllForUserAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await _db.RefreshTokens
            .Where(r => r.UserId == userId && !r.IsRevoked)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.IsRevoked, true)
                .SetProperty(r => r.RevokedAt, (DateTime?)now), ct);
    }
}
