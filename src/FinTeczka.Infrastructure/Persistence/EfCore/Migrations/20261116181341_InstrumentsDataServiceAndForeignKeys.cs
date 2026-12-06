using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinTeczka.Infrastructure.Persistence.EfCore.Migrations
{
    /// <inheritdoc />
    public partial class InstrumentsDataServiceAndForeignKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Origin",
                table: "Prices",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Origin",
                table: "Logos",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "DataServiceId",
                table: "Instruments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "QuoteOrigin",
                table: "Instruments",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Origin",
                table: "Fundamentals",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Watchlist_InstrumentId",
                table: "Watchlist",
                column: "InstrumentId");

            migrationBuilder.CreateIndex(
                name: "IX_UtilityReadings_MeterId",
                table: "UtilityReadings",
                column: "MeterId");

            migrationBuilder.CreateIndex(
                name: "IX_UtilityMeters_BalanceMeterId",
                table: "UtilityMeters",
                column: "BalanceMeterId");

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_CashAccountId",
                table: "Transactions",
                column: "CashAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_CounterCashAccountId",
                table: "Transactions",
                column: "CounterCashAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_CounterSecuritiesAccountId",
                table: "Transactions",
                column: "CounterSecuritiesAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_RelatedInstrumentId",
                table: "Transactions",
                column: "RelatedInstrumentId");

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_SecuritiesAccountId",
                table: "Transactions",
                column: "SecuritiesAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_TargetPriceAssumptions_InstrumentId",
                table: "TargetPriceAssumptions",
                column: "InstrumentId");

            migrationBuilder.CreateIndex(
                name: "IX_SecuritiesAccounts_DefaultCashAccountId",
                table: "SecuritiesAccounts",
                column: "DefaultCashAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_RedFolderAlertEvents_RecipientId",
                table: "RedFolderAlertEvents",
                column: "RecipientId");

            migrationBuilder.CreateIndex(
                name: "IX_Instruments_DataServiceId",
                table: "Instruments",
                column: "DataServiceId");

            migrationBuilder.CreateIndex(
                name: "IX_InstrumentOverrides_InstrumentId",
                table: "InstrumentOverrides",
                column: "InstrumentId");

            migrationBuilder.CreateIndex(
                name: "IX_InstrumentAliases_TargetInstrumentId",
                table: "InstrumentAliases",
                column: "TargetInstrumentId");

            migrationBuilder.CreateIndex(
                name: "IX_ImportBatches_BrokerAccountId",
                table: "ImportBatches",
                column: "BrokerAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_EstateInsurances_EstateId",
                table: "EstateInsurances",
                column: "EstateId");

            migrationBuilder.CreateIndex(
                name: "IX_EstateInspections_EstateId",
                table: "EstateInspections",
                column: "EstateId");

            migrationBuilder.CreateIndex(
                name: "IX_EstateEntries_EstateId",
                table: "EstateEntries",
                column: "EstateId");

            migrationBuilder.CreateIndex(
                name: "IX_BondSeries_InstrumentId",
                table: "BondSeries",
                column: "InstrumentId");

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_RefundOfId",
                table: "BankTransactions",
                column: "RefundOfId");

            migrationBuilder.AddForeignKey(
                name: "FK_AiAnalyses_Instruments_InstrumentId",
                table: "AiAnalyses",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_BankTransactions_BankAccounts_BankAccountId",
                table: "BankTransactions",
                column: "BankAccountId",
                principalTable: "BankAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_BankTransactions_BankTransactions_RefundOfId",
                table: "BankTransactions",
                column: "RefundOfId",
                principalTable: "BankTransactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_BondSeries_Instruments_InstrumentId",
                table: "BondSeries",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_EstateEntries_Estates_EstateId",
                table: "EstateEntries",
                column: "EstateId",
                principalTable: "Estates",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_EstateInspections_Estates_EstateId",
                table: "EstateInspections",
                column: "EstateId",
                principalTable: "Estates",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_EstateInsurances_Estates_EstateId",
                table: "EstateInsurances",
                column: "EstateId",
                principalTable: "Estates",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Fundamentals_Instruments_InstrumentId",
                table: "Fundamentals",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ImportBatches_BrokerAccounts_BrokerAccountId",
                table: "ImportBatches",
                column: "BrokerAccountId",
                principalTable: "BrokerAccounts",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_InstrumentAliases_Instruments_TargetInstrumentId",
                table: "InstrumentAliases",
                column: "TargetInstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_InstrumentOverrides_Instruments_InstrumentId",
                table: "InstrumentOverrides",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_InstrumentOverrides_Instruments_QuoteInstrumentId",
                table: "InstrumentOverrides",
                column: "QuoteInstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Logos_Instruments_InstrumentId",
                table: "Logos",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Prices_Instruments_InstrumentId",
                table: "Prices",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_RedFolder_BankAccounts_BankAccountId",
                table: "RedFolder",
                column: "BankAccountId",
                principalTable: "BankAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_RedFolder_Estates_EstateId",
                table: "RedFolder",
                column: "EstateId",
                principalTable: "Estates",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_RedFolderAlertEvents_RedFolderRecipients_RecipientId",
                table: "RedFolderAlertEvents",
                column: "RecipientId",
                principalTable: "RedFolderRecipients",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_SecuritiesAccounts_CashAccounts_DefaultCashAccountId",
                table: "SecuritiesAccounts",
                column: "DefaultCashAccountId",
                principalTable: "CashAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_TargetPriceAssumptions_Instruments_InstrumentId",
                table: "TargetPriceAssumptions",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_BrokerAccounts_BrokerAccountId",
                table: "Transactions",
                column: "BrokerAccountId",
                principalTable: "BrokerAccounts",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_BrokerAccounts_CounterBrokerAccountId",
                table: "Transactions",
                column: "CounterBrokerAccountId",
                principalTable: "BrokerAccounts",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_CashAccounts_CashAccountId",
                table: "Transactions",
                column: "CashAccountId",
                principalTable: "CashAccounts",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_CashAccounts_CounterCashAccountId",
                table: "Transactions",
                column: "CounterCashAccountId",
                principalTable: "CashAccounts",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_ImportBatches_ImportBatchId",
                table: "Transactions",
                column: "ImportBatchId",
                principalTable: "ImportBatches",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_Instruments_InstrumentId",
                table: "Transactions",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_Instruments_RelatedInstrumentId",
                table: "Transactions",
                column: "RelatedInstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_SecuritiesAccounts_CounterSecuritiesAccountId",
                table: "Transactions",
                column: "CounterSecuritiesAccountId",
                principalTable: "SecuritiesAccounts",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Transactions_SecuritiesAccounts_SecuritiesAccountId",
                table: "Transactions",
                column: "SecuritiesAccountId",
                principalTable: "SecuritiesAccounts",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_UtilityMeters_Estates_EstateId",
                table: "UtilityMeters",
                column: "EstateId",
                principalTable: "Estates",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_UtilityMeters_UtilityMeters_BalanceMeterId",
                table: "UtilityMeters",
                column: "BalanceMeterId",
                principalTable: "UtilityMeters",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_UtilityReadings_UtilityMeters_MeterId",
                table: "UtilityReadings",
                column: "MeterId",
                principalTable: "UtilityMeters",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Watchlist_Instruments_InstrumentId",
                table: "Watchlist",
                column: "InstrumentId",
                principalTable: "Instruments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AiAnalyses_Instruments_InstrumentId",
                table: "AiAnalyses");

            migrationBuilder.DropForeignKey(
                name: "FK_BankTransactions_BankAccounts_BankAccountId",
                table: "BankTransactions");

            migrationBuilder.DropForeignKey(
                name: "FK_BankTransactions_BankTransactions_RefundOfId",
                table: "BankTransactions");

            migrationBuilder.DropForeignKey(
                name: "FK_BondSeries_Instruments_InstrumentId",
                table: "BondSeries");

            migrationBuilder.DropForeignKey(
                name: "FK_EstateEntries_Estates_EstateId",
                table: "EstateEntries");

            migrationBuilder.DropForeignKey(
                name: "FK_EstateInspections_Estates_EstateId",
                table: "EstateInspections");

            migrationBuilder.DropForeignKey(
                name: "FK_EstateInsurances_Estates_EstateId",
                table: "EstateInsurances");

            migrationBuilder.DropForeignKey(
                name: "FK_Fundamentals_Instruments_InstrumentId",
                table: "Fundamentals");

            migrationBuilder.DropForeignKey(
                name: "FK_ImportBatches_BrokerAccounts_BrokerAccountId",
                table: "ImportBatches");

            migrationBuilder.DropForeignKey(
                name: "FK_InstrumentAliases_Instruments_TargetInstrumentId",
                table: "InstrumentAliases");

            migrationBuilder.DropForeignKey(
                name: "FK_InstrumentOverrides_Instruments_InstrumentId",
                table: "InstrumentOverrides");

            migrationBuilder.DropForeignKey(
                name: "FK_InstrumentOverrides_Instruments_QuoteInstrumentId",
                table: "InstrumentOverrides");

            migrationBuilder.DropForeignKey(
                name: "FK_Logos_Instruments_InstrumentId",
                table: "Logos");

            migrationBuilder.DropForeignKey(
                name: "FK_Prices_Instruments_InstrumentId",
                table: "Prices");

            migrationBuilder.DropForeignKey(
                name: "FK_RedFolder_BankAccounts_BankAccountId",
                table: "RedFolder");

            migrationBuilder.DropForeignKey(
                name: "FK_RedFolder_Estates_EstateId",
                table: "RedFolder");

            migrationBuilder.DropForeignKey(
                name: "FK_RedFolderAlertEvents_RedFolderRecipients_RecipientId",
                table: "RedFolderAlertEvents");

            migrationBuilder.DropForeignKey(
                name: "FK_SecuritiesAccounts_CashAccounts_DefaultCashAccountId",
                table: "SecuritiesAccounts");

            migrationBuilder.DropForeignKey(
                name: "FK_TargetPriceAssumptions_Instruments_InstrumentId",
                table: "TargetPriceAssumptions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_BrokerAccounts_BrokerAccountId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_BrokerAccounts_CounterBrokerAccountId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_CashAccounts_CashAccountId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_CashAccounts_CounterCashAccountId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_ImportBatches_ImportBatchId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_Instruments_InstrumentId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_Instruments_RelatedInstrumentId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_SecuritiesAccounts_CounterSecuritiesAccountId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_Transactions_SecuritiesAccounts_SecuritiesAccountId",
                table: "Transactions");

            migrationBuilder.DropForeignKey(
                name: "FK_UtilityMeters_Estates_EstateId",
                table: "UtilityMeters");

            migrationBuilder.DropForeignKey(
                name: "FK_UtilityMeters_UtilityMeters_BalanceMeterId",
                table: "UtilityMeters");

            migrationBuilder.DropForeignKey(
                name: "FK_UtilityReadings_UtilityMeters_MeterId",
                table: "UtilityReadings");

            migrationBuilder.DropForeignKey(
                name: "FK_Watchlist_Instruments_InstrumentId",
                table: "Watchlist");

            migrationBuilder.DropIndex(
                name: "IX_Watchlist_InstrumentId",
                table: "Watchlist");

            migrationBuilder.DropIndex(
                name: "IX_UtilityReadings_MeterId",
                table: "UtilityReadings");

            migrationBuilder.DropIndex(
                name: "IX_UtilityMeters_BalanceMeterId",
                table: "UtilityMeters");

            migrationBuilder.DropIndex(
                name: "IX_Transactions_CashAccountId",
                table: "Transactions");

            migrationBuilder.DropIndex(
                name: "IX_Transactions_CounterCashAccountId",
                table: "Transactions");

            migrationBuilder.DropIndex(
                name: "IX_Transactions_CounterSecuritiesAccountId",
                table: "Transactions");

            migrationBuilder.DropIndex(
                name: "IX_Transactions_RelatedInstrumentId",
                table: "Transactions");

            migrationBuilder.DropIndex(
                name: "IX_Transactions_SecuritiesAccountId",
                table: "Transactions");

            migrationBuilder.DropIndex(
                name: "IX_TargetPriceAssumptions_InstrumentId",
                table: "TargetPriceAssumptions");

            migrationBuilder.DropIndex(
                name: "IX_SecuritiesAccounts_DefaultCashAccountId",
                table: "SecuritiesAccounts");

            migrationBuilder.DropIndex(
                name: "IX_RedFolderAlertEvents_RecipientId",
                table: "RedFolderAlertEvents");

            migrationBuilder.DropIndex(
                name: "IX_Instruments_DataServiceId",
                table: "Instruments");

            migrationBuilder.DropIndex(
                name: "IX_InstrumentOverrides_InstrumentId",
                table: "InstrumentOverrides");

            migrationBuilder.DropIndex(
                name: "IX_InstrumentAliases_TargetInstrumentId",
                table: "InstrumentAliases");

            migrationBuilder.DropIndex(
                name: "IX_ImportBatches_BrokerAccountId",
                table: "ImportBatches");

            migrationBuilder.DropIndex(
                name: "IX_EstateInsurances_EstateId",
                table: "EstateInsurances");

            migrationBuilder.DropIndex(
                name: "IX_EstateInspections_EstateId",
                table: "EstateInspections");

            migrationBuilder.DropIndex(
                name: "IX_EstateEntries_EstateId",
                table: "EstateEntries");

            migrationBuilder.DropIndex(
                name: "IX_BondSeries_InstrumentId",
                table: "BondSeries");

            migrationBuilder.DropIndex(
                name: "IX_BankTransactions_RefundOfId",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "Prices");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "Logos");

            migrationBuilder.DropColumn(
                name: "DataServiceId",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "QuoteOrigin",
                table: "Instruments");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "Fundamentals");
        }
    }
}
