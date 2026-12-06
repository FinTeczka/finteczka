using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FinTeczka.Infrastructure.Persistence.EfCore.Sealing;

/// <summary>
/// SQLite: zerowanie usuwanych i nadpisywanych danych (PRAGMA secure_delete) na każdym połączeniu. Bez tego po zaszyfrowaniu wiersza jego dawne,
/// jawne wartości zostawałyby w wolnym miejscu stron pliku bazy - do odczytania narzędziami do odzyskiwania danych z wykradzionej kopii.
/// </summary>
internal sealed class SqliteSecureDeleteInterceptor : DbConnectionInterceptor
{
    public static readonly SqliteSecureDeleteInterceptor Instance = new();

    private SqliteSecureDeleteInterceptor()
    {
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection is SqliteConnection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete=ON;";
            command.ExecuteNonQuery();
        }
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (connection is SqliteConnection)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete=ON;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
