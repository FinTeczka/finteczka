using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class ShareWholePortfolio : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Udostępnienie obejmuje teraz zawsze cały portfel. Dawne udostępnienia pojedynczych kont są usuwane, a nie poszerzane
            // po cichu do całego portfela - właściciel udostępni portfel ponownie, jeśli chce.
            migrationBuilder.Sql("DELETE FROM \"Shares\" WHERE \"BrokerAccountId\" IS NOT NULL;");

            migrationBuilder.DropColumn(
                name: "BrokerAccountId",
                table: "Shares");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "BrokerAccountId",
                table: "Shares",
                type: "TEXT",
                nullable: true);
        }
    }
}
