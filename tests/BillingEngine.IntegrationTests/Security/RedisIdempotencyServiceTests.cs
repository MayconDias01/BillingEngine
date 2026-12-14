using BillingEngine.Infrastructure.Caching;
using BillingEngine.IntegrationTests.Fixtures;
using FluentAssertions;
using StackExchange.Redis;

namespace BillingEngine.IntegrationTests.Security;

/// <summary>
/// Proves, against a real Redis instance, the exact primitive VerifyMfaHandler's TOTP
/// replay guard and BillingRequestedConsumer's in-flight concurrency guard both depend
/// on: SetIfNotExistsAsync returns true for the first caller and false for every other
/// caller within the TTL, for real — not a mocked IIdempotencyService.
/// </summary>
[Collection("Integration")]
public sealed class RedisIdempotencyServiceTests : IDisposable
{
    private readonly ConnectionMultiplexer _redis;
    private readonly RedisIdempotencyService _service;

    public RedisIdempotencyServiceTests(InfrastructureFixture infrastructure)
    {
        _redis = ConnectionMultiplexer.Connect(infrastructure.RedisConnectionString);
        _service = new RedisIdempotencyService(_redis);
    }

    public void Dispose() => _redis.Dispose();

    [Fact]
    public async Task SetIfNotExistsAsync_FirstCaller_GetsTrue()
    {
        var result = await _service.SetIfNotExistsAsync(
            $"key-{Guid.NewGuid()}", TimeSpan.FromSeconds(30), CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task SetIfNotExistsAsync_SecondCallerWithTheSameKey_GetsFalse_ThisIsTheReplayGuard()
    {
        var key = $"key-{Guid.NewGuid()}";

        var first = await _service.SetIfNotExistsAsync(key, TimeSpan.FromSeconds(30), CancellationToken.None);
        var second = await _service.SetIfNotExistsAsync(key, TimeSpan.FromSeconds(30), CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeFalse();
    }

    [Fact]
    public async Task SetIfNotExistsAsync_TwoConcurrentCallersWithTheSameKey_OnlyOneGetsTrue()
    {
        var key = $"key-{Guid.NewGuid()}";

        var results = await Task.WhenAll(
            _service.SetIfNotExistsAsync(key, TimeSpan.FromSeconds(30), CancellationToken.None),
            _service.SetIfNotExistsAsync(key, TimeSpan.FromSeconds(30), CancellationToken.None));

        results.Should().ContainSingle(r => r == true);
        results.Should().ContainSingle(r => r == false);
    }

    [Fact]
    public async Task SetIfNotExistsAsync_AfterTtlExpires_AllowsReuseOfTheSameKey()
    {
        var key = $"key-{Guid.NewGuid()}";
        await _service.SetIfNotExistsAsync(key, TimeSpan.FromMilliseconds(300), CancellationToken.None);

        await Task.Delay(TimeSpan.FromMilliseconds(800));
        var afterExpiry = await _service.SetIfNotExistsAsync(key, TimeSpan.FromSeconds(30), CancellationToken.None);

        afterExpiry.Should().BeTrue();
    }

    [Fact]
    public async Task ExistsAsync_ReflectsWhetherSetIfNotExistsAsyncWasEverCalledForThatKey()
    {
        var key = $"key-{Guid.NewGuid()}";

        (await _service.ExistsAsync(key, CancellationToken.None)).Should().BeFalse();
        await _service.SetIfNotExistsAsync(key, TimeSpan.FromSeconds(30), CancellationToken.None);
        (await _service.ExistsAsync(key, CancellationToken.None)).Should().BeTrue();
    }
}
