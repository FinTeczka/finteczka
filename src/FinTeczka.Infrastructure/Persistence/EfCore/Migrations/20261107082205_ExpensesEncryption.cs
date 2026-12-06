using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class ExpensesEncryption : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BankTransactions_BankAccountId_ExternalId",
                table: "BankTransactions");

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "BankTransactions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "BankRules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "BankImportBatches",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "BankCategoryRules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "BankCategories",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sealed",
                table: "BankAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_BankAccountId",
                table: "BankTransactions",
                column: "BankAccountId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BankTransactions_BankAccountId",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "BankRules");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "BankImportBatches");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "BankCategoryRules");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "BankCategories");

            migrationBuilder.DropColumn(
                name: "Sealed",
                table: "BankAccounts");

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_BankAccountId_ExternalId",
                table: "BankTransactions",
                columns: new[] { "BankAccountId", "ExternalId" });
        }
    }
}
