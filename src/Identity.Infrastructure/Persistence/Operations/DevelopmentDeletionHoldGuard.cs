using System.Data;
using Identity.Infrastructure.Persistence.Database;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Holds the registered-hold barrier during a coordinated local deletion.</summary>
internal static class DevelopmentDeletionHoldGuard
{
    /// <summary>Acquires a dedicated session that blocks registered hold changes until disposed.</summary>
    /// <param name="db">The deletion context targeting the local database.</param>
    /// <param name="cancellationToken">A token for cancelling acquisition.</param>
    /// <returns>The unpooled session holding the barrier.</returns>
    internal static async Task<SqlConnection> AcquireAsync(IdentityDbContext db, CancellationToken cancellationToken)
    {
        var connectionString = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The development deletion database connection is unavailable.");
        var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand("dbo.usp_AcquireDevelopmentDeletionHoldGuard", connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 35
            };
            if (await command.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidOperationException("The development deletion hold guard returned an unexpected result.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Checks that the dedicated session still holds its deletion barrier.</summary>
    /// <param name="connection">The session returned by <see cref="AcquireAsync"/>.</param>
    /// <param name="cancellationToken">A token for cancelling the check.</param>
    /// <returns>A task completed when the barrier is confirmed.</returns>
    internal static async Task EnsureHeldAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("The development deletion hold guard connection was lost.");
        await using var command = new SqlCommand(
            "SELECT APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session');", connection);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string mode ||
            !string.Equals(mode, "Exclusive", StringComparison.Ordinal))
            throw new InvalidOperationException("The development deletion hold guard is no longer held.");
    }
}
