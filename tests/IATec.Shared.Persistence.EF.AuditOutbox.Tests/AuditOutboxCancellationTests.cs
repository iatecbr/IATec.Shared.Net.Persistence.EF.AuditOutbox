using FluentAssertions;
using IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests;

/// <summary>
/// Cancellation of a save AFTER the interceptor opened its local transaction, on SQLite and on real
/// PostgreSQL. The token is cancelled by a <see cref="CancelOnCommandInterceptor"/> right before a
/// chosen command executes, so the exact point of cancellation (business insert or audit insert) is
/// deterministic: no timers, no sleeps. The interceptor's SaveChangesCanceled hooks must roll the
/// local transaction back and leave the context ready for a new save.
/// </summary>
public sealed class AuditOutboxCancellationTests : IClassFixture<PostgresFixture>
{
    private const string BusinessInsert = "INSERT INTO \"TestAuditableEntity\"";
    private const string AuditInsert = "INSERT INTO \"AuditLogEntry\"";

    private readonly PostgresFixture _postgres;

    public AuditOutboxCancellationTests(PostgresFixture postgres) => _postgres = postgres;

    private static async Task<(int Entities, int Logs)> CountRowsAsync(AuditableTestDbContext context) =>
        (await context.Entities.AsNoTracking().CountAsync(),
         await context.AuditLogEntries.AsNoTracking().CountAsync());

    private async Task<string> CreatePostgresDatabaseAsync()
    {
        var connectionString = await _postgres.CreateDatabaseAsync();
        await using var schema = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false);
        await schema.Database.EnsureCreatedAsync();
        return connectionString;
    }

    /// <summary>Sessions of the database left inside an open transaction (a leaked local transaction).</summary>
    private static Task<long> IdleInTransactionSessionsAsync(string connectionString) =>
        PostgresFixture.ScalarAsync(
            connectionString,
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'");

    // ---------------------------------------------------------------------------------------------
    // SQLite
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(BusinessInsert)]
    [InlineData(AuditInsert)]
    public async Task SaveChangesAsync_WhenCancelledDuringSave_RollsBackLocalTransactionAndRecovers(string cancelBefore)
    {
        using var cts = new CancellationTokenSource();
        var canceller = new CancelOnCommandInterceptor(cts, cancelBefore);
        using var context = AuditableTestDbContext.CreateInMemory(additionalInterceptor: canceller);

        context.Entities.Add(new TestAuditableEntity { Name = "cancelled" });
        var act = async () => await context.SaveChangesAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        canceller.Cancelled.Should().BeTrue("the save must have been cancelled after the local transaction was opened");
        context.Database.CurrentTransaction.Should().BeNull("the SaveChangesCanceled hook must roll the local transaction back");
        (await CountRowsAsync(context)).Should().Be((0, 0), "neither the business row nor an audit log may survive a cancelled save");

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();

        (await CountRowsAsync(context)).Should().Be((1, 1));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Theory]
    [InlineData(BusinessInsert)]
    [InlineData(AuditInsert)]
    public async Task SaveChanges_WhenCancelledDuringSave_RollsBackLocalTransactionAndRecovers(string cancelBefore)
    {
        using var cts = new CancellationTokenSource();
        var canceller = new CancelOnCommandInterceptor(cts, cancelBefore);
        using var context = AuditableTestDbContext.CreateInMemory(additionalInterceptor: canceller);

        context.Entities.Add(new TestAuditableEntity { Name = "cancelled" });
        var act = () => context.SaveChanges();

        act.Should().Throw<OperationCanceledException>();
        canceller.Cancelled.Should().BeTrue();
        context.Database.CurrentTransaction.Should().BeNull("the local transaction must be rolled back");
        (await CountRowsAsync(context)).Should().Be((0, 0));

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        context.SaveChanges();

        (await CountRowsAsync(context)).Should().Be((1, 1));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_WhenCancelledDuringSave_LeavesTransactionToCaller()
    {
        using var cts = new CancellationTokenSource();
        var canceller = new CancelOnCommandInterceptor(cts, BusinessInsert);
        using var context = AuditableTestDbContext.CreateInMemory(additionalInterceptor: canceller);
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = "cancelled" });
        var act = async () => await context.SaveChangesAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        canceller.Cancelled.Should().BeTrue();
        context.Database.CurrentTransaction.Should().BeSameAs(transaction,
            "the cancel hook must not roll back or dispose a transaction it does not own");

        await transaction.RollbackAsync();
        (await CountRowsAsync(context)).Should().Be((0, 0));
    }

    // ---------------------------------------------------------------------------------------------
    // PostgreSQL
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(BusinessInsert)]
    [InlineData(AuditInsert)]
    public async Task Postgres_SaveChangesAsync_WhenCancelledDuringSave_RollsBackLocalTransactionAndRecovers(string cancelBefore)
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        using var cts = new CancellationTokenSource();
        var canceller = new CancelOnCommandInterceptor(cts, cancelBefore);
        await using var context = PostgresAuditableDbContext.Create(connectionString, additionalInterceptor: canceller);

        context.Entities.Add(new TestAuditableEntity { Name = "cancelled" });
        var act = async () => await context.SaveChangesAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        canceller.Cancelled.Should().BeTrue("the save must have been cancelled after the local transaction was opened");
        context.Database.CurrentTransaction.Should().BeNull();
        (await IdleInTransactionSessionsAsync(connectionString)).Should().Be(0,
            "a leaked local transaction would keep a session idle in transaction (holding its locks)");
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Theory]
    [InlineData(BusinessInsert)]
    [InlineData(AuditInsert)]
    public async Task Postgres_SaveChanges_WhenCancelledDuringSave_RollsBackLocalTransactionAndRecovers(string cancelBefore)
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        using var cts = new CancellationTokenSource();
        var canceller = new CancelOnCommandInterceptor(cts, cancelBefore);
        await using var context = PostgresAuditableDbContext.Create(connectionString, additionalInterceptor: canceller);

        context.Entities.Add(new TestAuditableEntity { Name = "cancelled" });
        var act = () => context.SaveChanges();

        act.Should().Throw<OperationCanceledException>();
        canceller.Cancelled.Should().BeTrue();
        context.Database.CurrentTransaction.Should().BeNull();
        (await IdleInTransactionSessionsAsync(connectionString)).Should().Be(0);
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        context.SaveChanges();

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }
}
