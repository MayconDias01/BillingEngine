using BillingEngine.Application.Commands.Auth.VerifyMfa;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Exceptions;
using BillingEngine.Domain.Interfaces;
using FluentAssertions;
using NSubstitute;

namespace BillingEngine.UnitTests.Application.Commands.Auth.VerifyMfa;

/// <summary>
/// Covers VerifyMfaHandler's TOTP verification and the replay guard: a code
/// already accepted once must be rejected on a second use within its window,
/// even though the TOTP library itself would still consider it valid.
/// </summary>
public class VerifyMfaHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly ITotpService _totp = Substitute.For<ITotpService>();
    private readonly IEncryptionService _encryption = Substitute.For<IEncryptionService>();
    private readonly ITokenService _tokens = Substitute.For<ITokenService>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly IIdempotencyService _replayGuard = Substitute.For<IIdempotencyService>();

    private VerifyMfaHandler BuildHandler() =>
        new(_users, _totp, _encryption, _tokens, _refreshTokens, _replayGuard);

    private User SetUpUser()
    {
        var user = User.Create("user@example.com", "hash", "encrypted-secret");
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _encryption.Decrypt("encrypted-secret").Returns("PLAINSECRET");
        return user;
    }

    [Fact]
    public async Task Handle_WithValidFirstUseCode_ReturnsTokenPair_AndPersistsRefreshToken()
    {
        var userId = SetUpUser().Id;
        _totp.Verify("PLAINSECRET", "123456").Returns(true);
        _replayGuard.SetIfNotExistsAsync(
            $"totp-used:{userId}:123456", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        _tokens.IssueAccessToken(userId).Returns("access-token");
        _tokens.GenerateRefreshToken().Returns("refresh-token-plain");

        var result = await BuildHandler().Handle(
            new VerifyMfaCommand(userId, "123456"), CancellationToken.None);

        result.AccessToken.Should().Be("access-token");
        result.RefreshToken.Should().Be("refresh-token-plain");
        await _refreshTokens.Received(1).AddAsync(
            Arg.Is<RefreshToken>(t => t.UserId == userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithInvalidCode_ThrowsDomainException_AndNeverChecksReplayGuard()
    {
        var userId = SetUpUser().Id;
        _totp.Verify("PLAINSECRET", "000000").Returns(false);

        var act = () => BuildHandler().Handle(new VerifyMfaCommand(userId, "000000"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        await _replayGuard.DidNotReceive().SetIfNotExistsAsync(
            Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithReplayedCode_ThrowsDomainException_EvenThoughTotpStillAcceptsIt()
    {
        var userId = SetUpUser().Id;
        // The TOTP code itself is still valid (within its ±30s window) —
        // it is the replay guard, not the TOTP check, that must reject the second use.
        _totp.Verify("PLAINSECRET", "123456").Returns(true);
        _replayGuard.SetIfNotExistsAsync(
            $"totp-used:{userId}:123456", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(false);

        var act = () => BuildHandler().Handle(new VerifyMfaCommand(userId, "123456"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        _tokens.DidNotReceive().IssueAccessToken(Arg.Any<Guid>());
        await _refreshTokens.DidNotReceive().AddAsync(Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithUnknownUser_ThrowsDomainException()
    {
        var userId = Guid.NewGuid();
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns((User?)null);

        var act = () => BuildHandler().Handle(new VerifyMfaCommand(userId, "123456"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
    }
}
