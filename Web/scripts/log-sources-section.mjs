/**
 * Management > Logs & Cache, Log sources: the shipped section drawn whole on a hook store, for a test
 * that answers its positions reads by hand and reads what it shows.
 */

import React from 'react';
import { eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn, inert, textsIn, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

const COMPONENT = 'src/components/features/management/datasources/DatasourcesInfo.tsx';
const RECONNECT = 'src/hooks/useReconnectRefetch.ts';
const SELECTION = 'src/hooks/useSelectionSet.ts';
const UNKNOWN = 'management.datasources.position.unknown';
const PROGRESS = 'management.datasources.position.progress';

const DatasourceListSkeleton = inert('DatasourceListSkeleton');
const ErrorBlock = inert('ErrorBlock');

const source = {
  name: 'default',
  cachePath: '/cache',
  logsPath: '/logs',
  cacheWritable: true,
  logsWritable: true,
  enabled: true
};

/**
 * The shipped Log sources section, expanded, for an admin, over one log source.
 *
 * @param {boolean} connectedAtMount Whether the socket is up when the section mounts.
 * @param {Record<string, unknown>} [bindings] Imported names that replace the mount's stand-ins.
 * @returns {object} The section's `heldPage` (its `reads` are the held positions reads), its `hub`,
 *   `screen()`, which draws it once and says what it shows, and `failure()`, which draws it once
 *   and returns the message its error box shows, or null when it shows none.
 */
export const mountSection = (connectedAtMount, bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  hub.isConnected = connectedAtMount;
  let section;
  const Section = make(
    COMPONENT,
    'DatasourcesManager',
    withStubs(COMPONENT, {
      React: { ...React, ...hooks },
      ...hooks,
      DatasourceListSkeleton,
      ErrorBlock,
      useTranslation: () => ({ t: (key) => key }),
      useConfig: () => ({
        config: { dataSources: [source] },
        refreshConfig: async () => undefined,
        updateConfig: () => undefined
      }),
      useDirectoryPermissionsContext: () => ({ checkingPermissions: false }),
      useSelectionSet: make(SELECTION, 'useSelectionSet', hooks),
      useHeldValue: (value) => value,
      useOperationBusy: () => false,
      useSectionExpanded: () => [true, () => undefined],
      useAccordionGroupItem: () => undefined,
      useSignalR: () => hub,
      useReconnectRefetch: make(RECONNECT, 'useReconnectRefetch', hooks),
      ApiService: {
        getLogPositions: (...args) => section.held('getLogPositions')(...args),
        getFetchOptions: (init) => init
      },
      API_BASE: '/api',
      // The reset-running read answers at once, so only the positions reads are held.
      fetch: async () => ({ ok: true, json: async () => ({ running: false }) }),
      setInterval: () => 0,
      clearInterval: () => undefined,
      getErrorMessage: (error) => error.message,
      formatCount: (value) => String(value),
      formatBytes: (value) => String(value),
      noAutofill: {},
      ...bindings
    })
  );
  const drawOnce = () => draw(() => Section({ isAdmin: true, mockMode: false }));
  section = { ...heldPage(drawOnce, unmount), hub };
  section.screen = () => {
    const tree = drawOnce();
    const texts = textsIn(tree);
    return {
      skeleton: elementsIn(tree).some((element) => element.type === DatasourceListSkeleton),
      unknownRows: texts.filter((text) => text === UNKNOWN).length,
      positionRows: texts.filter((text) => text === PROGRESS).length
    };
  };
  section.failure = () =>
    elementsIn(drawOnce()).find((element) => element.type === ErrorBlock)?.props.message ?? null;
  return section;
};
