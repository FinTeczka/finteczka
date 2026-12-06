using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class TargetPrice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Fundamentals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    InstrumentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Symbol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    FetchedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DataJson = table.Column<string>(type: "TEXT", nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Fundamentals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TargetPriceAssumptions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    InstrumentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Eps = table.Column<decimal>(type: "TEXT", nullable: true),
                    RevenuePerShare = table.Column<decimal>(type: "TEXT", nullable: true),
                    PeMedian = table.Column<decimal>(type: "TEXT", nullable: true),
                    PeHigh = table.Column<decimal>(type: "TEXT", nullable: true),
                    PeLow = table.Column<decimal>(type: "TEXT", nullable: true),
                    PsMedian = table.Column<decimal>(type: "TEXT", nullable: true),
                    PsHigh = table.Column<decimal>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TargetPriceAssumptions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Fundamentals_InstrumentId",
                table: "Fundamentals",
                column: "InstrumentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TargetPriceAssumptions_UserId_InstrumentId",
                table: "TargetPriceAssumptions",
                columns: new[] { "UserId", "InstrumentId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Fundamentals");

            migrationBuilder.DropTable(
                name: "TargetPriceAssumptions");
        }
    }
}
