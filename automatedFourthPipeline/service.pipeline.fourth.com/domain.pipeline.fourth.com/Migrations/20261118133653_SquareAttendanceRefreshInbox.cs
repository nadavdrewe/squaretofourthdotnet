using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareAttendanceRefreshInbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SquareAttendanceRefreshRequests",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BrandId = table.Column<int>(type: "int", nullable: false),
                    OAuthApplicationId = table.Column<int>(type: "int", nullable: false),
                    MerchantId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    EventId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    EventType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    TimecardId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    SquareLocationId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    SourceVersion = table.Column<int>(type: "int", nullable: true),
                    SourceUpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SquareAttendanceRefreshRequests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SquareAttendanceRefreshRequests_BrandId_EventId",
                table: "SquareAttendanceRefreshRequests",
                columns: new[] { "BrandId", "EventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SquareAttendanceRefreshRequests_BrandId_OAuthApplicationId_MerchantId_SquareLocationId_ProcessedAtUtc",
                table: "SquareAttendanceRefreshRequests",
                columns: new[] { "BrandId", "OAuthApplicationId", "MerchantId", "SquareLocationId", "ProcessedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SquareAttendanceRefreshRequests");
        }
    }
}
