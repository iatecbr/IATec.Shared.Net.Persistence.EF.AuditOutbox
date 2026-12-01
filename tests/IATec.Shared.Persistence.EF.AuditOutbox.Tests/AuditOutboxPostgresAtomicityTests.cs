using FluentAssertions;
using IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests;

/// <summary>
/// Real PostgreSQL (Testcontainers) counterpart of <see cref="AuditOutboxAtomicityTests"/>. PostgreSQL
/// is the engine where the atomicity contract matters most: any failed statement aborts the whole
/// transaction, so an audit-insert failure that was swallowed would turn the commit into a silent
/// rollback of the business row. Failures are injected with BEFORE INSERT triggers on the audit table,
/// so they happen AFTER the business statements already ran, and outcomes are read back through an
/// independent connection (committed state only).
/// </summary>
public sealed class AuditOutboxPostgresAtomicityTests : IClassFixture<PostgresFixture>
{
    private const string FailMarker = "fail-audit";
    private const string RaceMarker = "race-dup";
    private const string InsufficientPrivilege = "42501";
    private const string UniqueViolation = "23505";

    private readonly PostgresFixture _postgres;

    public AuditOutboxPostgresAtomicityTests(PostgresFixture postgres) => _postgres = postgres;

    /// <summary>Creates a database with the schema and, optionally, a trigger on the audit table.</summary>
    private async Task<string> CreateDatabaseAsync(string? triggerSql = null)
    {
        var connectionString = await _postgres.CreateDatabaseAsync();

        await using (var schema = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false))
            await schema.Database.EnsureCreatedAsync();

        if (triggerSql is not null)
            await PostgresFixture.ExecuteAsync(connectionString, triggerSql);

        return connectionString;
    }

    // Audit insert fails with SQLSTATE 42501 (insufficient_privilege), as a revoked INSERT grant would.
    private static readonly string FailingAuditInsertTrigger =
        $$"""
          CREATE FUNCTION fail_audit_insert() RETURNS trigger LANGUAGE plpgsql AS $f$
          BEGIN
            RAISE EXCEPTION 'audit insert blocked' USING ERRCODE = '{{InsufficientPrivilege}}';
          END $f$;
          CREATE TRIGGER fail_audit_insert BEFORE INSERT ON "AuditLogEntry"
          FOR EACH ROW WHEN (NEW."PayloadJson" LIKE '%{{FailMarker}}%')
          EXECUTE FUNCTION fail_audit_insert();
          """;

    // A "concurrent writer" commits the same DedupKey right before the audit row is stored, so the
    // audit insert itself hits the real unique index (genuine SQLSTATE 23505, not a simulated error).
    private const string RacingDuplicateTrigger =
        $$"""
          CREATE FUNCTION race_duplicate() RETURNS trigger LANGUAGE plpgsql AS $f$
          BEGIN
            INSERT INTO "AuditLogEntry" ("PayloadJson", "CreatedAt", "Status", "DedupKey", "RetryCount")
            VALUES ('concurrent', NEW."CreatedAt", 0, NEW."DedupKey", 0);
            RETURN NEW;
          END $f$;
          CREATE TRIGGER race_duplicate BEFORE INSERT ON "AuditLogEntry"
          FOR EACH ROW WHEN (NEW."PayloadJson" LIKE '%{{RaceMarker}}%')
          EXECUTE FUNCTION race_duplicate();
          """;

    private static void AssertPostgresError(Exception exception, string sqlState)
    {
        exception.Should().BeOfType<DbUpdateException>()
            .Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.SqlState.Should().Be(sqlState);
    }

    [Fact]
    public async Task SaveChangesAsync_WhenAuditInsertFailsWith42501_RollsBackBusinessRowAndRecovers()
    {
        var connectionString = await CreateDatabaseAsync(FailingAuditInsertTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        context.Entities.Add(new TestAuditableEntity { Name = FailMarker });
        var act = async () => await context.SaveChangesAsync();

        AssertPostgresError((await act.Should().ThrowAsync<DbUpdateException>()).Which, InsufficientPrivilege);
        context.Database.CurrentTransaction.Should().BeNull("the local transaction must be cleaned up");
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0),
            "the business row must not outlive its audit log");

        // Same context recovers: no aborted transaction or stale audit rows are carried over.
        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task SaveChanges_WhenAuditInsertFailsWith42501_RollsBackBusinessRowAndRecovers()
    {
        var connectionString = await CreateDatabaseAsync(FailingAuditInsertTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        context.Entities.Add(new TestAuditableEntity { Name = FailMarker });
        var act = () => context.SaveChanges();

        AssertPostgresError(act.Should().Throw<DbUpdateException>().Which, InsufficientPrivilege);
        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        context.SaveChanges();

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_WhenAuditInsertFailsWith42501_LeavesTransactionToCaller()
    {
        var connectionString = await CreateDatabaseAsync(FailingAuditInsertTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = FailMarker });
        var act = async () => await context.SaveChangesAsync();

        AssertPostgresError((await act.Should().ThrowAsync<DbUpdateException>()).Which, InsufficientPrivilege);
        context.Database.CurrentTransaction.Should().BeSameAs(transaction,
            "the interceptor must neither commit nor dispose a transaction it does not own");

        await transaction.RollbackAsync();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WhenAuditInsertHitsUniqueViolation_PropagatesAndRollsBack()
    {
        var connectionString = await CreateDatabaseAsync(RacingDuplicateTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        context.Entities.Add(new TestAuditableEntity { Name = RaceMarker });
        var act = async () => await context.SaveChangesAsync();

        AssertPostgresError((await act.Should().ThrowAsync<DbUpdateException>()).Which, UniqueViolation);
        context.Database.CurrentTransaction.Should().BeNull();
        // Neither the business row nor the "concurrent" audit row (inserted in the same aborted
        // transaction) may survive: the failure must not be reported as success and committed.
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0),
            "no business row may be kept without its audit log");

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }

    [Fact]
    public async Task SaveChanges_WhenAuditInsertHitsUniqueViolation_PropagatesAndRollsBack()
    {
        var connectionString = await CreateDatabaseAsync(RacingDuplicateTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        context.Entities.Add(new TestAuditableEntity { Name = RaceMarker });
        var act = () => context.SaveChanges();

        AssertPostgresError(act.Should().Throw<DbUpdateException>().Which, UniqueViolation);
        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_WhenAuditInsertHitsUniqueViolation_PropagatesToCaller()
    {
        var connectionString = await CreateDatabaseAsync(RacingDuplicateTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = RaceMarker });
        var act = async () => await context.SaveChangesAsync();

        AssertPostgresError((await act.Should().ThrowAsync<DbUpdateException>(
            "the caller must learn the unit of work failed instead of committing an aborted transaction")).Which,
            UniqueViolation);
        context.Database.CurrentTransaction.Should().BeSameAs(transaction);

        await transaction.RollbackAsync();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WhenBusinessUpdateLosesRowToConcurrentDelete_RollsBackAndRecovers()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        var entity = new TestAuditableEntity { Name = "original" };
        context.Entities.Add(entity);
        await context.SaveChangesAsync();

        // Another client deletes the row after this context loaded it, so the UPDATE affects 0 rows
        // and EF raises DbUpdateConcurrencyException (a SaveChangesFailed that bypasses the interceptor hook).
        await PostgresFixture.ExecuteAsync(connectionString, "DELETE FROM \"TestAuditableEntity\"");
        entity.Name = "changed";

        var act = async () => await context.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
        context.Database.CurrentTransaction.Should().BeNull("the local transaction must be rolled back");
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 1),
            "only the original ADDED audit log remains; no audit row for the failed update");

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 2));
    }

    [Fact]
    public async Task SaveChangesAsync_WhenAuditInsertSucceeds_CommitsBusinessRowAndAuditLogTogether()
    {
        // Control: both triggers installed, neither marker present -> proves the failures above come
        // from the injected faults and that the success path is visible to an independent reader.
        var connectionString = await CreateDatabaseAsync(FailingAuditInsertTrigger + RacingDuplicateTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        context.Entities.Add(new TestAuditableEntity { Name = "ok" });
        await context.SaveChangesAsync();

        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }
}
