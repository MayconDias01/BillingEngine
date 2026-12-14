using OtpNet;

namespace BillingEngine.IntegrationTests.TestSupport;

/// <summary>
/// Computes a valid TOTP code the same way TotpService does, so tests can act as a
/// real authenticator app against the secret /auth/register returns, rather than
/// mocking ITotpService.
/// </summary>
public static class TotpCodeGenerator
{
    public static string ComputeCurrentCode(string base32Secret)
    {
        var padded = base32Secret.ToUpperInvariant().PadRight((base32Secret.Length + 7) / 8 * 8, '=');
        var secretBytes = Base32Encoding.ToBytes(padded);
        return new Totp(secretBytes).ComputeTotp();
    }
}
