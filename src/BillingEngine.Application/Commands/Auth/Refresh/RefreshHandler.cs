using System.Security.Cryptography;
using System.Text;
using BillingEngine.Application.DTOs;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Exceptions;
using BillingEngine.Domain.Interfaces;
using MediatR;
using Microsoft.Extensions.Logging;

namespace BillingEngine.Application.Commands.Auth.Refresh;

public class RefreshHandler : IRequestHandler<RefreshCommand, TokenPair>
{
    private const int RefreshTokenExpiresDays = 7;

    private readonly IRefreshTokenRepository _refreshTokens;
    private readonly ITokenService _tokens;
    private readonly ILogger<RefreshHandler> _logger;

    public RefreshHandler(
        IRefreshTokenRepository refreshTokens,
        ITokenService tokens,
        ILogger<RefreshHandler> logger)
    {
        _refreshTokens = refreshTokens;
        _tokens        = tokens;
        _logger        = logger;
    }

    public async Task<TokenPair> Handle(RefreshCommand request, CancellationToken ct)
    {
        var tokenHash = HashToken(request.RefreshToken);

        // Atomic revoke — single conditional UPDATE in the repo.
        // Prevents the race where two concurrent refreshes both succeed.
        var (outcome, userId) = await _refreshTokens.TryRevokeAsync(tokenHash, ct);

        switch (outcome)
        {
            case RefreshRevokeOutcome.Revoked:
                break;

            case RefreshRevokeOutcome.AlreadyRevoked:
                // Reuse (or a lost race that we treat conservatively as reuse):
                // revoke the entire refresh-token family for this user so a stolen
                // token can never be rotated again.
                await _refreshTokens.RevokeAllForUserAsync(userId, ct);
                _logger.LogWarning(
                    "Refresh-token reuse detected for user {UserId} — all refresh tokens revoked",
                    userId);
                throw new DomainException("Refresh token is expired or revoked.");

            case RefreshRevokeOutcome.NotFoundOrExpired:
            default:
                throw new DomainException("Refresh token is expired or revoked.");
        }

        var accessToken       = _tokens.IssueAccessToken(userId);
        var newRefreshPlain   = _tokens.GenerateRefreshToken();
        var newHash           = HashToken(newRefreshPlain);

        await _refreshTokens.AddAsync(
            RefreshToken.Create(userId, newHash, RefreshTokenExpiresDays), ct);

        return new TokenPair(accessToken, newRefreshPlain);
    }

    private static string HashToken(string plain) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(plain)));
}
