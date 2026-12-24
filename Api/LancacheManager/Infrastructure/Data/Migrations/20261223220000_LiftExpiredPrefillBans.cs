using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class LiftExpiredPrefillBans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // A ban now lasts until it is lifted, so one that already ran out would keep its user out again.
            // The column stays: an older release running on this database names it in every query on this table.
            migration.Sql("UPDATE \"BannedPrefillUsers\" SET \"IsLifted\" = true, \"LiftedAtUtc\" = \"ExpiresAtUtc\", \"LiftedBy\" = 'system' WHERE NOT \"IsLifted\" AND \"ExpiresAtUtc\" <= now()");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            // A lifted ban does not say whether this update lifted it, so nothing is restored.
        }
    }
}
