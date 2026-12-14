using BillingEngine.Domain.Entities;
using BillingEngine.Infrastructure.Persistence.Repositories;
using BillingEngine.UnitTests.TestSupport;
using FluentAssertions;

namespace BillingEngine.UnitTests.Infrastructure.Persistence.Repositories;

/// <summary>
/// Covers the IDOR fix in GetByIdForUserAsync: legacy Customers rows back-filled
/// with UserId = Guid.Empty must never match a lookup carrying an empty id/userId,
/// which could otherwise happen with a misissued or leaked token whose `sub` is empty.
/// </summary>
public class CustomerRepositoryTests
{
    [Fact]
    public async Task GetByIdForUserAsync_WithRealOwner_ReturnsCustomer()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new CustomerRepository(fixture.Db);

        var userId = Guid.NewGuid();
        var customer = Customer.Create(userId, "Alice", "alice@example.com", "encrypted-doc");
        await repo.AddAsync(customer, CancellationToken.None);

        var found = await repo.GetByIdForUserAsync(customer.Id, userId, CancellationToken.None);

        found.Should().NotBeNull();
        found!.Id.Should().Be(customer.Id);
    }

    [Fact]
    public async Task GetByIdForUserAsync_WithLegacyEmptyUserIdRow_AndEmptyLookupUserId_ReturnsNull()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new CustomerRepository(fixture.Db);

        // Simulates a row the AddCustomerUserIdAndPlanSeed migration back-filled
        // with UserId = Guid.Empty for pre-existing legacy data.
        var legacyCustomer = Customer.Create(Guid.Empty, "Legacy Co", "legacy@example.com", "encrypted-doc");
        await repo.AddAsync(legacyCustomer, CancellationToken.None);

        // A misissued/leaked token whose `sub` claim is empty must never match it.
        var found = await repo.GetByIdForUserAsync(legacyCustomer.Id, Guid.Empty, CancellationToken.None);

        found.Should().BeNull();
    }

    [Fact]
    public async Task GetByIdForUserAsync_WithEmptyCustomerId_ReturnsNull_WithoutQueryingTheDatabase()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new CustomerRepository(fixture.Db);
        var userId = Guid.NewGuid();
        await repo.AddAsync(Customer.Create(userId, "Alice", "alice@example.com", "doc"), CancellationToken.None);

        var found = await repo.GetByIdForUserAsync(Guid.Empty, userId, CancellationToken.None);

        found.Should().BeNull();
    }

    [Fact]
    public async Task GetByIdForUserAsync_WithEmptyRequestingUserId_NeverMatchesARealCustomer()
    {
        using var fixture = new SqliteAppDbContext();
        var repo = new CustomerRepository(fixture.Db);
        var realOwner = Guid.NewGuid();
        var customer = Customer.Create(realOwner, "Alice", "alice@example.com", "doc");
        await repo.AddAsync(customer, CancellationToken.None);

        var found = await repo.GetByIdForUserAsync(customer.Id, Guid.Empty, CancellationToken.None);

        found.Should().BeNull();
    }
}
