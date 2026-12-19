using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Core.PersistenceLayer.Locking;

/// <summary>A named lock held until the current transaction ends, for check-then-write rules that row locks can't guard,
/// such as "no more than N overlapping bookings": two writers would each read the same free place before either saves.</summary>
public static class ApplicationLockExtensions
{
    private const string SqlServerProvider = "Microsoft.EntityFrameworkCore.SqlServer";
    private const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";
    private const int WaitForever = -1;

    /// <summary>Waits for, then takes, the exclusive lock named <paramref name="resource"/> (up to 255 characters); commit or rollback releases it.
    /// SQL Server uses sp_getapplock. SQLite already admits one writer at a time, so there it does nothing.</summary>
    /// <exception cref="InvalidOperationException">No transaction is open on SQL Server, so the lock would end with this statement.</exception>
    /// <exception cref="NotSupportedException">The provider has no application lock.</exception>
    public static async Task AcquireApplicationLockAsync(this DatabaseFacade database, string resource, CancellationToken cancellationToken = default) =>
        _ = await TryAcquireAsync(database, resource, WaitForever, cancellationToken);

    /// <summary>Like AcquireApplicationLockAsync, but stops waiting after <paramref name="timeout"/>, so a caller can answer "busy, try again"
    /// instead of hitting the command timeout; the transaction stays usable either way.</summary>
    /// <returns>False when another transaction still held the lock when the timeout ran out.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative or longer than int.MaxValue milliseconds.</exception>
    /// <exception cref="InvalidOperationException">No transaction is open on SQL Server, so the lock would end with this statement.</exception>
    /// <exception cref="NotSupportedException">The provider has no application lock.</exception>
    public static Task<bool> TryAcquireApplicationLockAsync(this DatabaseFacade database, string resource, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        return TryAcquireAsync(database, resource, (int)timeout.TotalMilliseconds, cancellationToken);
    }

    /// <summary>sp_getapplock answers -1 for a timeout, which becomes false; any other negative answer (deadlock, cancel, error) throws.</summary>
    private static async Task<bool> TryAcquireAsync(DatabaseFacade database, string resource, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        switch (database.ProviderName)
        {
            case SqliteProvider:
                return true;

            case SqlServerProvider when database.CurrentTransaction is null:
                throw new InvalidOperationException($"The application lock '{resource}' needs an open transaction to outlast its own statement.");

            case SqlServerProvider:
                var granted = await database.SqlQuery<int>(
                    $"DECLARE @granted int; EXEC @granted = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = {timeoutMilliseconds}; IF @granted < -1 THROW 51000, 'The application lock was not granted.', 1; SELECT CASE WHEN @granted >= 0 THEN 1 ELSE 0 END AS Value;")
                    .ToListAsync(cancellationToken);
                return granted is [1];

            default:
                throw new NotSupportedException($"{database.ProviderName} has no application lock.");
        }
    }
}
