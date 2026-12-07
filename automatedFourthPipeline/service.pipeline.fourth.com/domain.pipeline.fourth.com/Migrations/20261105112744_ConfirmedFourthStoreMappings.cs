using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class ConfirmedFourthStoreMappings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "MappingsConfirmed",
                table: "FourthSalesApiStoreConfig",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "RevenueCenterDescription",
                table: "FourthSalesApiStoreConfig",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FourthWorkforceStoreConfigs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StoreIntegrationId = table.Column<int>(type: "int", nullable: false),
                    LocationCode = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    Active = table.Column<bool>(type: "bit", nullable: false),
                    WhenCreatedUTC = table.Column<DateTime>(type: "datetime2", nullable: false),
                    WhenUpdatedUTC = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FourthWorkforceStoreConfigs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FourthWorkforceStoreConfigs_StoreIntegrations_StoreIntegrationId",
                        column: x => x.StoreIntegrationId,
                        principalTable: "StoreIntegrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FourthWorkforceStoreConfigs_StoreIntegrationId",
                table: "FourthWorkforceStoreConfigs",
                column: "StoreIntegrationId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FourthWorkforceStoreConfigs");

            migrationBuilder.DropColumn(
                name: "MappingsConfirmed",
                table: "FourthSalesApiStoreConfig");

            migrationBuilder.DropColumn(
                name: "RevenueCenterDescription",
                table: "FourthSalesApiStoreConfig");
        }
    }
}
