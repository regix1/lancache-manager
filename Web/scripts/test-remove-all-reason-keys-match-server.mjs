import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { readEmissions } from './source-contracts.mjs';
import { declaredValue } from './transpile-module.mjs';

const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const PATH_SERVICE = '../../Api/LancacheManager/Core/Services/Cache/ServiceRemovalPathService.cs';

test('Remove All counts its two no-log reasons by the stage keys the server ends those removals with', () => {
  const text = readFileSync(new URL(PATH_SERVICE, import.meta.url), 'utf8');
  // The stage keys the file that decides a service's removal path emits.
  const emitted = readEmissions([{ file: PATH_SERVICE, text }]).keys;
  for (const [name, key] of [
    ['SERVICE_REMOVE_NO_LOG_NEEDS_COUNT_KEY', 'signalr.serviceRemove.noLogNeedsCount'],
    ['SERVICE_REMOVE_NO_LOG_REFUSED_KEY', 'signalr.serviceRemove.noLogRefused']
  ]) {
    assert.equal(declaredValue(BULK_CONTEXT, name), key, `${name} is the server's key`);
    assert.ok(emitted.has(key), `the server ends a no-log removal with ${key}`);
  }
});
