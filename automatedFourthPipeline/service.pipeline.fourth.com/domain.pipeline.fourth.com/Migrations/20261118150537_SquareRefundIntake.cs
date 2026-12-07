using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareRefundIntake : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SquareRefundCheckpoints",
                columns: table => new
                {
                    StoreIntegrationId = table.Column<int>(type: "int", nullable: false),
                    BrandId = table.Column<int>(type: "int", nullable: false),
                    SquareMerchantId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    SquareLocationId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    CompletedThroughUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RevisionToken = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SquareRefundCheckpoints", x => x.StoreIntegrationId);
                    table.ForeignKey(
                        name: "FK_SquareRefundCheckpoints_StoreIntegrations_StoreIntegrationId",
                        column: x => x.StoreIntegrationId,
                        principalTable: "StoreIntegrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SquareRefundObservations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StoreIntegrationId = table.Column<int>(type: "int", nullable: false),
                    RefundId = table.Column<string>(type: "nvarchar(192)", maxLength: 192, nullable: false),
                    PaymentId = table.Column<string>(type: "nvarchar(192)", maxLength: 192, nullable: true),
                    OrderId = table.Column<string>(type: "nvarchar(192)", maxLength: 192, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    MinorUnits = table.Column<long>(type: "bigint", nullable: false),
                    SquareCreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SquareUpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastCheckedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    FirstCompletionObservedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Conflict = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SquareRefundObservations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SquareRefundObservations_SquareRefundCheckpoints_StoreIntegrationId",
                        column: x => x.StoreIntegrationId,
                        principalTable: "SquareRefundCheckpoints",
                        principalColumn: "StoreIntegrationId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SquareRefundObservations_StoreIntegrationId_RefundId",
                table: "SquareRefundObservations",
                columns: new[] { "StoreIntegrationId", "RefundId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SquareRefundObservations_StoreIntegrationId_Status_LastCheckedAtUtc",
                table: "SquareRefundObservations",
                columns: new[] { "StoreIntegrationId", "Status", "LastCheckedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SquareRefundObservations");

            migrationBuilder.DropTable(
                name: "SquareRefundCheckpoints");
        }
    }
}
