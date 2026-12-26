import React from 'react';
import { eventHub, hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { ApiError, isUnansweredError } from './failure-attempt.mjs';
import {
  appTranslator,
  bindLifted,
  declaredValue,
  liftConstArrow,
  make
} from './transpile-module.mjs';

const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const BATCH_QUEUE = 'src/hooks/useBatchQueue.ts';
const HELPERS = 'src/components/features/management/game-detection/cacheRemovalHelpers.ts';

const t = (key, options) => appTranslator.t(key, options);

const finalizeBulkRemovalNotification = bindLifted(
  liftConstArrow(HELPERS, 'finalizeBulkRemovalNotification'),
  {
    FULL_PROGRESS_PERCENT: declaredValue(
      'src/contexts/notifications/constants.ts',
      'FULL_PROGRESS_PERCENT'
    )
  }
);

/**
 * The bulk removal provider over a notification list, with every removal run held until the test ends it.
 * `apiOverrides` replaces single server requests, or is the shipped `ApiService` class itself.
 * `formatServiceLabel` names a service on the card; by default the card shows the key it was given.
 */
export const mountBulkRemoval = (apiOverrides = {}, formatServiceLabel = (service) => service) => {
  const { hooks, draw } = hookStore();
  const box = { notifications: [] };
  const runEnds = new Map();
  let nextRun = 0;
  const updateNotification = (id, updates) => {
    box.notifications = box.notifications.map((card) =>
      card.id === id
        ? { ...card, ...(typeof updates === 'function' ? updates(card) : updates) }
        : card
    );
  };
  const notifications = {
    addNotification: (input) => {
      box.notifications = [...box.notifications, { ...input, id: 'bulk' }];
      return 'bulk';
    },
    updateNotification,
    runs: [],
    waitForRunEnd: (operationId) => new Promise((resolve) => runEnds.set(operationId, resolve))
  };
  const useNotifications = () => ({ ...notifications, notifications: box.notifications });
  const ApiService =
    typeof apiOverrides === 'function'
      ? apiOverrides
      : {
          removeServiceFromCache: async () => ({
            operationId: `run-${++nextRun}`,
            status: 'running'
          }),
          cancelOperation: async () => ({}),
          ...apiOverrides
        };
  const useBatchQueue = make(
    BATCH_QUEUE,
    'useBatchQueue',
    withStubs(BATCH_QUEUE, {
      ...hooks,
      ApiError,
      ApiService,
      useNotifications,
      i18n: { t },
      isUnansweredError,
      useErrorHandler: () => ({ notifyError: () => undefined })
    })
  );
  const Removals = make(
    BULK_CONTEXT,
    'BulkRemovalProvider',
    withStubs(BULK_CONTEXT, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      ApiService,
      useNotifications,
      useSignalR: () => eventHub(),
      useBatchQueue,
      finalizeBulkRemovalNotification,
      formatServiceLabel,
      isUnansweredError,
      BulkRemovalContext: { Provider: 'Provider' }
    })
  );
  const shown = () => draw(() => Removals({ children: null })).props.value;
  return {
    shown,
    runEnds,
    card: () => box.notifications.find((card) => card.id === 'bulk'),
    /** The X on the batch card, as the card's cancel handler marks it. */
    pressX: () =>
      updateNotification('bulk', (card) => ({ details: { ...card.details, canceling: true } }))
  };
};
