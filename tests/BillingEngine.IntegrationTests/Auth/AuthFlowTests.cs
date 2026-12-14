using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using BillingEngine.Infrastructure.Persistence;
using BillingEngine.IntegrationTests.Fixtures;
using BillingEngine.IntegrationTests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BillingEngine.IntegrationTests.Auth;

/// <summary>
/// End-to-end HTTP tests of the auth flow against real PostgreSQL, Redis and
/// RabbitMQ containers — no mocks. Covers the full Register → Login → VerifyMfa →
/// Refresh happy path, the TOTP replay guard, and refresh-token reuse detection
/// (including that reuse revokes the *entire* token family, not just the one token).
/// </summary>
[Collection("Integration")]
public class AuthFlowTests : IDisposable
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public AuthFlowTests(InfrastructureFixture infrastructure)
    {
        _factory = new ApiFactory(infrastructure);
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    private async Task<(string Email, string Password, RegisterResponse Register)> RegisterAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        const string password = "StrongPass1!";

        var response = await _client.PostAsJsonAsync("/auth/register", new { Email = email, Password = password });
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var body = await response.Content.ReadFromJsonAsync<RegisterResponse>(Json.Options);
        return (email, password, body!);
    }

    private async Task<TokenPairResponse> RegisterAndCompleteMfaAsync()
    {
        var (email, password, register) = await RegisterAsync();

        var loginResponse = await _client.PostAsJsonAsync("/auth/login", new { Email = email, Password = password });
        loginResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>(Json.Options);

        using var mfaRequest = new HttpRequestMessage(HttpMethod.Post, "/auth/mfa/verify")
        {
            Content = JsonContent.Create(new { Code = TotpCodeGenerator.ComputeCurrentCode(register.TotpSecret) })
        };
        mfaRequest.Headers.Authorization = new("Bearer", login!.PartialToken);
        var mfaResponse = await _client.SendAsync(mfaRequest);
        mfaResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        return (await mfaResponse.Content.ReadFromJsonAsync<TokenPairResponse>(Json.Options))!;
    }

    [Fact]
    public async Task FullFlow_RegisterLoginVerifyMfaRefresh_IssuesWorkingTokenPairs()
    {
        var tokens = await RegisterAndCompleteMfaAsync();
        tokens.AccessToken.Should().NotBeNullOrWhiteSpace();
        tokens.RefreshToken.Should().NotBeNullOrWhiteSpace();

        var refreshResponse = await _client.PostAsJsonAsync("/auth/refresh", new { RefreshToken = tokens.RefreshToken });

        refreshResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var rotated = await refreshResponse.Content.ReadFromJsonAsync<TokenPairResponse>(Json.Options);
        rotated!.RefreshToken.Should().NotBe(tokens.RefreshToken);
    }

    [Fact]
    public async Task Login_WithWrongPassword_ReturnsBadRequest_NotInternalError()
    {
        var (email, _, _) = await RegisterAsync();

        var response = await _client.PostAsJsonAsync(
            "/auth/login", new { Email = email, Password = "totally-wrong-password" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Register_WithAlreadyUsedEmail_ReturnsBadRequest_WithGenericMessage()
    {
        var (email, password, _) = await RegisterAsync();

        var response = await _client.PostAsJsonAsync("/auth/register", new { Email = email, Password = password });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(email);
    }

    [Fact]
    public async Task VerifyMfa_ReplayingTheSameCode_IsRejectedOnSecondUse()
    {
        var (email, password, register) = await RegisterAsync();
        var loginResponse = await _client.PostAsJsonAsync("/auth/login", new { Email = email, Password = password });
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>(Json.Options);
        var code = TotpCodeGenerator.ComputeCurrentCode(register.TotpSecret);

        using var first = new HttpRequestMessage(HttpMethod.Post, "/auth/mfa/verify")
        { Content = JsonContent.Create(new { Code = code }) };
        first.Headers.Authorization = new("Bearer", login!.PartialToken);
        (await _client.SendAsync(first)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Same code, same (still within its ±30s TOTP window) — must be rejected by the
        // replay guard even though the code itself would still verify as mathematically valid.
        using var replay = new HttpRequestMessage(HttpMethod.Post, "/auth/mfa/verify")
        { Content = JsonContent.Create(new { Code = code }) };
        replay.Headers.Authorization = new("Bearer", login.PartialToken);
        var replayResponse = await _client.SendAsync(replay);

        replayResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Refresh_ReusingAnAlreadyRotatedToken_RevokesTheWholeFamily()
    {
        var tokens = await RegisterAndCompleteMfaAsync();

        // First refresh: rotates tokens[0] → newTokens. tokens[0] is now revoked.
        var rotateResponse = await _client.PostAsJsonAsync(
            "/auth/refresh", new { RefreshToken = tokens.RefreshToken });
        rotateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var newTokens = await rotateResponse.Content.ReadFromJsonAsync<TokenPairResponse>(Json.Options);

        // Reuse of the original (already-revoked) token — must be rejected...
        var reuseResponse = await _client.PostAsJsonAsync(
            "/auth/refresh", new { RefreshToken = tokens.RefreshToken });
        reuseResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // ...and the reuse signal must cascade: the token minted by the first (legitimate)
        // refresh is revoked too, because the whole family is now considered compromised.
        // Checked directly against the database rather than with a 6th HTTP call, since
        // this endpoint shares its 5-req/min rate limit bucket with every other /auth/*
        // call this test already made (register, login, mfa/verify, two refreshes).
        var newTokenHash = Convert.ToBase64String(
            SHA256.HashData(Encoding.UTF8.GetBytes(newTokens!.RefreshToken)));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var newTokenRow = await db.RefreshTokens.SingleAsync(t => t.TokenHash == newTokenHash);
        newTokenRow.IsRevoked.Should().BeTrue();
    }
}
