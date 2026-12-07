using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareAttendanceCheckpointGrant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SquareEnvironment",
                table: "SquareAttendanceCheckpoints",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SquareOAuthApplicationId",
                table: "SquareAttendanceCheckpoints",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SquareEnvironment",
                table: "SquareAttendanceCheckpoints");

            migrationBuilder.DropColumn(
                name: "SquareOAuthApplicationId",
                table: "SquareAttendanceCheckpoints");
        }
    }
}
