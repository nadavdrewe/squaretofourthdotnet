using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class PosSalesSubmissionLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PosSalesSubmissions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BrandId = table.Column<int>(type: "int", nullable: false),
                    StoreIntegrationId = table.Column<int>(type: "int", nullable: false),
                    SquareLocationId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    FourthSiteCode = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    GatewayOrigin = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    TradingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodStartUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    PeriodEndUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    PayloadSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    RowCount = table.Column<int>(type: "int", nullable: false),
                    PayloadBytes = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    HttpStatusCode = table.Column<int>(type: "int", nullable: true),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    OutcomeAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PosSalesSubmissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PosSalesSubmissions_StoreIntegrations_StoreIntegrationId",
                        column: x => x.StoreIntegrationId,
                        principalTable: "StoreIntegrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PosSalesSubmissions_BrandId_SquareLocationId_TradingDate",
                table: "PosSalesSubmissions",
                columns: new[] { "BrandId", "SquareLocationId", "TradingDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PosSalesSubmissions_StoreIntegrationId_TradingDate",
                table: "PosSalesSubmissions",
                columns: new[] { "StoreIntegrationId", "TradingDate" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PosSalesSubmissions");
        }
    }
}
