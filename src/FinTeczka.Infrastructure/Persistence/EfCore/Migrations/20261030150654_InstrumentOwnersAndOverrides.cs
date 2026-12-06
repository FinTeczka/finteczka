using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class InstrumentOwnersAndOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OwnerUserId",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "InstrumentOverrides",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    InstrumentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Symbol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Isin = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    Exchange = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Type = table.Column<int>(type: "INTEGER", nullable: true),
                    Country = table.Column<string>(type: "TEXT", maxLength: 2, nullable: true),
                    Sector = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Website = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    QuoteInstrumentId = table.Column<Guid>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InstrumentOverrides", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Instruments_OwnerUserId",
                table: "Instruments",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_InstrumentOverrides_QuoteInstrumentId",
                table: "InstrumentOverrides",
                column: "QuoteInstrumentId");

            migrationBuilder.CreateIndex(
                name: "IX_InstrumentOverrides_UserId_InstrumentId",
                table: "InstrumentOverrides",
                columns: new[] { "UserId", "InstrumentId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InstrumentOverrides");

            migrationBuilder.DropIndex(
                name: "IX_Instruments_OwnerUserId",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "Instruments");
        }
    }
}
