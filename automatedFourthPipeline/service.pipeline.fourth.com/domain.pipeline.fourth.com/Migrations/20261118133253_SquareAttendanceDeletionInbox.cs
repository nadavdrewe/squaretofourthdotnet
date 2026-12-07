using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareAttendanceDeletionInbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RevisionConflict",
                table: "SquareAttendanceRevisions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SourceHash",
                table: "SquareAttendanceRevisions",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SquareMerchantId",
                table: "SquareAttendanceCheckpoints",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SquareAttendanceDeletions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BrandId = table.Column<int>(type: "int", nullable: false),
                    OAuthApplicationId = table.Column<int>(type: "int", nullable: false),
                    EventId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    MerchantId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    TimecardId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SquareAttendanceDeletions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SquareAttendanceDeletions_BrandId_EventId",
                table: "SquareAttendanceDeletions",
                columns: new[] { "BrandId", "EventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SquareAttendanceDeletions_BrandId_TimecardId",
                table: "SquareAttendanceDeletions",
                columns: new[] { "BrandId", "TimecardId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SquareAttendanceDeletions");

            migrationBuilder.DropColumn(
                name: "RevisionConflict",
                table: "SquareAttendanceRevisions");

            migrationBuilder.DropColumn(
                name: "SourceHash",
                table: "SquareAttendanceRevisions");

            migrationBuilder.DropColumn(
                name: "SquareMerchantId",
                table: "SquareAttendanceCheckpoints");
        }
    }
}
