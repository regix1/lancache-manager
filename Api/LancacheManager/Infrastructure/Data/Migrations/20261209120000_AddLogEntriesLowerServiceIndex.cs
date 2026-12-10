using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddLogEntriesLowerServiceIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // Indexed lookup for case-insensitive LogEntries.Service existence checks without requiring ICU.
            migration.Sql(AppDbContext.LogEntriesLowerServiceIndexSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.Sql("DROP INDEX IF EXISTS \"IX_LogEntries_LowerService\";");
        }
    }
}
