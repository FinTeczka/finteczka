using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class RedFolderTestDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AccessIsEmptyTest",
                table: "RedFolderRecipients",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "TestScheduledAtUtc",
                table: "RedFolderRecipients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TestSentAtUtc",
                table: "RedFolderRecipients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RedFolderTestPdfs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PreparedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Pdf = table.Column<string>(type: "TEXT", nullable: false),
                    Sealed = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RedFolderTestPdfs", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RedFolderTestPdfs");

            migrationBuilder.DropColumn(
                name: "AccessIsEmptyTest",
                table: "RedFolderRecipients");

            migrationBuilder.DropColumn(
                name: "TestScheduledAtUtc",
                table: "RedFolderRecipients");

            migrationBuilder.DropColumn(
                name: "TestSentAtUtc",
                table: "RedFolderRecipients");
        }
    }
}
