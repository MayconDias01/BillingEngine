using System.Text.Json;

namespace BillingEngine.IntegrationTests.TestSupport;

public record RegisterResponse(Guid UserId, string TotpSecret, string QrUri);
public record LoginResponse(string PartialToken);
public record TokenPairResponse(string AccessToken, string RefreshToken);

public static class Json
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
}
