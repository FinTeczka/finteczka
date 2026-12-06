using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class Options : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PositionEffect",
                table: "Transactions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<decimal>(
                name: "ContractMultiplier",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ExpiryDate",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OptionRight",
                table: "Instruments",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "StrikePrice",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UnderlyingInstrumentId",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UnderlyingSymbol",
                table: "Instruments",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Instruments_UnderlyingInstrumentId",
                table: "Instruments",
                column: "UnderlyingInstrumentId");

            migrationBuilder.AddForeignKey(
                name: "FK_Instruments_Instruments_UnderlyingInstrumentId",
                table: "Instruments",
                column: "UnderlyingInstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Instruments_Instruments_UnderlyingInstrumentId",
                table: "Instruments");

            migrationBuilder.DropIndex(
                name: "IX_Instruments_UnderlyingInstrumentId",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "PositionEffect",
                table: "Transactions");

            migrationBuilder.DropColumn(
                name: "ContractMultiplier",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "ExpiryDate",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "OptionRight",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "StrikePrice",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "UnderlyingInstrumentId",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "UnderlyingSymbol",
                table: "Instruments");
        }
    }
}
