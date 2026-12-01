using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;

/// <summary>
/// Cancels a <see cref="CancellationTokenSource"/> at an exact, observable point of a save: right
/// before the first command whose text contains <c>commandTextFragment</c> executes. Because the
/// cancellation is raised by the save's own command pipeline (not by a timer), the point where the
/// save is cancelled is deterministic — no sleeps, no races. Synchronous commands cannot observe a
/// token, so the sync overrides throw <see cref="OperationCanceledException"/> the way a caller that
/// honors the token would.
/// </summary>
internal sealed class CancelOnCommandInterceptor : DbCommandInterceptor
{
    private readonly CancellationTokenSource _source;
    private readonly string _commandTextFragment;

    public CancelOnCommandInterceptor(CancellationTokenSource source, string commandTextFragment)
    {
        _source = source;
        _commandTextFragment = commandTextFragment;
    }

    /// <summary>Whether the awaited command was reached and the token cancelled.</summary>
    public bool Cancelled { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        CancelIfMatches(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        CancelIfMatches(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        if (CancelIfMatches(command))
            _source.Token.ThrowIfCancellationRequested();

        return base.ReaderExecuting(command, eventData, result);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        if (CancelIfMatches(command))
            _source.Token.ThrowIfCancellationRequested();

        return base.NonQueryExecuting(command, eventData, result);
    }

    private bool CancelIfMatches(DbCommand command)
    {
        if (Cancelled || !command.CommandText.Contains(_commandTextFragment, StringComparison.Ordinal))
            return false;

        Cancelled = true;
        _source.Cancel();
        return true;
    }
}
