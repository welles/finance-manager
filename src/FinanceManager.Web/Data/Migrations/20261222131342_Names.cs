using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinanceManager.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class Names : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CounterpartyId",
                table: "transactions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DisplayPurpose",
                table: "transactions",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NameByUser",
                table: "transactions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "NamingDone",
                table: "transactions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "NamingUnsure",
                table: "transactions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "PurposeByUser",
                table: "transactions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "counterparties",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    IsPerson = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_counterparties", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "subscription_names",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CounterpartyKey = table.Column<string>(type: "TEXT", nullable: false),
                    AmountMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Guess = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    ByUser = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_subscription_names", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "counterparty_aliases",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    CounterpartyId = table.Column<int>(type: "INTEGER", nullable: true),
                    ByUser = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_counterparty_aliases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_counterparty_aliases_counterparties_CounterpartyId",
                        column: x => x.CounterpartyId,
                        principalTable: "counterparties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_transactions_CounterpartyId",
                table: "transactions",
                column: "CounterpartyId");

            migrationBuilder.CreateIndex(
                name: "IX_counterparties_Name",
                table: "counterparties",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_counterparty_aliases_CounterpartyId",
                table: "counterparty_aliases",
                column: "CounterpartyId");

            migrationBuilder.CreateIndex(
                name: "IX_counterparty_aliases_Key",
                table: "counterparty_aliases",
                column: "Key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_subscription_names_CounterpartyKey",
                table: "subscription_names",
                column: "CounterpartyKey");

            migrationBuilder.AddForeignKey(
                name: "FK_transactions_counterparties_CounterpartyId",
                table: "transactions",
                column: "CounterpartyId",
                principalTable: "counterparties",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_transactions_counterparties_CounterpartyId",
                table: "transactions");

            migrationBuilder.DropTable(
                name: "counterparty_aliases");

            migrationBuilder.DropTable(
                name: "subscription_names");

            migrationBuilder.DropTable(
                name: "counterparties");

            migrationBuilder.DropIndex(
                name: "IX_transactions_CounterpartyId",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "CounterpartyId",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "DisplayPurpose",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "NameByUser",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "NamingDone",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "NamingUnsure",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "PurposeByUser",
                table: "transactions");
        }
    }
}
