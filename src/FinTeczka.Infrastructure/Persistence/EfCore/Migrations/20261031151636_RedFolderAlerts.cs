using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class RedFolderAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastSeenAtUtc",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RedFolderAlertEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RecipientId = table.Column<Guid>(type: "TEXT", nullable: true),
                    AtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RedFolderAlertEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RedFolderAlerts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    InactivityDays = table.Column<int>(type: "INTEGER", nullable: false),
                    Delivery = table.Column<int>(type: "INTEGER", nullable: false),
                    GraceHours = table.Column<int>(type: "INTEGER", nullable: false),
                    Message = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    CheckInAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    WarnedForSinceUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastWarningDays = table.Column<int>(type: "INTEGER", nullable: true),
                    LastWarningAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CheckInTokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    TriggeredAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastCheckAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RedFolderAlerts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RedFolderRecipients",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Email = table.Column<string>(type: "TEXT", maxLength: 254, nullable: false),
                    Question1 = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Question2 = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Question3 = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    AnswersProtected = table.Column<string>(type: "TEXT", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    WelcomeSentAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    NotifiedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    SendFailedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    AccessTokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    AccessExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    AccessIsTest = table.Column<bool>(type: "INTEGER", nullable: false),
                    FailedAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    LockedUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    AccessRequestedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    BlockTokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    AccessGrantedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    DownloadTicketHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    DownloadTicketExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastOpenedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RedFolderRecipients", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderAlertEvents_OwnerUserId_AtUtc",
                table: "RedFolderAlertEvents",
                columns: new[] { "OwnerUserId", "AtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderAlerts_CheckInTokenHash",
                table: "RedFolderAlerts",
                column: "CheckInTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderAlerts_OwnerUserId",
                table: "RedFolderAlerts",
                column: "OwnerUserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderRecipients_AccessTokenHash",
                table: "RedFolderRecipients",
                column: "AccessTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderRecipients_BlockTokenHash",
                table: "RedFolderRecipients",
                column: "BlockTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderRecipients_OwnerUserId",
                table: "RedFolderRecipients",
                column: "OwnerUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RedFolderAlertEvents");

            migrationBuilder.DropTable(
                name: "RedFolderAlerts");

            migrationBuilder.DropTable(
                name: "RedFolderRecipients");

            migrationBuilder.DropColumn(
                name: "LastSeenAtUtc",
                table: "Users");
        }
    }
}
