using System.Transactions;
using FluentAssertions;
using IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests;

/// <summary>
/// Real PostgreSQL (Testcontainers) coverage of how the interceptor composes with the transaction
/// owners a consuming application may use: the Npgsql retrying execution strategy
/// (<c>EnableRetryOnFailure</c>), a caller-owned <see cref="DbContext.Database"/> transaction and an
/// ambient <see cref="TransactionScope"/>.
/// <para>
/// Transient failures are injected with triggers that raise SQLSTATE 40001 (serialization_failure,
/// classified as transient by Npgsql) for the first N invocations. The invocation counter is a
/// sequence, because <c>nextval</c> is not rolled back with the transaction, which makes the number
/// of attempts observable and the tests deterministic. Outcomes are read through an independent
/// connection (committed state only).
/// </para>
/// </summary>
public sealed class AuditOutboxPostgresTransactionTests : IClassFixture<PostgresFixture>
{
    private const string SerializationFailure = "40001";
    private const string InsufficientPrivilege = "42501";

    private readonly PostgresFixture _postgres;

    public AuditOutboxPostgresTransactionTests(PostgresFixture postgres) => _postgres = postgres;

    private async Task<string> CreateDatabaseAsync(string? triggerSql = null)
    {
        var connectionString = await _postgres.CreateDatabaseAsync();

        await using (var schema = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false))
            await schema.Database.EnsureCreatedAsync();

        if (triggerSql is not null)
            await PostgresFixture.ExecuteAsync(connectionString, triggerSql);

        return connectionString;
    }

    /// <summary>Fails the first <paramref name="failures"/> inserts into <paramref name="table"/> with 40001.</summary>
    private static string TransientFailureTrigger(string table, int failures) =>
        $$"""
          CREATE SEQUENCE attempts_seq;
          CREATE FUNCTION fail_transiently() RETURNS trigger LANGUAGE plpgsql AS $f$
          BEGIN
            IF nextval('attempts_seq') <= {{failures}} THEN
              RAISE EXCEPTION 'transient failure' USING ERRCODE = '{{SerializationFailure}}';
            END IF;
            RETURN NEW;
          END $f$;
          CREATE TRIGGER fail_transiently BEFORE INSERT ON "{{table}}"
          FOR EACH ROW EXECUTE FUNCTION fail_transiently();
          """;

    private static string PermanentFailureOnAuditInsertTrigger =>
        $$"""
          CREATE FUNCTION fail_audit_insert() RETURNS trigger LANGUAGE plpgsql AS $f$
          BEGIN
            RAISE EXCEPTION 'audit insert blocked' USING ERRCODE = '{{InsufficientPrivilege}}';
          END $f$;
          CREATE TRIGGER fail_audit_insert BEFORE INSERT ON "AuditLogEntry"
          FOR EACH ROW EXECUTE FUNCTION fail_audit_insert();
          """;

    /// <summary>How many times the transient-failure trigger fired (failed attempts + the successful one).</summary>
    private static Task<long> AttemptsAsync(string connectionString) =>
        PostgresFixture.ScalarAsync(connectionString, "SELECT last_value FROM attempts_seq");

    private static TransactionScope NewScope() =>
        new(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled);

    // ---------------------------------------------------------------------------------------------
    // EnableRetryOnFailure, no caller transaction: the interceptor owns the unit of work.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_CommitsBusinessRowAndAuditLogTogether()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "ok" });
        await context.SaveChangesAsync();

        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }

    [Fact]
    public async Task SaveChanges_WithRetryEnabled_CommitsBusinessRowAndAuditLogTogether()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "ok" });
        context.SaveChanges();

        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_WhenBusinessInsertFailsTransiently_RetriesAndStoresExactlyOneAuditLog()
    {
        var connectionString = await CreateDatabaseAsync(TransientFailureTrigger("TestAuditableEntity", failures: 2));
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        var entity = new TestAuditableEntity { Name = "retried" };
        context.Entities.Add(entity);
        await context.SaveChangesAsync();

        (await AttemptsAsync(connectionString)).Should().Be(3, "two transient failures and one successful attempt");
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
        context.Database.CurrentTransaction.Should().BeNull();
        context.Entry(entity).State.Should().Be(EntityState.Unchanged);
    }

    [Fact]
    public async Task SaveChanges_WithRetryEnabled_WhenBusinessInsertFailsTransiently_RetriesAndStoresExactlyOneAuditLog()
    {
        var connectionString = await CreateDatabaseAsync(TransientFailureTrigger("TestAuditableEntity", failures: 2));
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "retried" });
        context.SaveChanges();

        (await AttemptsAsync(connectionString)).Should().Be(3);
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_WhenAuditInsertFailsTransiently_ThrowsInsteadOfReportingSuccessWithLostRow()
    {
        // Regression: the audit insert runs after the business changes were accepted, so retrying the
        // unit would find an empty tracker, commit nothing and report success while the row is lost.
        var connectionString = await CreateDatabaseAsync(TransientFailureTrigger("AuditLogEntry", failures: 1));
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "not-retriable" });
        var act = async () => await context.SaveChangesAsync();

        (await act.Should().ThrowAsync<Exception>()).Which
            .Should().Match<Exception>(e => IsPostgresError(e, SerializationFailure));
        (await AttemptsAsync(connectionString)).Should().Be(1, "the audit phase is not retried");
        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0),
            "a failed save leaves neither the business row nor an audit log behind");
    }

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_WhenTransientFailuresExceedRetryBudget_ThrowsAndLeavesNothingBehind()
    {
        var connectionString = await CreateDatabaseAsync(TransientFailureTrigger("TestAuditableEntity", failures: 1000));
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "doomed" });
        var act = async () => await context.SaveChangesAsync();

        (await act.Should().ThrowAsync<Exception>()).Which
            .Should().Match<Exception>(e => IsPostgresError(e, SerializationFailure));
        context.Database.CurrentTransaction.Should().BeNull("the local transaction must be cleaned up");
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_WhenAuditInsertFailsPermanently_DoesNotRetryAndRollsBack()
    {
        var connectionString = await CreateDatabaseAsync(PermanentFailureOnAuditInsertTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "blocked" });
        var act = async () => await context.SaveChangesAsync();

        (await act.Should().ThrowAsync<Exception>()).Which
            .Should().Match<Exception>(e => IsPostgresError(e, InsufficientPrivilege));
        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChanges_WithRetryEnabled_WhenAuditInsertFailsTransiently_ThrowsInsteadOfReportingSuccessWithLostRow()
    {
        // Sync counterpart of the async regression above (SaveWithRetry, not SaveWithRetryAsync).
        var connectionString = await CreateDatabaseAsync(TransientFailureTrigger("AuditLogEntry", failures: 1));
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "not-retriable" });
        var act = () => context.SaveChanges();

        act.Should().Throw<Exception>().Which
            .Should().Match<Exception>(e => IsPostgresError(e, SerializationFailure));
        (await AttemptsAsync(connectionString)).Should().Be(1, "the audit phase is not retried");
        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0),
            "a failed save leaves neither the business row nor an audit log behind");
    }

    [Fact]
    public async Task SaveChanges_WithRetryEnabled_WhenAuditInsertFailsPermanently_DoesNotRetryAndRollsBack()
    {
        var connectionString = await CreateDatabaseAsync(PermanentFailureOnAuditInsertTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        context.Entities.Add(new TestAuditableEntity { Name = "blocked" });
        var act = () => context.SaveChanges();

        act.Should().Throw<Exception>().Which
            .Should().Match<Exception>(e => IsPostgresError(e, InsufficientPrivilege));
        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Theory]
    [InlineData("INSERT INTO \"TestAuditableEntity\"")]
    [InlineData("INSERT INTO \"AuditLogEntry\"")]
    public async Task SaveChangesAsync_WithRetryEnabled_WhenCancelledDuringSave_RollsBackAndRecovers(string cancelBefore)
    {
        // Cancelling before the audit insert happens after the business changes were accepted, so it
        // goes through the not-retriable path and must be rethrown, not reported as success.
        var connectionString = await CreateDatabaseAsync();
        using var cts = new CancellationTokenSource();
        var canceller = new CancelOnCommandInterceptor(cts, cancelBefore);
        await using var context = PostgresAuditableDbContext.Create(
            connectionString, enableRetryOnFailure: true, additionalInterceptor: canceller);

        context.Entities.Add(new TestAuditableEntity { Name = "cancelled" });
        var act = async () => await context.SaveChangesAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        canceller.Cancelled.Should().BeTrue();
        context.Database.CurrentTransaction.Should().BeNull();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));

        context.ChangeTracker.Clear();
        context.Entities.Add(new TestAuditableEntity { Name = "recovered" });
        await context.SaveChangesAsync();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }

    private static bool IsPostgresError(Exception exception, string sqlState)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            if (current is PostgresException postgres && postgres.SqlState == sqlState)
                return true;

            if (current.InnerException is null)
                return false;
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // Caller-owned transaction.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_WhenCallerCommits_PersistsBusinessRowAndAuditLog()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = "ok" });
        await context.SaveChangesAsync();

        context.Database.CurrentTransaction.Should().BeSameAs(transaction, "the interceptor must not close the caller's transaction");
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0), "nothing is committed before the caller commits");

        await transaction.CommitAsync();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_WhenCallerRollsBackAfterSuccessfulSave_DiscardsBusinessRowAndAuditLog()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = "discarded" });
        await context.SaveChangesAsync();
        await transaction.RollbackAsync();

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0),
            "the audit log shares the caller's transaction, so it is rolled back with the business row");
    }

    [Fact]
    public async Task SaveChanges_WithCallerTransaction_WhenCallerRollsBackAfterSuccessfulSave_DiscardsBusinessRowAndAuditLog()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = "discarded" });
        context.SaveChanges();
        transaction.Rollback();

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransaction_AcrossSeveralSaves_RollsBackAllOrCommitsAllTogether()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Entities.Add(new TestAuditableEntity { Name = "first" });
            await context.SaveChangesAsync();
            context.Entities.Add(new TestAuditableEntity { Name = "second" });
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Entities.Add(new TestAuditableEntity { Name = "third" });
            await context.SaveChangesAsync();
            context.Entities.Add(new TestAuditableEntity { Name = "fourth" });
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((2, 2));
    }

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_AndCallerTransactionOutsideExecutionStrategy_IsRejectedByEfAndPersistsNothing()
    {
        // EF Core refuses user-initiated transactions under a retrying strategy unless the whole unit
        // of work runs inside strategy.ExecuteAsync. That is EF behavior, not the interceptor's: the
        // interceptor must neither mask it nor leave anything behind.
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Entities.Add(new TestAuditableEntity { Name = "rejected" });
        var act = async () => await context.SaveChangesAsync();

        await act.Should().ThrowAsync<InvalidOperationException>();
        await transaction.RollbackAsync();
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransactionInsideExecutionStrategy_WhenFailsTransiently_RetriesWholeTransaction()
    {
        var connectionString = await CreateDatabaseAsync(TransientFailureTrigger("AuditLogEntry", failures: 1));
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);
        var strategy = context.Database.CreateExecutionStrategy();
        var delegateRuns = 0;

        await strategy.ExecuteAsync(async () =>
        {
            delegateRuns++;
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Entities.Add(new TestAuditableEntity { Name = $"attempt-{delegateRuns}" });
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        delegateRuns.Should().Be(2);
        (await AttemptsAsync(connectionString)).Should().Be(2);
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1),
            "the failed first attempt must be rolled back entirely, business row included");
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task SaveChangesAsync_WithCallerTransactionInsideExecutionStrategy_WhenCallerRollsBack_DiscardsEverything()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);
        var strategy = context.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Entities.Add(new TestAuditableEntity { Name = "discarded" });
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
        });

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    // ---------------------------------------------------------------------------------------------
    // Ambient System.Transactions.TransactionScope (Npgsql enlists its connection in it).
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveChangesAsync_InsideTransactionScope_WhenScopeCompletes_PersistsBusinessRowAndAuditLog()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        using (var scope = NewScope())
        {
            context.Entities.Add(new TestAuditableEntity { Name = "ok" });
            await context.SaveChangesAsync();
            context.Database.CurrentTransaction.Should().BeNull("the ambient transaction is not an EF transaction and is not managed by the interceptor");
            scope.Complete();
        }

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }

    [Fact]
    public async Task SaveChangesAsync_InsideTransactionScope_WhenScopeIsNotCompleted_DiscardsBusinessRowAndAuditLog()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        using (NewScope())
        {
            context.Entities.Add(new TestAuditableEntity { Name = "discarded" });
            await context.SaveChangesAsync();
        }

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0),
            "the audit log must be rolled back with the business row when the ambient transaction aborts");
    }

    [Fact]
    public async Task SaveChanges_InsideTransactionScope_WhenScopeIsNotCompleted_DiscardsBusinessRowAndAuditLog()
    {
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        using (new TransactionScope())
        {
            context.Entities.Add(new TestAuditableEntity { Name = "discarded" });
            context.SaveChanges();
        }

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_InsideTransactionScope_WhenAuditInsertFails_ThrowsAndPersistsNothing()
    {
        var connectionString = await CreateDatabaseAsync(PermanentFailureOnAuditInsertTrigger);
        await using var context = PostgresAuditableDbContext.Create(connectionString);

        using (NewScope())
        {
            context.Entities.Add(new TestAuditableEntity { Name = "blocked" });
            var act = async () => await context.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_InsideBareTransactionScope_IsRejectedByEfAndPersistsNothing()
    {
        // Same EF restriction as for caller-owned transactions: the retrying strategy cannot manage an
        // ambient transaction that began outside strategy.ExecuteAsync.
        var connectionString = await CreateDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);

        using (var scope = NewScope())
        {
            context.Entities.Add(new TestAuditableEntity { Name = "rejected" });
            var act = async () => await context.SaveChangesAsync();
            await act.Should().ThrowAsync<InvalidOperationException>();
            scope.Complete();
        }

        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((0, 0));
    }

    [Fact]
    public async Task SaveChangesAsync_WithRetryEnabled_TransactionScopeInsideExecutionStrategy_WhenFailsTransiently_RetriesWholeScope()
    {
        var connectionString = await CreateDatabaseAsync(TransientFailureTrigger("AuditLogEntry", failures: 1));
        await using var context = PostgresAuditableDbContext.Create(connectionString, enableRetryOnFailure: true);
        var strategy = context.Database.CreateExecutionStrategy();
        var delegateRuns = 0;

        await strategy.ExecuteAsync(async () =>
        {
            delegateRuns++;
            using var scope = NewScope();
            context.Entities.Add(new TestAuditableEntity { Name = $"attempt-{delegateRuns}" });
            await context.SaveChangesAsync();
            scope.Complete();
        });

        delegateRuns.Should().Be(2);
        (await PostgresFixture.CountCommittedRowsAsync(connectionString)).Should().Be((1, 1));
    }
}
