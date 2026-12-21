using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinanceManager.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AccountsAndTransfers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TransferAccountId",
                table: "transactions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AccountNumber",
                table: "accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CashAccountType",
                table: "accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DisplayName",
                table: "accounts",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "accounts",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "Checking");

            migrationBuilder.AddColumn<bool>(
                name: "KindChosen",
                table: "accounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Existing accounts: a first guess from their name, as Account.GuessKind does for new ones.
            migrationBuilder.Sql("UPDATE accounts SET Kind = 'Savings' WHERE Name LIKE '%Tagesgeld%' OR Name LIKE '%Spar%';");
            migrationBuilder.Sql("UPDATE accounts SET Kind = 'Pocket' WHERE Kind = 'Checking' AND Name LIKE '%Pocket%';");

            migrationBuilder.AddColumn<string>(
                name: "ManualIban",
                table: "accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Product",
                table: "accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_transactions_TransferAccountId",
                table: "transactions",
                column: "TransferAccountId");

            migrationBuilder.AddForeignKey(
                name: "FK_transactions_accounts_TransferAccountId",
                table: "transactions",
                column: "TransferAccountId",
                principalTable: "accounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_transactions_accounts_TransferAccountId",
                table: "transactions");

            migrationBuilder.DropIndex(
                name: "IX_transactions_TransferAccountId",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "TransferAccountId",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "AccountNumber",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "CashAccountType",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "DisplayName",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "KindChosen",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "ManualIban",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "Product",
                table: "accounts");
        }
    }
}
