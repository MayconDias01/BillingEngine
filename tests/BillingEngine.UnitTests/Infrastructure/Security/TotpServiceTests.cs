using BillingEngine.Infrastructure.Security;
using FluentAssertions;
using OtpNet;

namespace BillingEngine.UnitTests.Infrastructure.Security;

public class TotpServiceTests
{
    private readonly TotpService _service = new();

    [Fact]
    public void GenerateSecret_ReturnsBase32WithoutPadding()
    {
        var secret = _service.GenerateSecret();

        secret.Should().NotBeNullOrWhiteSpace();
        secret.Should().NotContain("=");
        // 20 random bytes → 32 chars of base32 (160 bits / 5 bits per char).
        secret.Should().HaveLength(32);
    }

    [Fact]
    public void GetQrUri_ContainsAppIssuerAndEmail()
    {
        var uri = _service.GetQrUri("JBSWY3DPEHPK3PXP", "alice@example.com");

        uri.Should().StartWith("otpauth://totp/");
        uri.Should().Contain("BillingEngine");
        uri.Should().Contain("alice%40example.com");
        uri.Should().Contain("algorithm=SHA1");
        uri.Should().Contain("digits=6");
        uri.Should().Contain("period=30");
    }

    [Fact]
    public void Verify_AcceptsCurrentCode()
    {
        var secret = _service.GenerateSecret();
        // Reconstruct the OtpNet secret the way TotpService does (uppercase + padding).
        var padded = secret.ToUpperInvariant().PadRight((secret.Length + 7) / 8 * 8, '=');
        var totp = new Totp(Base32Encoding.ToBytes(padded));
        var currentCode = totp.ComputeTotp(DateTime.UtcNow);

        _service.Verify(secret, currentCode).Should().BeTrue();
    }

    [Fact]
    public void Verify_RejectsWrongCode()
    {
        var secret = _service.GenerateSecret();
        _service.Verify(secret, "000000").Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("12345")]      // too short
    [InlineData("1234567")]    // too long
    [InlineData("abcdef")]     // non-digit
    public void Verify_RejectsMalformedCode(string? code)
    {
        var secret = _service.GenerateSecret();
        _service.Verify(secret, code!).Should().BeFalse();
    }

    [Fact]
    public void Verify_ReturnsFalseOnBrokenSecret_WithoutThrowing()
    {
        // Not valid Base32 content — service must swallow the format error.
        Action act = () => _service.Verify("not-a-valid-base32-$$$", "123456");

        act.Should().NotThrow();
        _service.Verify("not-a-valid-base32-$$$", "123456").Should().BeFalse();
    }
}
