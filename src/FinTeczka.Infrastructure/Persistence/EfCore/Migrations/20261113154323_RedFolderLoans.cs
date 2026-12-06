using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class RedFolderLoans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LoanId",
                table: "RedFolder",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RedFolder_LoanId",
                table: "RedFolder",
                column: "LoanId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RedFolder_LoanId",
                table: "RedFolder");

            migrationBuilder.DropColumn(
                name: "LoanId",
                table: "RedFolder");
        }
    }
}
