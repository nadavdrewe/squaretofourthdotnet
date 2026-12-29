using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class PosSalesSubmissionTotals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PosSalesSubmissionTotals",
                columns: table => new
                {
                    SubmissionId = table.Column<int>(type: "int", nullable: false),
                    BrandId = table.Column<int>(type: "int", nullable: false),
                    StoreIntegrationId = table.Column<int>(type: "int", nullable: false),
                    StoreId = table.Column<int>(type: "int", nullable: false),
                    TradingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    CapturedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    PayloadSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SquareLocationId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    FourthSiteCode = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    Checks = table.Column<int>(type: "int", nullable: false),
                    Orders = table.Column<int>(type: "int", nullable: false),
                    Payments = table.Column<int>(type: "int", nullable: false),
                    Refunds = table.Column<int>(type: "int", nullable: false),
                    Items = table.Column<decimal>(type: "decimal(28,9)", nullable: false),
                    ItemPaid = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    ItemTax = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    Discounts = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    VoidTax = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    Tips = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    Charges = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    Collected = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    Returned = table.Column<decimal>(type: "decimal(19,2)", nullable: false),
                    PaymentMethodsJson = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PosSalesSubmissionTotals", x => x.SubmissionId);
                    table.ForeignKey(
                        name: "FK_PosSalesSubmissionTotals_PosSalesSubmissions_SubmissionId",
                        column: x => x.SubmissionId,
                        principalTable: "PosSalesSubmissions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PosSalesSubmissionTotals");
        }
    }
}
