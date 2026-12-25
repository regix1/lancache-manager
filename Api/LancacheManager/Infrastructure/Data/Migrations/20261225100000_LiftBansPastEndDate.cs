using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class LiftBansPastEndDate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // LiftExpiredPrefillBans lifted the bans that had run out when it ran. One whose end date still lay ahead then
            // can have run out since, and nothing but this statement reads that date.
            migration.Sql("UPDATE \"BannedPrefillUsers\" SET \"IsLifted\" = true, \"LiftedAtUtc\" = \"ExpiresAtUtc\", \"LiftedBy\" = 'system' WHERE NOT \"IsLifted\" AND \"ExpiresAtUtc\" <= now()");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            // A lifted ban does not say whether this update lifted it, so nothing is restored.
        }
    }
}
