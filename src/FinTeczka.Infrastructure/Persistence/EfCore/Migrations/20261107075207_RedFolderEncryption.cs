using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class RedFolderEncryption : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PrivateKeyWrap",
                table: "UserKeySets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PublicKey",
                table: "UserKeySets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AnswersSealed",
                table: "RedFolderRecipients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AnswersVerifier",
                table: "RedFolderRecipients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "RedFolderRecipients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "RedFolderAlerts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "RedFolderAlertEvents",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "RedFolder",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RedFolderPreparedPdfs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PreparedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SourceStamp = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Pdf = table.Column<string>(type: "TEXT", nullable: false),
                    Sealed = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RedFolderPreparedPdfs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ShareKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    GranteeUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Area = table.Column<int>(type: "INTEGER", nullable: false),
                    AreaKeyId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Wrapped = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShareKeys", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderPreparedPdfs_OwnerUserId",
                table: "RedFolderPreparedPdfs",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ShareKeys_GranteeUserId",
                table: "ShareKeys",
                column: "GranteeUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ShareKeys_OwnerUserId",
                table: "ShareKeys",
                column: "OwnerUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RedFolderPreparedPdfs");

            migrationBuilder.DropTable(
                name: "ShareKeys");

            migrationBuilder.DropColumn(
                name: "PrivateKeyWrap",
                table: "UserKeySets");

            migrationBuilder.DropColumn(
                name: "PublicKey",
                table: "UserKeySets");

            migrationBuilder.DropColumn(
                name: "AnswersSealed",
                table: "RedFolderRecipients");

            migrationBuilder.DropColumn(
                name: "AnswersVerifier",
                table: "RedFolderRecipients");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "RedFolderRecipients");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "RedFolderAlerts");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "RedFolderAlertEvents");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "RedFolder");
        }
    }
}
