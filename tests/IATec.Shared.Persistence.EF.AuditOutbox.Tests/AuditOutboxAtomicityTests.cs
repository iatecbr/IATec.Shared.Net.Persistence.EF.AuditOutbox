using FluentAssertions;
using IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests;

/// <summary>
/// Regression tests for the all-or-nothing guarantee between the business save and the
/// <c>AuditLogEntry</c> insert, on a relational (in-memory SQLite) database. A trigger makes the
/// audit insert fail (with a non-unique error) whenever the payload carries <see cref="FailMarker"/>,
/// so the failure happens AFTER the business statements already executed.
/// </summary>
public sealed class AuditOutboxAtomicityTests
{
    private const string FailMarker = "fail-audit";

    private static AuditableTestDbContext CreateContextWithFailingAuditInsert()
    {
        var context = AuditableTestDbContext.CreateInMemory();
        context.Database.ExecuteSqlRaw(
            $"""
             CREATE TRIGGER FailAuditInsert BEFORE INSERT ON AuditLogEntry
             WHEN NEW.PayloadJson LIKE '%{FailMarker}%'
             BEGIN SELECT RAISE(ABORT, 'audit insert blocked'); END;
             """);
        return context;
    }

    private const string RaceMarker = "race-dup";

    /// <summary>
    /// Simulates a concurrent writer that inserts the same <c>DedupKey</c> between the dedup
    /// pre-check and the audit insert: the trigger inserts a row with the incoming key first, so the
    /// audit insert itself hits the unique index (a genuine unique-constraint violation).
    /// </summary>
    private static AuditableTestDbContext CreateContextWithRacingDuplicate()
    {
        var context = AuditableTestDbContext.CreateInMemory();
        context.Database.ExecuteSqlRaw(
            $"""
             CREATE TRIGGER RaceDuplicate BEFORE INSERT ON AuditLogEntry
             WHEN NEW.PayloadJson LIKE '%{RaceMarker}%'
             BEGIN
               INSERT INTO AuditLogEntry (PayloadJson, CreatedAt, Status, DedupKey, RetryCount)
               VALUES ('concurrent', NEW.CreatedAt, 0, NEW.DedupKey, 0);
             END;
             """);
        return context;
    }

    private static async Task<(int Entities, int Logs)> CountRowsAsync(AuditableTestDbContext context)
    {
        return (await context.Entities.AsNoTracking().CountAsync(),
                await context.AuditLogEntries.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task SaveChangesAsync_WithoutCallerTransaction_WhenAuditInsertFails_RollsBackBusinessRowAndRecovers()
    {
        using var context = CreateContextWithFailingAuditInsert();

        var entity = new TestAuditableEntity { Name = FailMarker };
        context.Entities.Add(entity);

        var act = async () => await context.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();

        context.Database.CurrentTransaction.Should().BeNull("the local transaction must be cleaned up");
        (await CountRowsAsync(context)).Should().Be((0, 0), "the business row must not outlive its audit log");

        // Same context recovers: no stale transaction or audit rows are retried. EF Core already
        // accepted the rolled-back entity, so the next unit of work starts from a clean tracker.
        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();

        (await CountRowsAsync(context)).Should().Be((1, 1));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public void SaveChanges_WithoutCallerTransaction_WhenAuditInsertFails_RollsBackBusinessRowAndRecovers()
    {
        using var context = CreateContextWithFailingAuditInsert();

        var entity = new TestAuditableEntity { Name = FailMarker };
        context.Entities.Add(entity);

        var act = () => context.SaveChanges();
        act.Should().Throw<DbUpdateException>();

        context.Database.CurrentTransaction.Should().BeNull();
        context.Entities.AsNoTracking().Count().Should().Be(0);
        context.AuditLogEntries.AsNoTracking().Count().Should().Be(0);

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        context.SaveChanges();

        context.Entities.AsNoTracking().Count().Should().Be(1);
        context.AuditLogEntries.AsNoTracking().Count().Should().Be(1);
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_WhenAuditInsertFails_LeavesTransactionToCaller()
    {
        using var context = CreateContextWithFailingAuditInsert();

        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = FailMarker });
        var act = async () => await context.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();

        // The interceptor must neither commit nor dispose a transaction it does not own.
        context.Database.CurrentTransaction.Should().BeSameAs(transaction);

        await transaction.RollbackAsync();
        context.ChangeTracker.Clear();
        (await CountRowsAsync(context)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_DoesNotCommitOnCallersBehalf()
    {
        using var context = AuditableTestDbContext.CreateInMemory();

        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = "pending" });
        await context.SaveChangesAsync();

        context.Database.CurrentTransaction.Should().BeSameAs(transaction);
        await transaction.CommitAsync();

        (await CountRowsAsync(context)).Should().Be((1, 1));
    }

    [Fact]
    public async Task SaveChangesAsync_WhenCancelled_CleansUpAndNextSaveWorks()
    {
        using var context = AuditableTestDbContext.CreateInMemory();

        var entity = new TestAuditableEntity { Name = "cancelled" };
        context.Entities.Add(entity);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await context.SaveChangesAsync(cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        context.Database.CurrentTransaction.Should().BeNull();
        (await CountRowsAsync(context)).Should().Be((0, 0));

        await context.SaveChangesAsync();
        (await CountRowsAsync(context)).Should().Be((1, 1));
    }

    // A unique violation on the audit insert must never be reported as success: on PostgreSQL it
    // aborts the transaction, so the subsequent commit would silently roll the business row back.
    [Fact]
    public async Task SaveChangesAsync_WhenAuditInsertHitsUniqueViolation_PropagatesAndRollsBack()
    {
        using var context = CreateContextWithRacingDuplicate();

        context.Entities.Add(new TestAuditableEntity { Name = RaceMarker });
        var act = async () => await context.SaveChangesAsync();

        (await act.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<Microsoft.Data.Sqlite.SqliteException>()
            .Which.Message.Should().Contain("UNIQUE constraint failed");

        context.Database.CurrentTransaction.Should().BeNull();
        (await CountRowsAsync(context)).Should().Be((0, 0), "no business row may be kept without its audit log");

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();
        (await CountRowsAsync(context)).Should().Be((1, 1));
    }

    [Fact]
    public void SaveChanges_WhenAuditInsertHitsUniqueViolation_PropagatesAndRollsBack()
    {
        using var context = CreateContextWithRacingDuplicate();

        context.Entities.Add(new TestAuditableEntity { Name = RaceMarker });
        var act = () => context.SaveChanges();
        act.Should().Throw<DbUpdateException>();

        context.Database.CurrentTransaction.Should().BeNull();
        context.Entities.AsNoTracking().Count().Should().Be(0);
        context.AuditLogEntries.AsNoTracking().Count().Should().Be(0);
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_WhenAuditInsertHitsUniqueViolation_PropagatesToCaller()
    {
        using var context = CreateContextWithRacingDuplicate();

        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = RaceMarker });
        var act = async () => await context.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>(
            "the caller must learn the unit of work failed instead of committing a poisoned transaction");

        context.Database.CurrentTransaction.Should().BeSameAs(transaction);
        await transaction.RollbackAsync();
        (await CountRowsAsync(context)).Should().Be((0, 0));
    }
}
