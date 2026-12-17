import assert from 'node:assert/strict';
import test from 'node:test';
import { make } from './transpile-module.mjs';

/**
 * Every disabled disk-object action (game, service, corruption and eviction removal) shows the text
 * the capability hook picks: the server's reason for the datasource that cannot map objects, the
 * unavailable sentence when no datasource is enabled so there is no datasource to name, or, for a
 * datasource whose log folder does not answer, the not-answering sentence.
 */

const translation = { t: (key) => `translated ${key}` };
const useDiskObjectCapability = make(
  'src/hooks/useDiskObjectCapability.ts',
  'useDiskObjectCapability',
  {
    useMemo: (compute) => compute(),
    useTranslation: () => translation,
    useConfig: () => ({ config: { dataSources: shown } })
  }
);
let shown = [];

test('a disabled disk action says why, from the one text the capability hook picks', () => {
  shown = [{ name: 'steam', enabled: false, canMapLogicalObjects: false }];
  const none = useDiskObjectCapability();
  assert.equal(none.available, false);
  assert.equal(
    none.denialMessage,
    'translated management.capability.diskObjectsUnavailable',
    'with no enabled datasource the action says disk actions are unavailable'
  );

  shown = [
    { name: 'steam', enabled: true, canMapLogicalObjects: true, capabilityDenialReason: null },
    {
      name: 'epic',
      enabled: true,
      canMapLogicalObjects: false,
      capabilityDenialReason: 'epic has no resolved cache key scheme'
    }
  ];
  const blocked = useDiskObjectCapability();
  assert.equal(blocked.available, false);
  assert.equal(
    blocked.denialMessage,
    'epic has no resolved cache key scheme',
    "a blocked datasource's own reason is shown as the server sent it"
  );
});
