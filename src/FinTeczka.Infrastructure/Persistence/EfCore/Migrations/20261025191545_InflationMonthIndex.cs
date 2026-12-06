using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class InflationMonthIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "MonthIndex",
                table: "Inflation",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MonthIndex",
                table: "Inflation");
        }
    }
}
