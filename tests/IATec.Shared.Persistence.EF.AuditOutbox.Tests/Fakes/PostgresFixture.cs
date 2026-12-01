using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;

/// <summary>
/// One disposable PostgreSQL container per test class (xUnit class fixture: started before the
/// first test, always disposed after the last, even on failure). Each test gets its own freshly
/// created database, so triggers and rows never leak between tests and tests need no ordering.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>
    /// Creates an empty, uniquely named database in the container and returns its connection string
    /// (pooling disabled so no connection outlives the context that opened it).
    /// </summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var database = $"audit_{Guid.NewGuid():N}";
        await ExecuteAsync(_container.GetConnectionString(), $"CREATE DATABASE {database}");

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = database,
            Pooling = false,
        }.ConnectionString;
    }

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Reads a single scalar through a brand-new connection (committed state only).
    /// </summary>
    public static async Task<long> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>
    /// Counts committed rows through a brand-new connection that shares nothing with the context
    /// under test (no tracker, no transaction), i.e. what any other client would observe.
    /// </summary>
    public static async Task<(long Entities, long Logs)> CountCommittedRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT (SELECT count(*) FROM \"TestAuditableEntity\"), (SELECT count(*) FROM \"AuditLogEntry\")",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
