using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class Estates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "EstateId",
                table: "UtilityMeters",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EstateEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EstateId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Amount = table.Column<decimal>(type: "TEXT", nullable: false),
                    Note = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    Sealed = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EstateEntries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "EstateInspections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EstateId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    IntervalMonths = table.Column<int>(type: "INTEGER", nullable: false),
                    Performer = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    Cost = table.Column<decimal>(type: "TEXT", nullable: true),
                    Note = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Sealed = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EstateInspections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "EstateInsurances",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EstateId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Insurer = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    PolicyNumber = table.Column<string>(type: "TEXT", maxLength: 60, nullable: true),
                    Scope = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    StartDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    EndDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Premium = table.Column<decimal>(type: "TEXT", nullable: true),
                    SumInsured = table.Column<decimal>(type: "TEXT", nullable: true),
                    Note = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Sealed = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EstateInsurances", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Estates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Address = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    LandRegistryNumber = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    PlotNumber = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Area = table.Column<decimal>(type: "TEXT", nullable: true),
                    YearBuilt = table.Column<int>(type: "INTEGER", nullable: true),
                    PurchaseDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    PurchasePrice = table.Column<decimal>(type: "TEXT", nullable: true),
                    EstimatedValue = table.Column<decimal>(type: "TEXT", nullable: true),
                    IsRented = table.Column<bool>(type: "INTEGER", nullable: false),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Sealed = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Estates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_UtilityMeters_EstateId",
                table: "UtilityMeters",
                column: "EstateId");

            migrationBuilder.CreateIndex(
                name: "IX_EstateEntries_OwnerUserId_EstateId_Date",
                table: "EstateEntries",
                columns: new[] { "OwnerUserId", "EstateId", "Date" });

            migrationBuilder.CreateIndex(
                name: "IX_EstateInspections_OwnerUserId_EstateId",
                table: "EstateInspections",
                columns: new[] { "OwnerUserId", "EstateId" });

            migrationBuilder.CreateIndex(
                name: "IX_EstateInsurances_OwnerUserId_EstateId",
                table: "EstateInsurances",
                columns: new[] { "OwnerUserId", "EstateId" });

            migrationBuilder.CreateIndex(
                name: "IX_Estates_OwnerUserId",
                table: "Estates",
                column: "OwnerUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EstateEntries");

            migrationBuilder.DropTable(
                name: "EstateInspections");

            migrationBuilder.DropTable(
                name: "EstateInsurances");

            migrationBuilder.DropTable(
                name: "Estates");

            migrationBuilder.DropIndex(
                name: "IX_UtilityMeters_EstateId",
                table: "UtilityMeters");

            migrationBuilder.DropColumn(
                name: "EstateId",
                table: "UtilityMeters");
        }
    }
}
