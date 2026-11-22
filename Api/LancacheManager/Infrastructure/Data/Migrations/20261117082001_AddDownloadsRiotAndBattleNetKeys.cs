using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadsRiotAndBattleNetKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.AddColumn<string>(
                name: "BattleNetProductCode",
                table: "Downloads",
                type: "text",
                nullable: true);

            migration.AddColumn<string>(
                name: "RiotPatchline",
                table: "Downloads",
                type: "text",
                nullable: true);

            // Downloads written before this version carry a game name but no key, while removal, eviction
            // and detection select a game by its key. The key is linked from the stored name once, here;
            // the lists are frozen copies of rust-processor/riot_hosts.rs and tact_products.json as they
            // stood at this version, as a migration must not follow later catalog changes.
            migration.Sql("""
                UPDATE "Downloads" SET "RiotPatchline" = v.patchline
                FROM (VALUES ('League of Legends', 'league_of_legends'), ('Valorant', 'valorant'),
                             ('Legends of Runeterra', 'bacon'), ('Teamfight Tactics', 'teamfighttactics')) AS v(name, patchline)
                WHERE lower("Service") = 'riot' AND "GameAppId" IS NULL AND "EpicAppId" IS NULL
                  AND "RiotPatchline" IS NULL AND "GameName" = v.name;
                """);
            // Blizzard keys come from the stored name, not the last URL: the ingest named a row from its
            // batch's main product but kept the batch's last URL, which can be a shared path.
            migration.Sql("""
                UPDATE "Downloads" SET "BattleNetProductCode" = v.code
                FROM (VALUES ('Blizzard Arcade Collection', 'rtro'), ('Diablo', 'drtl'), ('Diablo Immortal', 'anbs'),
                             ('Diablo II: Resurrected', 'osi'), ('Diablo III', 'd3'), ('Diablo IV', 'fenris'),
                             ('Hearthstone', 'hsb'), ('Heroes of the Storm', 'hero'), ('StarCraft: Remastered', 's1'),
                             ('StarCraft II', 's2'), ('Overwatch', 'pro'), ('Warcraft I: Remastered', 'w1r'),
                             ('Warcraft II: Battle.net Edition', 'w2bn'), ('Warcraft II: Remastered', 'w2r'),
                             ('Warcraft III: Reforged', 'w3'), ('Warcraft Rumble', 'gryphon'), ('World of Warcraft', 'wow'),
                             ('Call of Duty: Black Ops 4', 'viper'), ('Call of Duty: Black Ops 6', 'btlr'),
                             ('Call of Duty: Black Ops Cold War', 'zeus'), ('Call of Duty: Modern Warfare (2019)', 'odin'),
                             ('Call of Duty: Modern Warfare II', 'nina'), ('Call of Duty: Modern Warfare III', 'pinta'),
                             ('Call of Duty', 'auks'), ('Call of Duty: Modern Warfare 2 Remastered', 'lazr'),
                             ('Call of Duty: Vanguard', 'fore'), ('Crash Bandicoot 4', 'wlby'),
                             ('Tony Hawk''s Pro Skater 3 + 4', 'lbra'), ('Avowed', 'aqua'), ('DOOM: The Dark Ages', 'aris'),
                             ('The Outer Worlds 2', 'ark'), ('Sea of Thieves', 'scor'),
                             ('The Witcher 3: Wild Hunt — Remastered', 'lyra'), ('Cyberpunk 2077', 'malb'),
                             ('Battle.net (shared)', 'shared')) AS v(name, code)
                WHERE lower("Service") = 'blizzard' AND "GameAppId" IS NULL AND "EpicAppId" IS NULL
                  AND "BattleNetProductCode" IS NULL AND "GameName" = v.name;
                """);
            // A Blizzard or Xbox row still keyless holds a name no catalog keys. Its name is cleared so the
            // start-up Blizzard pass and the Xbox mapping name and key it from its last URL; an Xbox row
            // goes back to wsus, the service the Xbox mapping reads.
            migration.Sql("""
                UPDATE "Downloads"
                SET "GameName" = NULL,
                    "Service" = CASE WHEN lower("Service") = 'xbox' THEN 'wsus' ELSE "Service" END
                WHERE "GameAppId" IS NULL AND "EpicAppId" IS NULL AND "GameName" IS NOT NULL
                  AND COALESCE("BattleNetProductCode", "RiotPatchline", "XboxProductId") IS NULL
                  AND lower("Service") IN ('blizzard', 'xbox');
                """);

            migration.CreateIndex(
                name: "IX_Downloads_BattleNetProductCode",
                table: "Downloads",
                column: "BattleNetProductCode");

            migration.CreateIndex(
                name: "IX_Downloads_RiotPatchline",
                table: "Downloads",
                column: "RiotPatchline");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.DropIndex(
                name: "IX_Downloads_BattleNetProductCode",
                table: "Downloads");

            migration.DropIndex(
                name: "IX_Downloads_RiotPatchline",
                table: "Downloads");

            migration.DropColumn(
                name: "BattleNetProductCode",
                table: "Downloads");

            migration.DropColumn(
                name: "RiotPatchline",
                table: "Downloads");
        }
    }
}
