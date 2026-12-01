using FluentAssertions;
using IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests;

/// <summary>
/// Deduplication of audit payloads inside ONE save and against rows already stored, on SQLite and on
/// real PostgreSQL (where a unique violation would abort the whole transaction). Uses
/// <see cref="TestConstantAuditableEntity"/>, whose payload does not depend on the generated key, so
/// distinct rows can legitimately produce byte-identical payloads.
/// </summary>
public sealed class AuditOutboxBatchDeduplicationTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _postgres;

    public AuditOutboxBatchDeduplicationTests(PostgresFixture postgres) => _postgres = postgres;

    private static async Task<(int Entities, int Logs)> CountRowsAsync(AuditableTestDbContext context) =>
        (await context.ConstantEntities.AsNoTracking().CountAsync(),
         await context.AuditLogEntries.AsNoTracking().CountAsync());

    private static async Task<(long Entities, long Logs)> CountPostgresRowsAsync(string connectionString)
    {
        await using var reader = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false);
        return (await reader.ConstantEntities.AsNoTracking().CountAsync(),
                await reader.AuditLogEntries.AsNoTracking().CountAsync());
    }

    private async Task<string> CreatePostgresDatabaseAsync()
    {
        var connectionString = await _postgres.CreateDatabaseAsync();
        await using var schema = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false);
        await schema.Database.EnsureCreatedAsync();
        return connectionString;
    }

    // ---------------------------------------------------------------------------------------------
    // Duplicates inside one batch
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveChangesAsync_WhenBatchProducesIdenticalPayloads_StoresOneAuditLogAndAllBusinessRows()
    {
        using var context = AuditableTestDbContext.CreateInMemory();

        context.ConstantEntities.AddRange(
            new TestConstantAuditableEntity { Name = "same" },
            new TestConstantAuditableEntity { Name = "same" },
            new TestConstantAuditableEntity { Name = "other" });
        await context.SaveChangesAsync();

        (await CountRowsAsync(context)).Should().Be((3, 2), "the two identical payloads collapse into one audit log");
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task SaveChanges_WhenBatchProducesIdenticalPayloads_StoresOneAuditLogAndAllBusinessRows()
    {
        using var context = AuditableTestDbContext.CreateInMemory();

        context.ConstantEntities.AddRange(
            new TestConstantAuditableEntity { Name = "same" },
            new TestConstantAuditableEntity { Name = "same" },
            new TestConstantAuditableEntity { Name = "other" });
        context.SaveChanges();

        context.ConstantEntities.AsNoTracking().Count().Should().Be(3);
        context.AuditLogEntries.AsNoTracking().Count().Should().Be(2);
    }

    [Fact]
    public async Task Postgres_SaveChangesAsync_WhenBatchProducesIdenticalPayloads_StoresOneAuditLogAndAllBusinessRows()
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        context.ConstantEntities.AddRange(
            new TestConstantAuditableEntity { Name = "same" },
            new TestConstantAuditableEntity { Name = "same" });
        await context.SaveChangesAsync();

        (await CountPostgresRowsAsync(connectionString)).Should().Be((2, 1));
    }

    [Fact]
    public async Task Postgres_SaveChanges_WhenBatchProducesIdenticalPayloads_StoresOneAuditLogAndAllBusinessRows()
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        context.ConstantEntities.AddRange(
            new TestConstantAuditableEntity { Name = "same" },
            new TestConstantAuditableEntity { Name = "same" });
        context.SaveChanges();

        (await CountPostgresRowsAsync(connectionString)).Should().Be((2, 1));
    }

    // ---------------------------------------------------------------------------------------------
    // Every payload already stored: nothing new to insert (early return)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveChangesAsync_WhenEveryPayloadAlreadyStored_CommitsBusinessRowsWithoutAuditInsert()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "same" });
        await context.SaveChangesAsync();

        var completedSaves = 0;
        context.SavedChanges += (_, _) => completedSaves++;
        context.ConstantEntities.AddRange(
            new TestConstantAuditableEntity { Name = "same" },
            new TestConstantAuditableEntity { Name = "same" });
        await context.SaveChangesAsync();

        (await CountRowsAsync(context)).Should().Be((3, 1), "the business rows are kept; the duplicate payload is not stored again");
        completedSaves.Should().Be(1, "no second (audit) save may run when there is nothing new to insert");
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public void SaveChanges_WhenEveryPayloadAlreadyStored_CommitsBusinessRowsWithoutAuditInsert()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "same" });
        context.SaveChanges();

        var completedSaves = 0;
        context.SavedChanges += (_, _) => completedSaves++;
        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "same" });
        context.SaveChanges();

        context.ConstantEntities.AsNoTracking().Count().Should().Be(2);
        context.AuditLogEntries.AsNoTracking().Count().Should().Be(1);
        completedSaves.Should().Be(1);
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task Postgres_SaveChangesAsync_WhenEveryPayloadAlreadyStored_CommitsBusinessRowsWithoutAuditInsert()
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "same" });
        await context.SaveChangesAsync();

        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "same" });
        await context.SaveChangesAsync();

        (await CountPostgresRowsAsync(connectionString)).Should().Be((2, 1));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task Postgres_SaveChanges_WhenEveryPayloadAlreadyStored_CommitsBusinessRowsWithoutAuditInsert()
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "same" });
        context.SaveChanges();

        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "same" });
        context.SaveChanges();

        (await CountPostgresRowsAsync(connectionString)).Should().Be((2, 1));
    }

    // ---------------------------------------------------------------------------------------------
    // Mixed: one payload already stored, one new
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveChangesAsync_WhenBatchMixesStoredAndNewPayloads_InsertsOnlyTheNewOne()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        context.ConstantEntities.Add(new TestConstantAuditableEntity { Name = "stored" });
        await context.SaveChangesAsync();

        context.ConstantEntities.AddRange(
            new TestConstantAuditableEntity { Name = "stored" },
            new TestConstantAuditableEntity { Name = "fresh" });
        await context.SaveChangesAsync();

        (await CountRowsAsync(context)).Should().Be((3, 2));
    }
}
