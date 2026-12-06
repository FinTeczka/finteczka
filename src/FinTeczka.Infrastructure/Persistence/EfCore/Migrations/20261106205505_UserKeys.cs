using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class UserKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "UtilityReadings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "UtilityMeters",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "UserAreaKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Area = table.Column<int>(type: "INTEGER", nullable: false),
                    Wrapped = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserAreaKeys", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UserKeySessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Wrapped = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserKeySessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UserKeySets",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PasswordSalt = table.Column<string>(type: "TEXT", nullable: false),
                    PasswordIterations = table.Column<int>(type: "INTEGER", nullable: false),
                    PepperId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    PasswordWrap = table.Column<string>(type: "TEXT", nullable: true),
                    RecoverySalt = table.Column<string>(type: "TEXT", nullable: false),
                    RecoveryWrap = table.Column<string>(type: "TEXT", nullable: false),
                    RecoveryCreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EmergencyWrap = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserKeySets", x => x.UserId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_UserAreaKeys_UserId",
                table: "UserAreaKeys",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_UserKeySessions_ExpiresAtUtc",
                table: "UserKeySessions",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_UserKeySessions_UserId",
                table: "UserKeySessions",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserAreaKeys");

            migrationBuilder.DropTable(
                name: "UserKeySessions");

            migrationBuilder.DropTable(
                name: "UserKeySets");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "UtilityReadings");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "UtilityMeters");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "Users");
        }
    }
}
