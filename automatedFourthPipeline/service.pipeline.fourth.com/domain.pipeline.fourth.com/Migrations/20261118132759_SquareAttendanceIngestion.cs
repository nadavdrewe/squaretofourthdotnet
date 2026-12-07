using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareAttendanceIngestion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SquareAttendanceCheckpoints",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StoreIntegrationId = table.Column<int>(type: "int", nullable: false),
                    SquareLocationId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    LocationTimezone = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    CompletedThroughUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RevisionToken = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SquareAttendanceCheckpoints", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SquareAttendanceCheckpoints_StoreIntegrations_StoreIntegrationId",
                        column: x => x.StoreIntegrationId,
                        principalTable: "StoreIntegrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SquareAttendanceRevisions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CheckpointId = table.Column<int>(type: "int", nullable: false),
                    TimecardId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    RevisionNumber = table.Column<int>(type: "int", nullable: false),
                    SourceVersion = table.Column<int>(type: "int", nullable: true),
                    SourceUpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Readiness = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    PayloadSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ObservationJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ObservedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SquareAttendanceRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SquareAttendanceRevisions_SquareAttendanceCheckpoints_CheckpointId",
                        column: x => x.CheckpointId,
                        principalTable: "SquareAttendanceCheckpoints",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SquareAttendanceCheckpoints_StoreIntegrationId",
                table: "SquareAttendanceCheckpoints",
                column: "StoreIntegrationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SquareAttendanceRevisions_CheckpointId_TimecardId_RevisionNumber",
                table: "SquareAttendanceRevisions",
                columns: new[] { "CheckpointId", "TimecardId", "RevisionNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SquareAttendanceRevisions");

            migrationBuilder.DropTable(
                name: "SquareAttendanceCheckpoints");
        }
    }
}
