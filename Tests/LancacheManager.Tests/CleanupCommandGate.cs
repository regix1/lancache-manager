using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LancacheManager.Tests;

internal sealed class CleanupCommandGate : DbCommandInterceptor
{
    public Func<DbCommand, CancellationToken, Task>? NonQueryStarting { get; init; }

    public Func<DbCommand, CancellationToken, Task>? ReaderFinished { get; init; }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData evt,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (NonQueryStarting is not null)
        {
            await NonQueryStarting(command, cancellationToken);
        }

        return await base.NonQueryExecutingAsync(
            command,
            evt,
            result,
            cancellationToken);
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData evt,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (ReaderFinished is not null)
        {
            await ReaderFinished(command, cancellationToken);
        }

        return await base.ReaderExecutedAsync(
            command,
            evt,
            result,
            cancellationToken);
    }
}
