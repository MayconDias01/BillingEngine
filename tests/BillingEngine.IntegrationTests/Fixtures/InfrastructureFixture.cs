using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

namespace BillingEngine.IntegrationTests.Fixtures;

/// <summary>
/// Spins up real PostgreSQL, Redis and RabbitMQ containers once per test collection
/// via Testcontainers, and tears them down afterwards. No real credentials or paid
/// services are involved — every container is ephemeral, runs locally under Docker,
/// uses throwaway generated credentials, and is destroyed when the collection finishes.
///
/// Requires Docker to be running locally and in CI (the existing GitHub Actions runner
/// has Docker pre-installed, so no extra setup is needed there).
/// </summary>
public sealed class InfrastructureFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("billing_test")
        .WithUsername("billing_test")
        .WithPassword("billing_test")
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine")
        .Build();

    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:3.13-management-alpine")
        .WithUsername("guest")
        .WithPassword("guest")
        .Build();

    public string PostgresConnectionString => _postgres.GetConnectionString();
    public string RedisConnectionString => _redis.GetConnectionString();
    public string RabbitMqHost => _rabbitMq.Hostname;
    public int RabbitMqPort => _rabbitMq.GetMappedPublicPort(5672);
    public string RabbitMqUsername => "guest";
    public string RabbitMqPassword => "guest";

    public async Task InitializeAsync()
    {
        await Task.WhenAll(
            _postgres.StartAsync(),
            _redis.StartAsync(),
            _rabbitMq.StartAsync());
    }

    public async Task DisposeAsync()
    {
        await Task.WhenAll(
            _postgres.DisposeAsync().AsTask(),
            _redis.DisposeAsync().AsTask(),
            _rabbitMq.DisposeAsync().AsTask());
    }
}
