using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class KeyGameImagesByGameKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // DATA-ONLY migration (no schema/column/index change). Blizzard, Riot and Xbox banners
            // were stored under a slug of the game's title; they are now stored and served by the
            // game key (Battle.net product code, Riot patchline, Xbox Store product id). A banner whose
            // title has one key keeps its bytes under that key and still shows with no fetch.

            // Blizzard and Riot: each slug is the file name in that game's embedded:// value, frozen
            // here from rust-processor/tact_products.json and rust-processor/src/riot_hosts.rs.
            migration.Sql("""
                UPDATE "GameImages"
                SET "AppId" = v.key
                FROM (VALUES
                    ('blizzard', 'diablo', 'drtl'),
                    ('blizzard', 'diablo-ii-resurrected', 'osi'),
                    ('blizzard', 'diablo-iv', 'fenris'),
                    ('blizzard', 'diablo-immortal', 'anbs'),
                    ('blizzard', 'heroes-of-the-storm', 'hero'),
                    ('blizzard', 'starcraft-remastered', 's1'),
                    ('blizzard', 'starcraft-ii', 's2'),
                    ('blizzard', 'blizzard-arcade-collection', 'rtro'),
                    ('blizzard', 'hearthstone', 'hsb'),
                    ('blizzard', 'warcraft-i-remastered', 'w1r'),
                    ('blizzard', 'warcraft-ii-battle-net-edition', 'w2bn'),
                    ('blizzard', 'warcraft-ii-remastered', 'w2r'),
                    ('blizzard', 'warcraft-iii-reforged', 'w3'),
                    ('blizzard', 'warcraft-rumble', 'gryphon'),
                    ('blizzard', 'world-of-warcraft', 'wow'),
                    ('blizzard', 'diablo-iii', 'd3'),
                    ('blizzard', 'overwatch', 'pro'),
                    ('blizzard', 'call-of-duty-black-ops-4', 'viper'),
                    ('blizzard', 'call-of-duty-black-ops-6', 'btlr'),
                    ('blizzard', 'call-of-duty-black-ops-cold-war', 'zeus'),
                    ('blizzard', 'call-of-duty-modern-warfare-2019', 'odin'),
                    ('blizzard', 'call-of-duty-modern-warfare-ii', 'nina'),
                    ('blizzard', 'call-of-duty-modern-warfare-iii', 'pinta'),
                    ('blizzard', 'call-of-duty-modern-warfare-2-remastered', 'lazr'),
                    ('blizzard', 'call-of-duty-vanguard', 'fore'),
                    ('blizzard', 'call-of-duty', 'auks'),
                    ('blizzard', 'avowed', 'aqua'),
                    ('blizzard', 'crash-bandicoot-4', 'wlby'),
                    ('blizzard', 'sea-of-thieves', 'scor'),
                    ('blizzard', 'doom-the-dark-ages', 'aris'),
                    ('blizzard', 'the-outer-worlds-2', 'ark'),
                    ('blizzard', 'tony-hawk-s-pro-skater-3-4', 'lbra'),
                    ('blizzard', 'the-witcher-3-wild-hunt-remastered', 'lyra'),
                    ('blizzard', 'cyberpunk-2077', 'malb'),
                    ('riot', 'league-of-legends', 'league_of_legends'),
                    ('riot', 'valorant', 'valorant'),
                    ('riot', 'legends-of-runeterra', 'bacon'),
                    ('riot', 'teamfight-tactics', 'teamfighttactics')
                ) AS v(service, slug, key)
                WHERE "GameImages"."Service" = v.service AND "GameImages"."AppId" = v.slug;
                """);

            // Xbox: a slug takes the product id of the one mapping whose title has that slug. This is
            // the one link from a title to a key, and it runs once, at this upgrade. A slug two
            // products share is two editions one banner cannot stand for, so it takes no key here.
            migration.Sql("""
                UPDATE "GameImages" AS gi
                SET "AppId" = m.product_id
                FROM (
                    SELECT s.slug, min(s.product_id) AS product_id
                    FROM (
                        SELECT trim(both '-' FROM regexp_replace(lower(trim("Title")), '[^a-z0-9]+', '-', 'g')) AS slug,
                               "ProductId" AS product_id
                        FROM "XboxGameMappings"
                    ) s
                    GROUP BY s.slug
                    HAVING count(DISTINCT s.product_id) = 1
                ) m
                WHERE gi."Service" = 'xbox' AND gi."AppId" = m.slug;
                """);

            // A banner that took no key is deleted. A Blizzard or Riot game loses nothing, because its
            // shipped banner is served first; an Xbox game gets one banner per edition from that
            // edition's own art on the next fetch pass.
            migration.Sql("""
                DELETE FROM "GameImages"
                WHERE ("Service" IN ('blizzard', 'riot') AND "AppId" NOT IN (
                        'drtl', 'osi', 'fenris', 'anbs', 'hero', 's1', 's2', 'rtro', 'hsb', 'w1r',
                        'w2bn', 'w2r', 'w3', 'gryphon', 'wow', 'd3', 'pro', 'viper', 'btlr', 'zeus',
                        'odin', 'nina', 'pinta', 'lazr', 'fore', 'auks', 'aqua', 'wlby', 'scor', 'aris',
                        'ark', 'lbra', 'lyra', 'malb',
                        'league_of_legends', 'valorant', 'bacon', 'teamfighttactics'))
                   OR ("Service" = 'xbox' AND NOT EXISTS (
                        SELECT 1 FROM "XboxGameMappings" m WHERE m."ProductId" = "GameImages"."AppId"));
                """);

            // Whether the Steam list names an Epic game changed with this version, and a stored Epic
            // banner keeps its art until it is seven days old. Marking every one due puts the art the
            // new list picks on screen at the next fetch pass; the bytes stay until the refresh
            // replaces them, so no Epic banner disappears.
            migration.Sql("""
                UPDATE "GameImages"
                SET "FetchedAtUtc" = '1970-01-01 00:00:00'
                WHERE "Service" = 'epicgames';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            // The slugs cannot be rebuilt without the titles, so the keyed rows stay as they are.
        }
    }
}
