// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace LancacheManager.Infrastructure.Data;

/// <summary>
/// Another connection still held the advisory key when the wait bound ran out. Not an
/// <see cref="NpgsqlException"/>, so the retrying execution strategy ends on it instead of
/// queueing the same wait again.
/// </summary>
public sealed class LockBusyException(Exception failure)
    : Exception("Another task still holds a database lock this one needs", failure);

internal static class AdvisoryLockExtensions
{
    /// <summary>
    /// Takes an advisory lock, waiting at most 10 s. The server waits on an advisory lock with no
    /// limit, so a holder that never ends (a hung process, or a backend whose client is gone) would
    /// keep every waiter at its lock. Inside a transaction the bound is transaction-local; for a
    /// session lock it is set on the session. Either way it is cleared once the lock is held, so the
    /// row and table locks after it keep the server's own limit.
    /// </summary>
    internal static async Task TakeAdvisoryLockAsync(
        this DatabaseFacade database,
        FormattableString lockCall,
        CancellationToken cancellationToken)
    {
        var inTransaction = database.CurrentTransaction != null;
        try
        {
            await database.ExecuteSqlRawAsync(
                inTransaction ? "SET LOCAL lock_timeout = '10s'" : "SET lock_timeout = '10s'",
                cancellationToken);
            await database.ExecuteSqlInterpolatedAsync(lockCall, cancellationToken);
            await database.ExecuteSqlRawAsync(
                inTransaction ? "SET LOCAL lock_timeout TO DEFAULT" : "RESET lock_timeout",
                cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new LockBusyException(ex);
        }
    }
}
