using System.Security.Cryptography;
using BillingEngine.Infrastructure.Security;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace BillingEngine.UnitTests.Infrastructure.Security;

public class AesEncryptionServiceTests
{
    private static AesEncryptionService BuildService()
    {
        // Generates a fresh random 256-bit key per test — no key material shared across tests.
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Encryption:Key"] = key })
            .Build();
        return new AesEncryptionService(config);
    }

    [Fact]
    public void Encrypt_Then_Decrypt_RoundTrips()
    {
        var svc = BuildService();
        const string plaintext = "contribuinte-doc-123.456.789-00";

        var cipher = svc.Encrypt(plaintext);
        svc.Decrypt(cipher).Should().Be(plaintext);
    }

    [Fact]
    public void Encrypt_UsesFreshNonce_SoSameInputProducesDifferentCiphertext()
    {
        var svc = BuildService();
        var a = svc.Encrypt("same plaintext");
        var b = svc.Encrypt("same plaintext");
        a.Should().NotBe(b);
    }

    [Fact]
    public void Decrypt_RejectsTamperedCiphertext()
    {
        var svc = BuildService();
        var blob = Convert.FromBase64String(svc.Encrypt("secret"));
        // Flip a bit in the ciphertext body (after 12-byte nonce, before 16-byte tag).
        blob[blob.Length / 2] ^= 0x01;
        var tampered = Convert.ToBase64String(blob);

        Action act = () => svc.Decrypt(tampered);
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Decrypt_RejectsMalformedBase64()
    {
        var svc = BuildService();
        Action act = () => svc.Decrypt("!!! not base64 !!!");
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Decrypt_RejectsTooShortBlob()
    {
        var svc = BuildService();
        // 10 bytes < NonceSize + TagSize (12 + 16 = 28)
        var tooShort = Convert.ToBase64String(new byte[10]);
        Action act = () => svc.Decrypt(tooShort);
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Constructor_RejectsMissingKey()
    {
        var config = new ConfigurationBuilder().Build();
        Action act = () => _ = new AesEncryptionService(config);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*Encryption:Key*");
    }

    [Fact]
    public void Constructor_RejectsWrongKeyLength()
    {
        // 16-byte key — too short for AES-256.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Encryption:Key"] = Convert.ToBase64String(new byte[16])
            })
            .Build();
        Action act = () => _ = new AesEncryptionService(config);
        act.Should().Throw<InvalidOperationException>();
    }
}
