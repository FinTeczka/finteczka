using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class UserSettingsEncryption : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "TargetPriceAssumptions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OwnerUserId",
                table: "SecuritiesAccounts",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "SecuritiesAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OwnerUserId",
                table: "CashAccounts",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "CashAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "UserSettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Sealed = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserSettings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SecuritiesAccounts_OwnerUserId",
                table: "SecuritiesAccounts",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CashAccounts_OwnerUserId",
                table: "CashAccounts",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_UserSettings_OwnerUserId_Key",
                table: "UserSettings",
                columns: new[] { "OwnerUserId", "Key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserSettings");

            migrationBuilder.DropIndex(
                name: "IX_SecuritiesAccounts_OwnerUserId",
                table: "SecuritiesAccounts");

            migrationBuilder.DropIndex(
                name: "IX_CashAccounts_OwnerUserId",
                table: "CashAccounts");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "TargetPriceAssumptions");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "SecuritiesAccounts");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "SecuritiesAccounts");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "CashAccounts");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "CashAccounts");
        }
    }
}
