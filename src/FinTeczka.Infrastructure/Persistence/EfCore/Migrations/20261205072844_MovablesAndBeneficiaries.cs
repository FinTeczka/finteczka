using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class MovablesAndBeneficiaries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "MovableId",
                table: "RedFolder",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Beneficiaries",
                table: "BrokerAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RedFolder_MovableId",
                table: "RedFolder",
                column: "MovableId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RedFolder_MovableId",
                table: "RedFolder");

            migrationBuilder.DropColumn(
                name: "MovableId",
                table: "RedFolder");

            migrationBuilder.DropColumn(
                name: "Beneficiaries",
                table: "BrokerAccounts");
        }
    }
}
