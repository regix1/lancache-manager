using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class UseRunningAndCanceledWords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // These Status columns are stored and read as enum names, so rows written before the enum members
            // were renamed are updated once to the current names.
            migration.Sql("UPDATE \"PrefillHistoryEntries\" SET \"Status\" = 'Running' WHERE \"Status\" = 'InProgress'");
            migration.Sql("UPDATE \"PrefillSessions\" SET \"Status\" = 'Canceled' WHERE \"Status\" = 'Terminated'");

            // PrefillRuns stores run state in State and in SnapshotJson. Each statement updates one named JSON
            // property only when it holds the previous value, so game names and non-matching rows are preserved.
            migration.Sql("UPDATE \"PrefillRuns\" SET \"State\" = 'running' WHERE \"State\" = 'started';");
            migration.Sql("UPDATE \"PrefillRuns\" SET \"SnapshotJson\" = jsonb_set(\"SnapshotJson\"::jsonb, '{State}', '\"running\"')::text WHERE CASE WHEN \"SnapshotJson\" NOT LIKE '%\"started\"%' THEN false ELSE \"SnapshotJson\"::jsonb ->> 'State' = 'started' END;");
            migration.Sql("UPDATE \"PrefillRuns\" SET \"SnapshotJson\" = jsonb_set(\"SnapshotJson\"::jsonb, '{CurrentItem,State}', '\"queued\"')::text WHERE CASE WHEN \"SnapshotJson\" NOT LIKE '%\"pending\"%' THEN false ELSE \"SnapshotJson\"::jsonb #>> '{CurrentItem,State}' = 'pending' END;");
            migration.Sql("UPDATE \"PrefillRuns\" SET \"SnapshotJson\" = jsonb_set(\"SnapshotJson\"::jsonb, '{CurrentItem,Result}', '\"completed\"')::text WHERE CASE WHEN \"SnapshotJson\" NOT LIKE '%\"success\"%' THEN false ELSE \"SnapshotJson\"::jsonb #>> '{CurrentItem,Result}' = 'success' END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            // The replaced values are not kept, so restoring the previous status words requires a database backup.
        }
    }
}
