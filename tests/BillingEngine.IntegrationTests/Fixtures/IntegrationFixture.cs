namespace BillingEngine.IntegrationTests.Fixtures;

/// <summary>
/// One "Integration" collection shares a single <see cref="InfrastructureFixture"/> —
/// i.e. one set of PostgreSQL/Redis/RabbitMQ containers for every test in the
/// collection, since starting them is the expensive part.
///
/// Each test class builds its own <see cref="ApiFactory"/> (a fresh API host) against
/// those same containers. This is deliberate, not an oversight: the API's auth rate
/// limiter (5 req/min per IP) keeps its state in that host's DI container, so sharing
/// one host across every auth test would make later tests fail with 429 regardless of
/// what they are actually asserting. A fresh host per test class/method gives each one
/// a clean rate-limiter bucket while still reusing the costly-to-start containers.
/// </summary>
[CollectionDefinition("Integration")]
public sealed class IntegrationCollection : ICollectionFixture<InfrastructureFixture>
{
}
