using BillingEngine.Application.Commands.Auth.Refresh;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Exceptions;
using BillingEngine.Domain.Interfaces;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace BillingEngine.UnitTests.Application.Commands.Auth.Refresh;

/// <summary>
/// Covers the refresh-token rotation and reuse-detection rules added to
/// RefreshHandler: a valid token rotates to a new pair, a token already used
/// once (reuse) revokes the entire token family for the user, and an
/// unknown/expired token is rejected without touching other tokens.
/// </summary>
public class RefreshHandlerTests
{
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly ITokenService _tokens = Substitute.For<ITokenService>();
    private readonly ILogger<RefreshHandler> _logger = Substitute.For<ILogger<RefreshHandler>>();

    private RefreshHandler BuildHandler() => new(_refreshTokens, _tokens, _logger);

    [Fact]
    public async Task Handle_WithValidToken_RotatesToNewPair()
    {
        var userId = Guid.NewGuid();
        _refreshTokens.TryRevokeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((RefreshRevokeOutcome.Revoked, userId));
        _tokens.IssueAccessToken(userId).Returns("new-access-token");
        _tokens.GenerateRefreshToken().Returns("new-refresh-token-plain");

        var result = await BuildHandler().Handle(
            new RefreshCommand("old-refresh-token-plain"), CancellationToken.None);

        result.AccessToken.Should().Be("new-access-token");
        result.RefreshToken.Should().Be("new-refresh-token-plain");
        await _refreshTokens.Received(1).AddAsync(
            Arg.Is<RefreshToken>(t => t.UserId == userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithAlreadyRevokedToken_RevokesEntireFamily_AndThrows()
    {
        var userId = Guid.NewGuid();
        _refreshTokens.TryRevokeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((RefreshRevokeOutcome.AlreadyRevoked, userId));

        var act = () => BuildHandler().Handle(new RefreshCommand("stolen-token"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        // Reuse signal: the whole family is revoked, not just the one token.
        await _refreshTokens.Received(1).RevokeAllForUserAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithAlreadyRevokedToken_NeverIssuesNewTokens()
    {
        _refreshTokens.TryRevokeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((RefreshRevokeOutcome.AlreadyRevoked, Guid.NewGuid()));

        var act = () => BuildHandler().Handle(new RefreshCommand("stolen-token"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        _tokens.DidNotReceive().IssueAccessToken(Arg.Any<Guid>());
        await _refreshTokens.DidNotReceive().AddAsync(
            Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithUnknownOrExpiredToken_Throws_WithoutRevokingAnyFamily()
    {
        _refreshTokens.TryRevokeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((RefreshRevokeOutcome.NotFoundOrExpired, Guid.Empty));

        var act = () => BuildHandler().Handle(new RefreshCommand("garbage-token"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
