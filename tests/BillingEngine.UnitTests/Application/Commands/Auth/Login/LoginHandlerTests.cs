using BillingEngine.Application.Commands.Auth.Login;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Exceptions;
using BillingEngine.Domain.Interfaces;
using FluentAssertions;
using NSubstitute;

namespace BillingEngine.UnitTests.Application.Commands.Auth.Login;

public class LoginHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly ITokenService _tokens = Substitute.For<ITokenService>();

    private LoginHandler BuildHandler() => new(_users, _hasher, _tokens);

    private static User CreateUser(string email = "user@example.com") =>
        User.Create(email, "stored-hash", "encrypted-secret");

    [Fact]
    public async Task Handle_WithValidCredentials_ReturnsPartialToken()
    {
        var user = CreateUser();
        _users.GetByEmailAsync("user@example.com", Arg.Any<CancellationToken>()).Returns(user);
        _hasher.Verify("correct-password", user.PasswordHash).Returns(true);
        _tokens.IssuePartialToken(user.Id).Returns("partial-token");

        var result = await BuildHandler().Handle(
            new LoginCommand("user@example.com", "correct-password"), CancellationToken.None);

        result.Should().Be("partial-token");
    }

    [Fact]
    public async Task Handle_NormalizesEmail_BeforeLookup()
    {
        var user = CreateUser();
        _users.GetByEmailAsync("user@example.com", Arg.Any<CancellationToken>()).Returns(user);
        _hasher.Verify(Arg.Any<string>(), Arg.Any<string>()).Returns(true);

        await BuildHandler().Handle(
            new LoginCommand("  User@Example.COM  ", "x"), CancellationToken.None);

        await _users.Received(1).GetByEmailAsync("user@example.com", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithWrongPassword_ThrowsDomainException()
    {
        var user = CreateUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.Verify("wrong-password", user.PasswordHash).Returns(false);

        var act = () => BuildHandler().Handle(
            new LoginCommand(user.Email, "wrong-password"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
    }

    [Fact]
    public async Task Handle_WithUnknownEmail_StillRunsHashVerification_ToPreventTimingEnumeration()
    {
        _users.GetByEmailAsync("ghost@example.com", Arg.Any<CancellationToken>())
            .Returns((User?)null);

        var act = () => BuildHandler().Handle(
            new LoginCommand("ghost@example.com", "whatever"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        // The dummy hash is always verified, even for an unknown user —
        // this is what prevents an attacker from timing-distinguishing
        // "unknown email" from "known email, wrong password".
        _hasher.Received(1).Verify("whatever", Arg.Is<string>(h => h.Contains(':')));
    }

    [Fact]
    public async Task Handle_NeverIssuesToken_WhenCredentialsAreInvalid()
    {
        _users.GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((User?)null);

        var act = () => BuildHandler().Handle(
            new LoginCommand("ghost@example.com", "whatever"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        _tokens.DidNotReceive().IssuePartialToken(Arg.Any<Guid>());
    }
}
