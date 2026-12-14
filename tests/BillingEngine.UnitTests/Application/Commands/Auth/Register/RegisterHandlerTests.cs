using BillingEngine.Application.Commands.Auth.Register;
using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Exceptions;
using BillingEngine.Domain.Interfaces;
using FluentAssertions;
using NSubstitute;

namespace BillingEngine.UnitTests.Application.Commands.Auth.Register;

public class RegisterHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly ITotpService _totp = Substitute.For<ITotpService>();
    private readonly IEncryptionService _encryption = Substitute.For<IEncryptionService>();

    private RegisterHandler BuildHandler() => new(_users, _hasher, _totp, _encryption);

    [Fact]
    public async Task Handle_WithNewEmail_CreatesUser_AndReturnsTotpSetup()
    {
        _users.GetByEmailAsync("new@example.com", Arg.Any<CancellationToken>())
            .Returns((User?)null);
        _hasher.Hash("StrongPass1!").Returns("hashed-password");
        _totp.GenerateSecret().Returns("TOTPSECRET");
        _totp.GetQrUri("TOTPSECRET", "new@example.com").Returns("otpauth://totp/...");
        _encryption.Encrypt("TOTPSECRET").Returns("encrypted-secret");

        var result = await BuildHandler().Handle(
            new RegisterCommand("new@example.com", "StrongPass1!"), CancellationToken.None);

        result.TotpSecret.Should().Be("TOTPSECRET");
        result.QrUri.Should().Be("otpauth://totp/...");
        await _users.Received(1).AddAsync(
            Arg.Is<User>(u => u.Email == "new@example.com" && u.PasswordHash == "hashed-password"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_NormalizesEmail_ToLowercaseTrimmed_BeforeCheckingAndStoring()
    {
        _users.GetByEmailAsync("new@example.com", Arg.Any<CancellationToken>())
            .Returns((User?)null);
        _hasher.Hash(Arg.Any<string>()).Returns("hashed-password");
        _totp.GenerateSecret().Returns("TOTPSECRET");
        _encryption.Encrypt(Arg.Any<string>()).Returns("encrypted-secret");

        await BuildHandler().Handle(
            new RegisterCommand("  New@Example.COM  ", "StrongPass1!"), CancellationToken.None);

        await _users.Received(1).GetByEmailAsync("new@example.com", Arg.Any<CancellationToken>());
        _totp.Received(1).GetQrUri("TOTPSECRET", "new@example.com");
        await _users.Received(1).AddAsync(
            Arg.Is<User>(u => u.Email == "new@example.com"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithDuplicateEmail_ThrowsGenericError_WithoutLeakingWhichEmail()
    {
        var existing = User.Create("taken@example.com", "hash", "secret");
        _users.GetByEmailAsync("taken@example.com", Arg.Any<CancellationToken>())
            .Returns(existing);

        var act = () => BuildHandler().Handle(
            new RegisterCommand("taken@example.com", "StrongPass1!"), CancellationToken.None);

        var exception = await act.Should().ThrowAsync<DomainException>();
        // The message must stay generic — it must not say "email already registered",
        // which would let an attacker enumerate registered addresses via /auth/register.
        exception.Which.Message.Should().NotContain("already");
        exception.Which.Message.Should().NotContain("taken@example.com");
    }

    [Fact]
    public async Task Handle_WithDuplicateEmail_NeverCreatesUser()
    {
        var existing = User.Create("taken@example.com", "hash", "secret");
        _users.GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(existing);

        var act = () => BuildHandler().Handle(
            new RegisterCommand("taken@example.com", "StrongPass1!"), CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();
        await _users.DidNotReceive().AddAsync(Arg.Any<User>(), Arg.Any<CancellationToken>());
    }
}
