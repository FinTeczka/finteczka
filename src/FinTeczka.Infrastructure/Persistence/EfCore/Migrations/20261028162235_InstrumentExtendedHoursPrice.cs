using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class InstrumentExtendedHoursPrice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ExtendedPrice",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExtendedPriceTimeUtc",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ExtendedSession",
                table: "Instruments",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExtendedPrice",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "ExtendedPriceTimeUtc",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "ExtendedSession",
                table: "Instruments");
        }
    }
}
