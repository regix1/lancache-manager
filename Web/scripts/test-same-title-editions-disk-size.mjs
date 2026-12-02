import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl } from './transpile-module.mjs';

// gameDetection.ts imports nothing but types, so it compiles to a data URL with no alias to substitute.
const { buildDetectionLookupMaps, resolveGameDetection } = await import(
  await compileToUrl('../src/utils/gameDetection.ts')
);

// Two Xbox editions share the title "Halo" and are two detection rows with their own keys and sizes. A
// download row that names only the title cannot tell which edition it belongs to, so the on-disk size it
// shows must not be either edition's size: whichever row the lookup kept, the other edition's download
// rows would show it.
test('a download row named only by a title two editions share shows neither edition size', () => {
  const detection = {
    hasCachedResults: true,
    games: [
      {
        steam_app_id: 0,
        game_name: 'Halo',
        xbox_app_id: '9N1',
        service: 'xbox',
        cache_files_found: 1,
        total_size_bytes: 100
      },
      {
        steam_app_id: 0,
        game_name: 'Halo',
        xbox_app_id: '9N2',
        service: 'xbox',
        cache_files_found: 2,
        total_size_bytes: 200
      }
    ],
    services: [{ service_name: 'xbox', cache_files_found: 9, total_size_bytes: 900 }],
    games_on_disk_bytes: 300,
    games_on_disk_count: 2,
    identified_cache_bytes: 1200,
    identified_service_bytes: 900
  };
  const { byAppId, byKey, byService } = buildDetectionLookupMaps(detection);

  const shown = resolveGameDetection(null, 'Halo', byAppId, byKey, 'xbox', byService);

  const editionSizes = detection.games.map((game) => game.total_size_bytes);
  assert.ok(
    !editionSizes.includes(shown?.total_size_bytes),
    `a Halo download row shows ${shown?.total_size_bytes} bytes, the size of one edition, for downloads of either edition`
  );
  assert.equal(
    resolveGameDetection(null, '9N1', byAppId, byKey, 'xbox', byService)?.total_size_bytes,
    100
  );
  assert.equal(
    resolveGameDetection(null, '9N2', byAppId, byKey, 'xbox', byService)?.total_size_bytes,
    200
  );
});
