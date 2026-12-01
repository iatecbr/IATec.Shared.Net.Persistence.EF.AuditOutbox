using FluentAssertions;
using IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests;

/// <summary>
/// <c>SaveChanges(acceptAllChangesOnSuccess: false)</c> leaves the business entries Added/Modified/
/// Deleted after their statements ran. The nested save that inserts the audit rows must write ONLY
/// those rows (never re-execute the business statements) and must leave the business entries pending,
/// so the caller decides when to call <c>AcceptAllChanges()</c>. Runs on SQLite and on real
/// PostgreSQL, sync and async; outcomes are read back as committed state.
/// </summary>
public sealed class AuditOutboxAcceptAllChangesTests : IClassFixture<PostgresFixture>
{
    private const string FailMarker = "fail-audit";

    private readonly PostgresFixture _postgres;

    public AuditOutboxAcceptAllChangesTests(PostgresFixture postgres) => _postgres = postgres;

    public enum Provider
    {
        Sqlite,
        Postgres,
    }

    public static TheoryData<Provider, bool> Cases => new()
    {
        { Provider.Sqlite, false },
        { Provider.Sqlite, true },
        { Provider.Postgres, false },
        { Provider.Postgres, true },
    };

    private sealed class Harness(DbContext context, Func<Task<(string[] Names, long Logs)>> readCommitted)
        : IAsyncDisposable
    {
        public DbContext Context { get; } = context;

        public Task<(string[] Names, long Logs)> ReadCommittedAsync() => readCommitted();

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private async Task<Harness> CreateAsync(Provider provider, bool failingAuditInsert = false)
    {
        if (provider == Provider.Sqlite)
        {
            var sqlite = AuditableTestDbContext.CreateInMemory();
            if (failingAuditInsert)
            {
                sqlite.Database.ExecuteSqlRaw(
                    $"""
                     CREATE TRIGGER FailAuditInsert BEFORE INSERT ON AuditLogEntry
                     WHEN NEW.PayloadJson LIKE '%{FailMarker}%'
                     BEGIN SELECT RAISE(ABORT, 'audit insert blocked'); END;
                     """);
            }

            // Single in-memory connection: once the save committed, untracked reads show committed rows.
            return new Harness(sqlite, async () =>
                (await sqlite.Entities.AsNoTracking().OrderBy(e => e.Id).Select(e => e.Name).ToArrayAsync(),
                 await sqlite.AuditLogEntries.AsNoTracking().LongCountAsync()));
        }

        var connectionString = await _postgres.CreateDatabaseAsync();
        await using (var schema = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false))
            await schema.Database.EnsureCreatedAsync();

        if (failingAuditInsert)
        {
            await PostgresFixture.ExecuteAsync(connectionString,
                $$"""
                  CREATE FUNCTION fail_audit_insert() RETURNS trigger LANGUAGE plpgsql AS $f$
                  BEGIN RAISE EXCEPTION 'audit insert blocked' USING ERRCODE = '42501'; END $f$;
                  CREATE TRIGGER fail_audit_insert BEFORE INSERT ON "AuditLogEntry"
                  FOR EACH ROW WHEN (NEW."PayloadJson" LIKE '%{{FailMarker}}%')
                  EXECUTE FUNCTION fail_audit_insert();
                  """);
        }

        // Independent context/connection: sees committed data only.
        return new Harness(PostgresAuditableDbContext.Create(connectionString), async () =>
        {
            await using var reader = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false);
            return (await reader.Entities.OrderBy(e => e.Id).Select(e => e.Name).ToArrayAsync(),
                    await reader.AuditLogEntries.LongCountAsync());
        });
    }

    private static async Task SaveWithoutAcceptingAsync(DbContext context, bool async)
    {
        if (async)
            await context.SaveChangesAsync(acceptAllChangesOnSuccess: false);
        else
            context.SaveChanges(acceptAllChangesOnSuccess: false);
    }

    private static async Task AcceptAndAssertNothingLeftToWriteAsync(
        Harness harness,
        TestAuditableEntity entity,
        EntityState acceptedState,
        (string[] Names, long Logs) expected)
    {
        harness.Context.ChangeTracker.AcceptAllChanges();
        harness.Context.Entry(entity).State.Should().Be(acceptedState);

        (await harness.Context.SaveChangesAsync()).Should().Be(0, "every change was already written once");
        var committed = await harness.ReadCommittedAsync();
        committed.Names.Should().Equal(expected.Names);
        committed.Logs.Should().Be(expected.Logs);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SaveChanges_WithoutAccepting_AddedEntity_WritesOnceAndStaysAdded(Provider provider, bool async)
    {
        await using var harness = await CreateAsync(provider);
        var entity = new TestAuditableEntity { Name = "added" };
        harness.Context.Add(entity);

        await SaveWithoutAcceptingAsync(harness.Context, async);

        harness.Context.Database.CurrentTransaction.Should().BeNull("the local transaction must be committed");
        var committed = await harness.ReadCommittedAsync();
        committed.Names.Should().Equal(["added"], "the business insert must run exactly once");
        committed.Logs.Should().Be(1);
        harness.Context.Entry(entity).State.Should().Be(EntityState.Added, "the caller did not accept the changes");

        await AcceptAndAssertNothingLeftToWriteAsync(harness, entity, EntityState.Unchanged, (["added"], 1));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SaveChanges_WithoutAccepting_ModifiedEntity_WritesOnceAndStaysModified(Provider provider, bool async)
    {
        await using var harness = await CreateAsync(provider);
        var entity = new TestAuditableEntity { Name = "original" };
        harness.Context.Add(entity);
        await harness.Context.SaveChangesAsync();

        entity.Name = "changed";
        await SaveWithoutAcceptingAsync(harness.Context, async);

        harness.Context.Database.CurrentTransaction.Should().BeNull();
        var committed = await harness.ReadCommittedAsync();
        committed.Names.Should().Equal(["changed"]);
        committed.Logs.Should().Be(2, "one ADDED and one MODIFIED audit row");

        var entry = harness.Context.Entry(entity);
        entry.State.Should().Be(EntityState.Modified, "the caller did not accept the changes");
        entity.Name.Should().Be("changed", "the pending value must be kept, not reverted to the original");
        entry.Property(e => e.Name).IsModified.Should().BeTrue();
        entry.Property(e => e.Name).OriginalValue.Should().Be("original");

        await AcceptAndAssertNothingLeftToWriteAsync(harness, entity, EntityState.Unchanged, (["changed"], 2));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SaveChanges_WithoutAccepting_DeletedEntity_WritesOnceAndStaysDeleted(Provider provider, bool async)
    {
        await using var harness = await CreateAsync(provider);
        var entity = new TestAuditableEntity { Name = "doomed" };
        harness.Context.Add(entity);
        await harness.Context.SaveChangesAsync();

        harness.Context.Remove(entity);
        // A re-executed DELETE would affect 0 rows and fail with DbUpdateConcurrencyException.
        await SaveWithoutAcceptingAsync(harness.Context, async);

        harness.Context.Database.CurrentTransaction.Should().BeNull();
        var committed = await harness.ReadCommittedAsync();
        committed.Names.Should().BeEmpty();
        committed.Logs.Should().Be(2, "one ADDED and one DELETED audit row");
        harness.Context.Entry(entity).State.Should().Be(EntityState.Deleted, "the caller did not accept the changes");

        await AcceptAndAssertNothingLeftToWriteAsync(harness, entity, EntityState.Detached, ([], 2));
    }

    // Documented limit: on the retrying-strategy path the flag cannot be observed, so the changes are
    // accepted; what matters is that every statement still runs exactly once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChanges_WithoutAccepting_UnderRetryingStrategy_WritesEachChangeOnce(bool async)
    {
        var connectionString = await _postgres.CreateDatabaseAsync();
        await using (var schema = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false))
            await schema.Database.EnsureCreatedAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        var entity = new TestAuditableEntity { Name = "added" };
        context.Add(entity);
        await SaveWithoutAcceptingAsync(context, async);
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
        context.Entry(entity).State.Should().Be(EntityState.Unchanged);

        entity.Name = "changed";
        await SaveWithoutAcceptingAsync(context, async);
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 2));

        context.Remove(entity);
        await SaveWithoutAcceptingAsync(context, async);
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 3));

        (await context.SaveChangesAsync()).Should().Be(0);
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SaveChanges_WithoutAccepting_WhenAuditInsertFails_RollsBackAndKeepsTrackerUsable(Provider provider, bool async)
    {
        await using var harness = await CreateAsync(provider, failingAuditInsert: true);
        var entity = new TestAuditableEntity { Name = FailMarker };
        harness.Context.Add(entity);

        var act = () => SaveWithoutAcceptingAsync(harness.Context, async);
        await act.Should().ThrowAsync<DbUpdateException>();

        harness.Context.Database.CurrentTransaction.Should().BeNull("the local transaction must be rolled back");
        var committed = await harness.ReadCommittedAsync();
        committed.Names.Should().BeEmpty("the business row must not outlive its audit log");
        committed.Logs.Should().Be(0);
        harness.Context.Entry(entity).State.Should().Be(EntityState.Added, "the failed unit must stay pending");

        entity.Name = "recovered";
        await SaveWithoutAcceptingAsync(harness.Context, async);

        committed = await harness.ReadCommittedAsync();
        committed.Names.Should().Equal(["recovered"]);
        committed.Logs.Should().Be(1);
        harness.Context.Entry(entity).State.Should().Be(EntityState.Added);

        await AcceptAndAssertNothingLeftToWriteAsync(harness, entity, EntityState.Unchanged, (["recovered"], 1));
    }
}
