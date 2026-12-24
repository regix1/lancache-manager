import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { mountBulkRemoval } from './bulk-removal-page.mjs';
import { eventHub, heldPage, mount, turns } from './component-hooks.mjs';
import { inert as stub, ofType, textsIn, withStubs } from './component-tree.mjs';
import { compileTree, inert, translator } from './transpile-module.mjs';

/**
 * A service row on the Storage page is titled with the service's label (`wsus` reads "Wsus",
 * `epicgames` reads "Epic Games"). Every card and dialog that removes such a row names it the same
 * way, never by the key the server uses.
 */

const { formatServiceLabel } = await import(
  await compileTree('../src/utils/serviceDisplayName.ts')
);
const t = translator('en');
const SERVICES = ['wsus', 'epicgames', 'xboxlive'];

const serviceRow = (service) => ({
  service_name: service,
  cache_files_found: 3,
  total_size_bytes: 1000,
  evicted_downloads_count: 3,
  evicted_bytes: 1000,
  sample_urls: [],
  datasources: ['default']
});

/** The bulk card's line while `run` removes the service. */
const bulkCardLine = async (run, service) => {
  const page = mountBulkRemoval(
    { removeEvictedForService: async () => ({ operationId: 'run-1', status: 'running' }) },
    formatServiceLabel
  );
  const running = page.shown()[run]([{ kind: 'service', service: serviceRow(service) }], {});
  await turns(5);
  const { message } = page.card();
  page.runEnds.get('run-1')({ operationId: 'run-1', status: 'completed' });
  await running;
  return message;
};

/** Every line of the shipped removal dialog drawn with `props`. */
const dialogLines = (props) => {
  const dialog = mount('src/components/modals/cache/CacheRemovalModal.tsx', 'CacheRemovalModal', {
    useTranslation: () => ({ t }),
    useHeldValue: (value) => value,
    formatBytes: String,
    formatCount: String,
    formatServiceLabel
  });
  return textsIn(dialog.draw(props)).join('\n');
};

const STORAGE = 'src/components/features/management/sections/StorageSection.tsx';

/** The page's other imports: a component draws nothing and a hook or helper answers nothing. React stays. */
const pageStandIns = Object.fromEntries(
  Object.entries(
    withStubs(STORAGE, {}, (name) => (/^[A-Z][a-z]/.test(name) ? stub(name) : inert()))
  ).filter(([name]) => name !== 'React' && !(name in React))
);

/** The dialog the Storage page opens for the Remove button of an evicted service. */
const evictedDialogLines = async (service) => {
  const hub = eventHub();
  const { draw, unmount } = mount(STORAGE, 'StorageSectionContent', {
    ...pageStandIns,
    useTranslation: () => ({ t }),
    useConfig: () => ({ config: { dataSources: [] } }),
    useSignalR: () => hub,
    useHeldValue: (value) => value,
    useCacheRemovalActive: () => false,
    useOperationBusy: () => false,
    useSectionExpanded: () => [true, () => undefined],
    useSelectionSet: () => ({
      selected: new Set(),
      isSelected: () => false,
      setMany: () => undefined
    }),
    getNginxReopenGateForEntities: () => ({ available: true, messageKey: null }),
    detectionGameKey: () => null,
    formatServiceLabel,
    loadCachedDetectionSnapshot: async () => ({ games: [], services: [serviceRow(service)] }),
    getEvictedGames: (games) => games,
    getEvictedServices: (services) => services,
    ApiService: { getOrphanedDownloads: async () => ({ groups: [] }) }
  });
  const page = heldPage(
    () => draw({ isAdmin: true, mockMode: false, gameCacheRefreshKey: 0 }),
    unmount
  );
  await page.settle();
  const [{ props: list }] = ofType(page.drawOnce(), 'EvictedItemsList');
  list.onRemoveService(list.services[0]);
  const [{ props }] = ofType(page.drawOnce(), 'CacheRemovalModal');
  page.unmount();
  return dialogLines(props);
};

const places = {
  'Remove All card of the game cache': (service) => bulkCardLine('runCacheRemoval', service),
  'Remove Selected card of the evicted items': (service) =>
    bulkCardLine('runEvictedRemoval', service),
  'removal dialog of the game cache': async (service) =>
    dialogLines({
      target: { type: 'service', data: serviceRow(service) },
      fileBytes: null,
      confirming: false,
      error: null
    }),
  'removal dialog of the evicted items': evictedDialogLines
};

test('every card and dialog that removes a service names it by its label', async () => {
  const raw = [];
  for (const [place, linesFor] of Object.entries(places)) {
    for (const service of SERVICES) {
      const lines = await linesFor(service);
      const label = formatServiceLabel(service);
      if (!lines.includes(label) || lines.includes(service))
        raw.push(`${place}: expected "${label}", shown: ${lines.replaceAll('\n', ' | ')}`);
    }
  }
  assert.deepEqual(raw, [], `a service is shown by its key:\n${raw.join('\n')}`);
});
