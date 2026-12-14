using System.Security.Cryptography;
using BillingEngine.Application.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BillingEngine.IntegrationTests.Fixtures;

/// <summary>
/// Hosts the real BillingEngine.API (via WebApplicationFactory&lt;Program&gt;) wired to
/// the ephemeral PostgreSQL/Redis/RabbitMQ containers from <see cref="InfrastructureFixture"/>
/// instead of whatever is in appsettings.json. The API applies its own EF Core migrations
/// on startup (same code path as production — see Program.cs), so this also proves the
/// migrations run cleanly against a fresh PostgreSQL instance.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly InfrastructureFixture _infrastructure;

    public ApiFactory(InfrastructureFixture infrastructure) => _infrastructure = infrastructure;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = _infrastructure.PostgresConnectionString,
                ["Redis:ConnectionString"] = _infrastructure.RedisConnectionString,
                // MassTransit's single-string Host(...) overload also accepts a
                // well-formed URI host address, which lets us target the container's
                // randomly-mapped port without any change to InfrastructureExtensions.
                ["RabbitMQ:Host"] = $"rabbitmq://{_infrastructure.RabbitMqHost}:{_infrastructure.RabbitMqPort}",
                ["RabbitMQ:Username"] = _infrastructure.RabbitMqUsername,
                ["RabbitMQ:Password"] = _infrastructure.RabbitMqPassword,
                // 32 random bytes, base64 — a throwaway key for this test run only,
                // never used outside this ephemeral process.
                ["Encryption:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["Auth:Issuer"] = "billing-engine-integration-tests"
                // Auth:CertPath intentionally left unset — JwtTokenService falls back
                // to an ephemeral in-memory RSA key pair, which is all a test needs.
            });
        });
    }

    /// <summary>Resolves a service from the running test host's own DI container.</summary>
    public T GetService<T>() where T : notnull
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<T>();
    }

    public ITokenService Tokens => GetService<ITokenService>();
}
