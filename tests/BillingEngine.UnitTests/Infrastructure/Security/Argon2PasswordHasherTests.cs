using BillingEngine.Infrastructure.Security;
using FluentAssertions;

namespace BillingEngine.UnitTests.Infrastructure.Security;

public class Argon2PasswordHasherTests
{
    private readonly Argon2PasswordHasher _hasher = new();

    [Fact]
    public void Hash_SamePasswordTwice_ProducesDifferentOutputs_BecauseOfSalt()
    {
        var a = _hasher.Hash("correct horse battery staple");
        var b = _hasher.Hash("correct horse battery staple");

        a.Should().NotBe(b, "each hash must embed a fresh random salt");
    }

    [Fact]
    public void Verify_RoundTripsOnCorrectPassword()
    {
        var hash = _hasher.Hash("S3curePass!");

        _hasher.Verify("S3curePass!", hash).Should().BeTrue();
    }

    [Fact]
    public void Verify_RejectsWrongPassword()
    {
        var hash = _hasher.Hash("S3curePass!");

        _hasher.Verify("S3curePass?", hash).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-colon-no-structure")]
    [InlineData("not-base64:also-not-base64")]
    [InlineData(":::::")]
    public void Verify_ReturnsFalseOnMalformedStoredHash(string stored)
    {
        _hasher.Verify("whatever", stored).Should().BeFalse();
    }
}
