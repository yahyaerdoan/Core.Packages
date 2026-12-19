using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Core.PersistenceLayer.Locking;

/// <summary>A named lock held until the current transaction ends, for check-then-write rules that row locks can't guard,
/// such as "no more than N overlapping bookings": two writers would each read the same free place before either saves.</summary>
public static class ApplicationLockExtensions
{
    private const string SqlServerProvider = "Microsoft.EntityFrameworkCore.SqlServer";
    private const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>Waits for, then takes, the exclusive lock named <paramref name="resource"/> (up to 255 characters); commit or rollback releases it.
    /// SQL Server uses sp_getapplock. SQLite already admits one writer at a time, so there it does nothing.</summary>
    /// <exception cref="InvalidOperationException">No transaction is open on SQL Server, so the lock would end with this statement.</exception>
    /// <exception cref="NotSupportedException">The provider has no application lock.</exception>
    public static async Task AcquireApplicationLockAsync(this DatabaseFacade database, string resource, CancellationToken cancellationToken = default)
    {
        switch (database.ProviderName)
        {
            case SqliteProvider:
                return;

            case SqlServerProvider when database.CurrentTransaction is null:
                throw new InvalidOperationException($"The application lock '{resource}' needs an open transaction to outlast its own statement.");

            case SqlServerProvider:
                _ = await database.ExecuteSqlAsync(
                    $"DECLARE @granted int; EXEC @granted = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction'; IF @granted < 0 THROW 51000, 'The application lock was not granted.', 1;",
                    cancellationToken);
                return;

            default:
                throw new NotSupportedException($"{database.ProviderName} has no application lock.");
        }
    }
}
