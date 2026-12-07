using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace domain.pipeline.fourth.com.Migrations
{
    /// <inheritdoc />
    public partial class ExtendOutstandingCustomerInvitesTo48Hours : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DECLARE @now datetime2 = SYSUTCDATETIME();

                UPDATE dbo.SquareConnectionInvites
                SET ExpiresAtUtc = DATEADD(hour, 48, CreatedAtUtc)
                WHERE RedeemedAtUtc IS NULL AND RevokedAtUtc IS NULL
                  AND ExpiresAtUtc > @now AND ExpiresAtUtc < DATEADD(hour, 48, CreatedAtUtc);

                UPDATE dbo.CustomerOnboardingInvites
                SET ExpiresAtUTC = DATEADD(hour, 48, WhenCreatedUTC), WhenUpdatedUTC = @now
                WHERE Active = 1 AND UseCount < MaxUses
                  AND ExpiresAtUTC > @now AND ExpiresAtUTC < DATEADD(hour, 48, WhenCreatedUTC);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Do not shorten deadlines already communicated to a customer.
        }
    }
}
