using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareOAuthBackupRestoreBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IncludesAttendance",
                table: "BackupCredentials",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SquareClientId",
                table: "BackupCredentials",
                type: "nvarchar(191)",
                maxLength: 191,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IncludesAttendance",
                table: "BackupCredentials");

            migrationBuilder.DropColumn(
                name: "SquareClientId",
                table: "BackupCredentials");
        }
    }
}
