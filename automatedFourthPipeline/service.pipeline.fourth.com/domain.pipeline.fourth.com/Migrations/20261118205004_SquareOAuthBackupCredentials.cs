using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class SquareOAuthBackupCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BackupCredentials",
                columns: table => new
                {
                    CredentialId = table.Column<int>(type: "int", nullable: false),
                    BrandId = table.Column<int>(type: "int", nullable: false),
                    SquareOAuthApplicationId = table.Column<int>(type: "int", nullable: false),
                    Environment = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    MerchantId = table.Column<string>(type: "nvarchar(191)", maxLength: 191, nullable: false),
                    EncryptedAccessToken = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    EncryptedRefreshToken = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    AccessTokenExpiresAt = table.Column<string>(type: "nvarchar(48)", maxLength: 48, nullable: true),
                    ConsentStartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    BackedUpAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupCredentials", x => x.CredentialId);
                    table.ForeignKey(
                        name: "FK_BackupCredentials_Brands_BrandId",
                        column: x => x.BrandId,
                        principalTable: "Brands",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BackupCredentials_BrandId",
                table: "BackupCredentials",
                column: "BrandId");

            migrationBuilder.CreateIndex(
                name: "IX_BackupCredentials_SquareOAuthApplicationId_Environment_MerchantId_ConsentStartedAtUtc",
                table: "BackupCredentials",
                columns: new[] { "SquareOAuthApplicationId", "Environment", "MerchantId", "ConsentStartedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BackupCredentials");
        }
    }
}
