using BillingEngine.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BillingEngine.UnitTests.TestSupport;

/// <summary>
/// A real <see cref="AppDbContext"/> backed by an in-memory SQLite database
/// instead of a mock. Used by repository and consumer tests that need genuine
/// relational behavior — transactions, unique constraints, EF change tracking —
/// without requiring Docker/Testcontainers for a real PostgreSQL instance.
///
/// SQLite is relational enough to prove the EF Core mechanics (BeginTransactionAsync,
/// ExecuteUpdateAsync, unique indexes) actually execute. What it cannot prove is
/// PostgreSQL-specific behavior: the exact exception type/SQLSTATE that
/// BillingRepository.AddIfAbsentByIdempotencyKeyAsync inspects, or true multi-connection
/// concurrency races. Those are covered separately by BillingEngine.IntegrationTests
/// against a real PostgreSQL Testcontainer.
/// </summary>
public sealed class SqliteAppDbContext : IDisposable
{
    private readonly SqliteConnection _connection;

    public AppDbContext Db { get; }

    public SqliteAppDbContext()
    {
        // The in-memory SQLite database lives only as long as this connection stays open.
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        Db = new AppDbContext(options);
        Db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        Db.Dispose();
        _connection.Dispose();
    }
}
