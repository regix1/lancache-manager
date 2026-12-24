using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class SetPrefillSessionLastLoginAtDefault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // An older release running on this database leaves this column out of its insert.
            migration.Sql("ALTER TABLE \"PrefillSessions\" ALTER COLUMN \"LastLoginAtUtc\" SET DEFAULT now()");

            // A row saved without a sign-in date starts its window from its create time.
            migration.Sql("UPDATE \"PrefillSessions\" SET \"LastLoginAtUtc\" = \"CreatedAtUtc\" WHERE \"LastLoginAtUtc\" = '-infinity'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.Sql("ALTER TABLE \"PrefillSessions\" ALTER COLUMN \"LastLoginAtUtc\" SET DEFAULT '-infinity'");
        }
    }
}
