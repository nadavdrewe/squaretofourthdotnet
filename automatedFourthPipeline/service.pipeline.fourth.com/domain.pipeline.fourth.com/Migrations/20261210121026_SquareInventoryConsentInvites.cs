using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareInventoryConsentInvites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CompletedAtUtc",
                table: "SquareConnectionInvites",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IncludeInventory",
                table: "SquareConnectionInvites",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "ReplacesCredentialId",
                table: "SquareConnectionInvites",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CompletedAtUtc",
                table: "SquareConnectionInvites");

            migrationBuilder.DropColumn(
                name: "IncludeInventory",
                table: "SquareConnectionInvites");

            migrationBuilder.DropColumn(
                name: "ReplacesCredentialId",
                table: "SquareConnectionInvites");
        }
    }
}
