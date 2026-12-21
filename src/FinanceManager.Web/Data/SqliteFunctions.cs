using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FinanceManager.Web.Data;

/// <summary>Registers the app's own SQL functions on every connection: SQLite's <c>lower</c> and <c>LIKE</c> only
/// know ASCII, so "Ärzte" would not match "ärzte".</summary>
internal sealed class SqliteFunctions : DbConnectionInterceptor
{
    public const string Lower = "fm_lower";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Register(connection);

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
    {
        Register(connection);
        return Task.CompletedTask;
    }

    private static void Register(DbConnection connection)
    {
        if (connection is SqliteConnection sqlite)
            sqlite.CreateFunction(Lower, (string? value) => value?.ToLowerInvariant(), isDeterministic: true);
    }
}
