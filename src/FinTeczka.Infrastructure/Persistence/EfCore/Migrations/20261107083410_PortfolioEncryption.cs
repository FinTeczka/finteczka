using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class PortfolioEncryption : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Transactions_BrokerAccountId_ExternalId",
                table: "Transactions");

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "Transactions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "TaxLosses",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "ImportBatches",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "BrokerAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "InstrumentAliases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TargetInstrumentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InstrumentAliases", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InstrumentAliases");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "Transactions");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "TaxLosses");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "ImportBatches");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "BrokerAccounts");

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_BrokerAccountId_ExternalId",
                table: "Transactions",
                columns: new[] { "BrokerAccountId", "ExternalId" });
        }
    }
}
