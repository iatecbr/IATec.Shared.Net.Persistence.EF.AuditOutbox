using System.Runtime.CompilerServices;
using IATec.Shared.Domain.Contracts.Entities;
using IATec.Shared.Persistence.EF.AuditOutbox.Abstractions;
using IATec.Shared.Persistence.EF.AuditOutbox.Configuration;
using IATec.Shared.Persistence.EF.AuditOutbox.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Interception;

/// <summary>
/// Intercepts <see cref="DbContext.SaveChanges()"/> / <see cref="DbContext.SaveChangesAsync"/> to
/// capture audit information for every tracked <see cref="IEntity"/> in an Added, Modified or
/// Deleted state, and (in later phases) to insert the corresponding <c>AuditLogEntry</c> rows in
/// the same transaction as the business operation.
/// </summary>
/// <remarks>
/// This interceptor is the single audit mechanism for audited entities (Requirement 1.4). The core
/// repository no longer captures or dispatches audit logs; auditing lives entirely here and works
/// in two phases:
/// <list type="number">
/// <item>
/// <description>
/// <b>Capture</b> (this phase, <see cref="SavingChanges"/> / <see cref="SavingChangesAsync"/>):
/// inspect the <see cref="ChangeTracker"/> and record, for each audited entity, its source,
/// resolved action and log content. The content MUST be read here, before persistence, because
/// deleted rows (and their values) are gone afterwards and the tracker states reset to
/// <c>Unchanged</c> after a successful save; this also lets Deleted actions capture the entity
/// state being removed.
/// </description>
/// </item>
/// <item>
/// <description>
/// <b>Materialize</b> (<see cref="SavedChanges"/> / <see cref="SavedChangesAsync"/>): once
/// database-generated keys are assigned, resolve each entity's owner and the current user, build
/// the payload and insert the <c>AuditLogEntry</c> rows in the same unit of work/transaction as
/// the business operation.
/// </description>
/// </item>
/// </list>
/// <para>
/// <b>Atomicity.</b> The <c>AuditLogEntry</c> rows are inserted through a second
/// <see cref="DbContext.SaveChanges()"/> on the same context. When the business operation already
/// runs inside a caller transaction (<see cref="DatabaseFacade.CurrentTransaction"/> or an ambient
/// <see cref="System.Transactions.Transaction"/> — e.g. opened by the core
/// <c>GenericTransaction</c>), the log insert simply enlists in it and the caller keeps full control
/// of commit/rollback. When there is no caller transaction and there is something to audit, the
/// interceptor opens a <b>local</b> transaction in the capture phase, <i>before</i> the business
/// statements execute, so the business save and the log insert run in the same transaction; it is
/// committed only after both succeeded and rolled back (disposed) when either fails, is cancelled
/// or hits a concurrency conflict (Requirement 4.3/4.4).
/// </para>
/// <para>
/// <b>Re-entrancy.</b> Inserting the <c>AuditLogEntry</c> rows triggers another
/// <c>SaveChanges</c>, which re-enters this interceptor. <c>AuditLogEntry</c> is not an
/// <see cref="IEntity"/> so it is never captured, but to keep the materialize path from re-entering
/// itself a per-context guard flag is raised while the logs are being inserted; the nested
/// capture/materialize cycle becomes a no-op.
/// </para>
/// The captured state is stored per <see cref="DbContext"/> instance via a
/// <see cref="ConditionalWeakTable{TKey,TValue}"/>: a context is scoped and single-threaded, so one
/// capture list per context instance is sufficient and safe, and the entry is released automatically
/// when the context is garbage collected.
/// </remarks>
public sealed class AuditOutboxSaveChangesInterceptor : SaveChangesInterceptor
{
    private static readonly IReadOnlyDictionary<EntityState, string> StateToAction =
        new Dictionary<EntityState, string>
        {
            [EntityState.Added] = AuditActions.Added,
            [EntityState.Modified] = AuditActions.Modified,
            [EntityState.Deleted] = AuditActions.Deleted
        };

    private static readonly ConditionalWeakTable<DbContext, List<CapturedEntry>> CapturedByContext = new();

    // Marks contexts that are currently inside the materialize phase, so the nested SaveChanges
    // that persists the AuditLogEntry rows does not re-enter the capture/materialize cycle.
    private static readonly ConditionalWeakTable<DbContext, object> MaterializingContexts = new();

    private static readonly object MaterializingMarker = new();

    // Local transactions opened by this interceptor (no caller transaction) for the save in flight.
    private static readonly ConditionalWeakTable<DbContext, IDbContextTransaction> OwnedTransactions = new();

    // DbContext.SaveChangesFailed also fires for DbUpdateConcurrencyException, which EF Core does not
    // route through the interceptor's SaveChangesFailed; it is subscribed while a local transaction
    // is open so that path rolls back too (AbortSave is idempotent). The nested audit-insert save is
    // ignored: its failure propagates out of Materialize and aborts the outer save, which rolls back.
    private static readonly EventHandler<SaveChangesFailedEventArgs> AbortOnSaveChangesFailed =
        static (sender, _) =>
        {
            var context = (DbContext)sender!;
            if (!IsMaterializing(context))
                AbortSave(context);
        };

    private readonly AuditOutboxOptions _options;
    private readonly ICurrentUser _currentUser;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditOutboxSaveChangesInterceptor"/> class.
    /// </summary>
    /// <param name="options">The audit outbox configuration (e.g. the container key for payloads).</param>
    /// <param name="currentUser">Supplies the identifier of the user associated with the operation.</param>
    /// <remarks>
    /// The dependencies are kept on the interceptor so later sub-tasks (payload construction and
    /// <c>AuditLogEntry</c> insertion) can use them without changing the public surface. This phase
    /// only performs the capture and does not yet read them.
    /// </remarks>
    public AuditOutboxSaveChangesInterceptor(AuditOutboxOptions options, ICurrentUser currentUser)
    {
        _options = options;
        _currentUser = currentUser;
    }

    /// <summary>
    /// Captures the audit information from the change tracker before the changes are persisted.
    /// </summary>
    /// <param name="eventData">Contextual information about the save operation.</param>
    /// <param name="result">The current interception result.</param>
    /// <returns>The unmodified interception result; this phase does not alter the save.</returns>
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        var context = eventData.Context;
        if (context is null || IsMaterializing(context))
            return base.SavingChanges(eventData, result);

        AbortSave(context);

        try
        {
            if (CapturePending(context) && !HasCallerTransaction(context))
                TrackOwnedTransaction(context, context.Database.BeginTransaction());
        }
        catch
        {
            AbortSave(context);
            throw;
        }

        return base.SavingChanges(eventData, result);
    }

    /// <summary>
    /// Captures the audit information from the change tracker before the changes are persisted.
    /// </summary>
    /// <param name="eventData">Contextual information about the save operation.</param>
    /// <param name="result">The current interception result.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the task to complete.</param>
    /// <returns>The unmodified interception result; this phase does not alter the save.</returns>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        var context = eventData.Context;
        if (context is null || IsMaterializing(context))
            return await base.SavingChangesAsync(eventData, result, cancellationToken);

        await AbortSaveAsync(context);

        try
        {
            if (CapturePending(context) && !HasCallerTransaction(context))
                TrackOwnedTransaction(context, await context.Database.BeginTransactionAsync(cancellationToken));
        }
        catch
        {
            await AbortSaveAsync(context);
            throw;
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// Materializes and inserts the captured audit entries after the business changes are persisted
    /// and database-generated keys have been assigned.
    /// </summary>
    /// <param name="eventData">Contextual information about the save operation.</param>
    /// <param name="result">The number of state entries written to the database.</param>
    /// <returns>The unmodified save result.</returns>
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        var context = eventData.Context;
        if (context is null || IsMaterializing(context))
            return base.SavedChanges(eventData, result);

        // A failure here surfaces through SaveChangesFailed, which rolls the local transaction back.
        Materialize(context);
        CommitOwnedTransaction(context);

        return base.SavedChanges(eventData, result);
    }

    /// <summary>
    /// Materializes and inserts the captured audit entries after the business changes are persisted
    /// and database-generated keys have been assigned.
    /// </summary>
    /// <param name="eventData">Contextual information about the save operation.</param>
    /// <param name="result">The number of state entries written to the database.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the task to complete.</param>
    /// <returns>The unmodified save result.</returns>
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        var context = eventData.Context;
        if (context is null || IsMaterializing(context))
            return await base.SavedChangesAsync(eventData, result, cancellationToken);

        await MaterializeAsync(context, cancellationToken);
        await CommitOwnedTransactionAsync(context, cancellationToken);

        return await base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// Rolls back the local transaction and discards the captured entries when the save (business
    /// or audit insert) fails.
    /// </summary>
    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is { } context && !IsMaterializing(context))
            AbortSave(context);

        base.SaveChangesFailed(eventData);
    }

    /// <inheritdoc cref="SaveChangesFailed"/>
    public override async Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && !IsMaterializing(context))
            await AbortSaveAsync(context);

        await base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    /// <summary>
    /// Rolls back the local transaction and discards the captured entries when the save is cancelled.
    /// </summary>
    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        if (eventData.Context is { } context && !IsMaterializing(context))
            AbortSave(context);

        base.SaveChangesCanceled(eventData);
    }

    /// <inheritdoc cref="SaveChangesCanceled"/>
    public override async Task SaveChangesCanceledAsync(
        DbContextEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && !IsMaterializing(context))
            await AbortSaveAsync(context);

        await base.SaveChangesCanceledAsync(eventData, cancellationToken);
    }

    private static bool IsMaterializing(DbContext context) => MaterializingContexts.TryGetValue(context, out _);

    /// <summary>
    /// Whether the save already runs inside a transaction owned by the caller (explicit
    /// <see cref="DatabaseFacade.BeginTransaction()"/> or an ambient
    /// <see cref="System.Transactions.TransactionScope"/>), which the interceptor must not manage.
    /// </summary>
    private static bool HasCallerTransaction(DbContext context)
    {
        return context.Database.CurrentTransaction is not null ||
               System.Transactions.Transaction.Current is not null;
    }

    private static void TrackOwnedTransaction(DbContext context, IDbContextTransaction transaction)
    {
        OwnedTransactions.AddOrUpdate(context, transaction);
        context.SaveChangesFailed += AbortOnSaveChangesFailed;
    }

    private static bool TryReleaseOwnedTransaction(DbContext context, out IDbContextTransaction transaction)
    {
        if (!OwnedTransactions.TryGetValue(context, out transaction!))
            return false;

        OwnedTransactions.Remove(context);
        context.SaveChangesFailed -= AbortOnSaveChangesFailed;
        return true;
    }

    private static void CommitOwnedTransaction(DbContext context)
    {
        if (!TryReleaseOwnedTransaction(context, out var transaction))
            return;

        using (transaction)
            transaction.Commit();
    }

    private static async Task CommitOwnedTransactionAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (!TryReleaseOwnedTransaction(context, out var transaction))
            return;

        await using (transaction)
            await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Discards the captured entries and rolls back the local transaction (if any) of the save in
    /// flight, leaving the context ready for a new save. Disposing an uncommitted transaction rolls
    /// it back without masking the exception that aborted the save.
    /// </summary>
    private static void AbortSave(DbContext context)
    {
        CapturedByContext.Remove(context);

        if (TryReleaseOwnedTransaction(context, out var transaction))
            transaction.Dispose();
    }

    /// <inheritdoc cref="AbortSave"/>
    private static async ValueTask AbortSaveAsync(DbContext context)
    {
        CapturedByContext.Remove(context);

        if (TryReleaseOwnedTransaction(context, out var transaction))
            await transaction.DisposeAsync();
    }

    /// <summary>
    /// Builds the <see cref="AuditLogEntry"/> rows from the entries captured for the given context
    /// and inserts them in the same unit of work/transaction as the business operation.
    /// </summary>
    /// <remarks>
    /// The captured entries are removed from the per-context table first, so a re-entrant save (or
    /// a subsequent save on the same context) does not observe or re-insert them. When there are no
    /// captured entries, or when the context is already inside the materialize phase, this is a
    /// no-op. The insert runs in the transaction already active for the business save (caller's or
    /// the local one opened in the capture phase). If it fails, the rows added here are detached so
    /// a later save on the same context does not retry them. Atomicity and re-entrancy are described
    /// in the type-level remarks.
    /// </remarks>
    private void Materialize(DbContext context)
    {
        if (!TryBeginMaterialize(context, out var entries))
            return;

        try
        {
            if (!TryBuildLogEntries(entries, out var logEntries))
                return;

            // Primary idempotency guard: drop entries whose DedupKey already exists, so a unique
            // index violation does not invalidate the business transaction on engines that abort it.
            var newEntries = FilterNewEntries(context, logEntries);
            if (newEntries.Count == 0)
                return;

            context.Set<AuditLogEntry>().AddRange(newEntries);

            // A DedupKey unique violation that slips past the pre-check (concurrent writer) is NOT
            // swallowed: on PostgreSQL it aborts the whole transaction, so reporting success would
            // let the commit silently roll the business operation back. It propagates like any other
            // failure and the business save fails with it.
            try
            {
                context.SaveChanges();
            }
            catch
            {
                DetachLogEntries(context, newEntries);
                throw;
            }
        }
        finally
        {
            EndMaterialize(context);
        }
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="Materialize"/>.
    /// </summary>
    private async ValueTask MaterializeAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (!TryBeginMaterialize(context, out var entries))
            return;

        try
        {
            if (!TryBuildLogEntries(entries, out var logEntries))
                return;

            // Primary idempotency guard: drop entries whose DedupKey already exists, so a unique
            // index violation does not invalidate the business transaction on engines that abort it.
            var newEntries = await FilterNewEntriesAsync(context, logEntries, cancellationToken);
            if (newEntries.Count == 0)
                return;

            await context.Set<AuditLogEntry>().AddRangeAsync(newEntries, cancellationToken);

            // See Materialize: a unique violation propagates instead of being reported as success.
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                DetachLogEntries(context, newEntries);
                throw;
            }
        }
        finally
        {
            EndMaterialize(context);
        }
    }

    /// <summary>
    /// Removes and returns the captured entries for the context, raising the per-context
    /// re-entrancy guard. Returns <c>false</c> (without raising the guard) when there is nothing to
    /// materialize or when the context is already materializing.
    /// </summary>
    private static bool TryBeginMaterialize(DbContext context, out List<CapturedEntry> entries)
    {
        entries = [];

        if (!CapturedByContext.TryGetValue(context, out var captured) || captured.Count == 0)
        {
            // Clear any empty bucket so it does not linger on the context.
            CapturedByContext.Remove(context);
            return false;
        }

        // Take ownership of the captured entries and clear them so they are materialized once.
        CapturedByContext.Remove(context);
        entries = captured;

        MaterializingContexts.AddOrUpdate(context, MaterializingMarker);
        return true;
    }

    /// <summary>
    /// Lowers the per-context re-entrancy guard.
    /// </summary>
    private static void EndMaterialize(DbContext context)
    {
        MaterializingContexts.Remove(context);
    }

    /// <summary>
    /// Builds the <see cref="AuditLogEntry"/> rows from the captured entries, resolving each
    /// entity's owner (now that database-generated keys are assigned) and the current user, and
    /// constructing the stable payload and deduplication key via <see cref="PayloadFactory"/>.
    /// </summary>
    /// <returns><c>true</c> when at least one entry was produced; otherwise <c>false</c>.</returns>
    private bool TryBuildLogEntries(List<CapturedEntry> entries, out List<AuditLogEntry> logEntries)
    {
        logEntries = new List<AuditLogEntry>(entries.Count);

        var userId = _currentUser.UserId;
        var createdAt = DateTime.UtcNow;

        foreach (var entry in entries)
        {
            // Owner is resolved here, after persistence, so database-generated keys are reflected.
            var owner = entry.Entity.GetOwner();

            var payload = PayloadFactory.Create(
                _options.ContainerKey,
                entry.Source,
                owner,
                entry.Action,
                userId,
                entry.Content);

            logEntries.Add(new AuditLogEntry
            {
                PayloadJson = payload.PayloadJson,
                DedupKey = payload.DedupKey,
                CreatedAt = createdAt,
                Status = AuditLogStatus.Pending,
                RetryCount = 0
            });
        }

        return logEntries.Count > 0;
    }

    /// <summary>
    /// Filters out entries that would violate the <c>DedupKey</c> unique index, acting as the
    /// primary (pre-insert) idempotency guard.
    /// </summary>
    /// <remarks>
    /// Two levels of deduplication are applied:
    /// <list type="number">
    /// <item><description>
    /// <b>Within the batch:</b> two identical payloads produced by the same save share a
    /// <c>DedupKey</c>; only the first occurrence is kept.
    /// </description></item>
    /// <item><description>
    /// <b>Against the database:</b> a provider-agnostic <c>Contains</c> query resolves which of the
    /// candidate keys already exist and removes them from the batch.
    /// </description></item>
    /// </list>
    /// This pre-check is the only place where duplicates are discarded. The unique index remains
    /// the final safeguard, but a violation of it (e.g. a concurrent writer inserting the same key
    /// between the check and the insert) fails the save instead of being swallowed: on engines that
    /// abort the transaction on error (PostgreSQL) a swallowed violation would turn the commit into a
    /// silent rollback of the business operation.
    /// </remarks>
    private static List<AuditLogEntry> FilterNewEntries(DbContext context, List<AuditLogEntry> logEntries)
    {
        var candidates = DeduplicateWithinBatch(logEntries, out var candidateKeys);
        if (candidates.Count == 0)
            return candidates;

        var existingKeys = context.Set<AuditLogEntry>()
            .Where(e => candidateKeys.Contains(e.DedupKey))
            .Select(e => e.DedupKey)
            .ToList();

        return RemoveExisting(candidates, existingKeys);
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="FilterNewEntries"/>.
    /// </summary>
    private static async Task<List<AuditLogEntry>> FilterNewEntriesAsync(
        DbContext context,
        List<AuditLogEntry> logEntries,
        CancellationToken cancellationToken)
    {
        var candidates = DeduplicateWithinBatch(logEntries, out var candidateKeys);
        if (candidates.Count == 0)
            return candidates;

        var existingKeys = await context.Set<AuditLogEntry>()
            .Where(e => candidateKeys.Contains(e.DedupKey))
            .Select(e => e.DedupKey)
            .ToListAsync(cancellationToken);

        return RemoveExisting(candidates, existingKeys);
    }

    /// <summary>
    /// Removes entries that repeat a <c>DedupKey</c> already seen earlier in the same batch,
    /// returning the surviving entries and the distinct set of their keys.
    /// </summary>
    private static List<AuditLogEntry> DeduplicateWithinBatch(
        List<AuditLogEntry> logEntries,
        out HashSet<string> candidateKeys)
    {
        candidateKeys = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<AuditLogEntry>(logEntries.Count);

        foreach (var entry in logEntries)
        {
            if (candidateKeys.Add(entry.DedupKey))
                candidates.Add(entry);
        }

        return candidates;
    }

    /// <summary>
    /// Returns the entries whose <c>DedupKey</c> is not present in <paramref name="existingKeys"/>.
    /// </summary>
    private static List<AuditLogEntry> RemoveExisting(
        List<AuditLogEntry> candidates,
        List<string> existingKeys)
    {
        if (existingKeys.Count == 0)
            return candidates;

        var existing = new HashSet<string>(existingKeys, StringComparer.Ordinal);
        return candidates.Where(e => !existing.Contains(e.DedupKey)).ToList();
    }

    /// <summary>
    /// Detaches the <see cref="AuditLogEntry"/> rows this interceptor added and that are still
    /// pending after a failed insert, so a later save on the same context does not
    /// retry them.
    /// </summary>
    private static void DetachLogEntries(DbContext context, List<AuditLogEntry> logEntries)
    {
        foreach (var logEntry in logEntries)
        {
            var entry = context.Entry(logEntry);
            if (entry.State == EntityState.Added)
                entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Reads the change tracker and records the pending audit information for each tracked
    /// <see cref="IEntity"/> in an Added, Modified or Deleted state (including an Unchanged root
    /// whose owned members changed), storing it in the per-context capture list.
    /// </summary>
    /// <remarks>
    /// The content is captured here because deleted rows must be read before persistence (including
    /// for Deleted actions, whose values are gone after the save). The owner is deliberately NOT
    /// resolved yet: for Added entities the identity key is only assigned after the save, so owner
    /// resolution is deferred to the materialize phase, using the same captured entity reference.
    /// </remarks>
    /// <param name="context">The context whose change tracker is being inspected.</param>
    /// <returns><c>true</c> when at least one auditable entry was captured.</returns>
    private static bool CapturePending(DbContext context)
    {
        var captured = new List<CapturedEntry>();

        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.Entity is not IEntity entity)
                continue;

            var source = entity.GetSourceType();
            if (source is null)
                continue;

            var action = ResolveAction(entry);
            if (action is null)
                continue;

            // Content MUST be read here, before persistence, because the row (and its values) are
            // gone after the DELETE executes. Capturing in SavingChanges means the entity is still
            // fully populated in the change tracker, so GetLogContent() returns the deleted entity's
            // state for Deleted actions too (the remote audit service requires a non-empty content).
            var content = entity.GetLogContent();

            captured.Add(new CapturedEntry(entity, source.Value, action, content));
        }

        if (captured.Count == 0)
            return false;

        CapturedByContext.AddOrUpdate(context, captured);
        return true;
    }

    /// <summary>
    /// Resolves the audit action for a root entity entry, returning <c>null</c> when the entry is
    /// not auditable.
    /// </summary>
    /// <remarks>
    /// Besides the direct Added/Modified/Deleted states, an entity is also considered modified when
    /// it appears as Unchanged but owns a value object (owned type) that was changed. Replacing an
    /// owned instance leaves the root Unchanged while the owned entries are marked Added/Deleted, so
    /// this method attributes that change back to the owning entity.
    /// </remarks>
    private static string? ResolveAction(EntityEntry entry)
    {
        if (StateToAction.TryGetValue(entry.State, out var action))
            return action;

        if (entry.State == EntityState.Unchanged && HasModifiedOwnedMembers(entry))
            return AuditActions.Modified;

        return null;
    }

    /// <summary>
    /// Determines whether any owned reference of the given entry has pending changes.
    /// </summary>
    private static bool HasModifiedOwnedMembers(EntityEntry entry)
    {
        // Owned value objects (e.g. mapped via OwnsOne) surface as owned reference entries.
        // Replacing the owned instance marks these targets as Added/Deleted/Modified while the
        // owning root stays Unchanged, so inspecting them detects the change.
        foreach (var reference in entry.References)
        {
            if (reference.TargetEntry is { } target && target.Metadata.IsOwned() && IsChanged(target))
                return true;
        }

        return false;
    }

    private static bool IsChanged(EntityEntry entry)
    {
        return entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted;
    }

    /// <summary>
    /// Audit information captured from the change tracker before persistence, keeping a reference
    /// to the tracked entity so its owner can be resolved after the save, once database-generated
    /// keys have been assigned.
    /// </summary>
    /// <param name="Entity">The tracked entity the log refers to.</param>
    /// <param name="Source">The source type value of the entity.</param>
    /// <param name="Action">The action performed: <c>ADDED</c>, <c>MODIFIED</c> or <c>DELETED</c>.</param>
    /// <param name="Content">Content to log, captured before persistence (includes deleted entities).</param>
    private sealed record CapturedEntry(IEntity Entity, string Source, string Action, object? Content);

    /// <summary>
    /// Canonical audit action strings used in the outbox payload.
    /// </summary>
    private static class AuditActions
    {
        public const string Added = "ADDED";
        public const string Modified = "MODIFIED";
        public const string Deleted = "DELETED";
    }
}
