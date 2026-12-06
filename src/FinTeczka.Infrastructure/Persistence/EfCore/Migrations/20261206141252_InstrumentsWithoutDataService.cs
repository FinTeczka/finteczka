using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <summary>
    /// Bez wycofanej usługi danych rynkowych: walor traci jej identyfikator (zapisane instalacje w usłudze usuwa <c>LegacyDataUpgrade</c>).
    /// Dane pobrane z usługi (pochodzenie <c>Hub</c>) zostają w bazie.
    /// </summary>
    public partial class InstrumentsWithoutDataService : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Instruments_DataServiceId",
                table: "Instruments");

            // SQLite usuwa kolumnę wprost (od 3.35) w transakcji migracji - DropColumn przebudowałby tabelę walorów poza transakcją
            // (tabela tymczasowa, DROP, RENAME), a przerwany start zostawiłby bazę w połowie.
            if (migrationBuilder.IsSqlite())
            {
                migrationBuilder.Sql("ALTER TABLE \"Instruments\" DROP COLUMN \"DataServiceId\";");
            }
            else
            {
                migrationBuilder.DropColumn(
                    name: "DataServiceId",
                    table: "Instruments");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DataServiceId",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Instruments_DataServiceId",
                table: "Instruments",
                column: "DataServiceId");
        }
    }
}
