// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, type Dispatch, type RefObject, type SetStateAction } from 'react';
import ApiService from '@services/api.service';
import {
  FAILED_TO_REMOVE_GAME_I18N_KEY,
  FULL_PROGRESS_PERCENT
} from '@contexts/notifications/constants';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useNotifications } from '@contexts/notifications';
import type {
  EvictionRemovalCompleteEvent,
  GameRemovalCompleteEvent,
  ServiceRemovalCompleteEvent
} from '@contexts/SignalRContext/types';
import type { TFunction } from 'i18next';
import type { NotificationsContextType } from '@contexts/notifications/types';
import { useTimeoutCallback } from '@/hooks/useTimeoutCallback';
import type { GameCacheInfo, ServiceCacheInfo } from '../../../../types';
import {
  pruneGamesByRemovalTarget,
  pruneServicesByRemovalTarget,
  type CacheRemovalTarget
} from './cacheDetectionData';
import { FULL_REMOVAL_REFRESH_DELAY_MS } from './cacheEntityFilters';
import { classifyGameFromCacheInfo } from './gameRemovalEntity';

interface FinalizeBulkRemovalText {
  completeKey: string;
  partialFailureKey: string;
  canceledKey: string;
  canceledWithFailuresKey: string;
}

interface FinalizeBulkRemovalNotificationArgs {
  id: string;
  succeeded: number;
  failed: number;
  unanswered: number;
  total: number;
  canceled: boolean;
  failedAfterCancel: boolean;
  warned: number;
  failureDetail?: string;
  t: TFunction;
  updateNotification: NotificationsContextType['updateNotification'];
  text: FinalizeBulkRemovalText;
}

interface SharedRemovalHelpers {
  notifyError: (userMessage: string, error?: unknown) => void;
  t: TFunction;
  scheduleRemovalRefresh: (onDataRefresh?: () => void) => void;
  onDataRefresh?: () => void;
}

interface RunTrackedGameRemovalArgs extends SharedRemovalHelpers {
  game: GameCacheInfo;
}

interface RunTrackedServiceRemovalArgs extends SharedRemovalHelpers {
  service: ServiceCacheInfo;
  limits?: { maxFiles: number; maxBytes: number };
}

interface UseCompletedRemovalPruningArgs {
  setGames: Dispatch<SetStateAction<GameCacheInfo[]>>;
  setServices: Dispatch<SetStateAction<ServiceCacheInfo[]>>;
  removalTargetRef?: RefObject<CacheRemovalTarget | null>;
  /**
   * Runs before a prune writes. A list read still out answers with the removed entry, so the page
   * drops that answer here and ends the loading and failure it would have ended; the reload each
   * removal schedules reads the list again.
   */
  dropOlderReads: () => void;
}

export function useScheduledRemovalRefresh(
  delayMs = FULL_REMOVAL_REFRESH_DELAY_MS
): (onDataRefresh?: () => void) => void {
  const schedule = useTimeoutCallback(delayMs);

  return useCallback(
    (onDataRefresh?: () => void): void => {
      if (!onDataRefresh) {
        return;
      }

      schedule(onDataRefresh);
    },
    [schedule]
  );
}

export function useCompletedRemovalPruning({
  setGames,
  setServices,
  removalTargetRef,
  dropOlderReads
}: UseCompletedRemovalPruningArgs): void {
  const { on, off } = useSignalR();
  const { runs } = useNotifications();

  useEffect(() => {
    // A canceled or failed removal leaves the entity on disk, and so does one that failed on a datasource, so only a removal that finished everywhere prunes it.
    const handleGameRemovalComplete = (event: GameRemovalCompleteEvent) => {
      if (!event.success || event.canceled === true || event.entityKept === true) return;
      // The complete event names no service or key. The run's own row has both, from the
      // started event or, after a reload, from the recovered operation.
      // A named-game run with no key prunes nothing here; the scheduled reload refreshes the list.
      const run = runs.find((n) => n.details?.operationId === event.operationId);
      const target: CacheRemovalTarget = {
        steamAppId: event.steamAppId ?? undefined,
        epicAppId: event.epicAppId ?? undefined,
        serviceName: run?.details?.service,
        gameKey: run?.details?.gameKey
      };
      dropOlderReads();
      setGames((prev) => pruneGamesByRemovalTarget(prev, target));
    };

    const handleServiceRemovalComplete = (event: ServiceRemovalCompleteEvent) => {
      if (!event.success || event.canceled === true || event.entityKept === true) return;
      const target: CacheRemovalTarget = { serviceName: event.serviceName };
      dropOlderReads();
      setServices((prev) => pruneServicesByRemovalTarget(prev, target));
    };

    const handleEvictionRemovalComplete = (event: EvictionRemovalCompleteEvent) => {
      if (!event.success || event.canceled === true || !removalTargetRef?.current) return;
      const removalTarget = removalTargetRef.current;
      dropOlderReads();
      setGames((prev) => pruneGamesByRemovalTarget(prev, removalTarget));
      setServices((prev) => pruneServicesByRemovalTarget(prev, removalTarget));
      removalTargetRef.current = null;
    };

    on('GameRemovalComplete', handleGameRemovalComplete);
    on('ServiceRemovalComplete', handleServiceRemovalComplete);
    on('EvictionRemovalComplete', handleEvictionRemovalComplete);
    return () => {
      off('GameRemovalComplete', handleGameRemovalComplete);
      off('ServiceRemovalComplete', handleServiceRemovalComplete);
      off('EvictionRemovalComplete', handleEvictionRemovalComplete);
    };
  }, [on, off, runs, removalTargetRef, setGames, setServices, dropOlderReads]);
}

// The server's run row opens the removal's card. A request the server never accepted has no
// run, so its failure is told here.
export async function runTrackedGameRemoval({
  game,
  notifyError,
  t,
  scheduleRemovalRefresh,
  onDataRefresh
}: RunTrackedGameRemovalArgs): Promise<void> {
  const entity = classifyGameFromCacheInfo(game);

  try {
    if (entity.kind === 'epicGame') {
      if (!entity.epicAppId) {
        throw new Error(t(FAILED_TO_REMOVE_GAME_I18N_KEY));
      }
      await ApiService.removeEpicGameFromCache(game.game_name, entity.epicAppId);
    } else {
      await (entity.kind === 'namedGame'
        ? ApiService.removeNamedGameFromCache(entity.service, entity.gameName, entity.gameKey)
        : ApiService.removeGameFromCache(entity.steamAppId));
    }

    scheduleRemovalRefresh(onDataRefresh);
  } catch (err: unknown) {
    notifyError(t(FAILED_TO_REMOVE_GAME_I18N_KEY), err);
  }
}

export async function runTrackedServiceRemoval({
  service,
  limits,
  notifyError,
  t,
  scheduleRemovalRefresh,
  onDataRefresh
}: RunTrackedServiceRemovalArgs): Promise<void> {
  try {
    await ApiService.removeServiceFromCache(service.service_name, limits);

    scheduleRemovalRefresh(onDataRefresh);
  } catch (err: unknown) {
    notifyError(t('management.gameDetection.failedToRemoveService'), err);
  }
}

export const finalizeBulkRemovalNotification = ({
  id,
  succeeded,
  failed,
  unanswered,
  total,
  canceled,
  failedAfterCancel,
  warned,
  failureDetail,
  t,
  updateNotification,
  text
}: FinalizeBulkRemovalNotificationArgs): void => {
  // Items that finished with a warning stay named on every ending, canceled and partly failed included.
  const warnedDetail =
    warned > 0 ? t('common.notifications.warnings.bulkItemsWarned', { count: warned }) : undefined;
  // So do items without an answer: the server may still remove them.
  const unansweredDetail = unanswered > 0 ? t('common.errors.changeNoAnswer') : undefined;
  const detailMessage = [failureDetail, unansweredDetail, warnedDetail]
    .filter((part): part is string => part !== undefined)
    .join(' ');

  // A canceled batch follows the run ending rules. `details` merges only at the top level, so the
  // function form keeps the item ids that hold the batch's kept failures inside this card. An item
  // that failed after X, or before the server gave it a run, is a failure this card must keep, so
  // the card turns red and stays until closed rather than leaving gray with that failure.
  if (canceled) {
    updateNotification(id, (card) => {
      const holdsFailure = failedAfterCancel || card.details?.failedWithoutRun === true;
      return {
        status: holdsFailure ? 'failed' : 'canceled',
        message:
          failed > 0
            ? t(text.canceledWithFailuresKey, {
                count: succeeded,
                failed,
                total
              })
            : t(text.canceledKey, {
                count: succeeded,
                total
              }),
        ...(detailMessage ? { detailMessage } : {}),
        details: {
          ...card.details,
          canceled: !holdsFailure,
          canceling: false,
          // Keeps the card until it is closed when nothing failed, so the no-answer text can be read.
          ...(!holdsFailure && unanswered > 0 ? { notificationType: 'warning' as const } : {})
        }
      };
    });
    return;
  }

  // Some items failed and others were removed, or may still be, is an amber card that stays until
  // closed; every item failed is a red one.
  if (failed > 0) {
    const partly = succeeded > 0 || unanswered > 0;
    updateNotification(id, (card) => ({
      status: partly ? 'completed' : 'failed',
      progress: FULL_PROGRESS_PERCENT,
      message: t(text.partialFailureKey, {
        count: succeeded,
        failed,
        total
      }),
      ...(detailMessage ? { detailMessage } : {}),
      details: partly ? { ...card.details, notificationType: 'warning' as const } : card.details
    }));
    return;
  }

  // An item that finished with a warning draws its own amber card, and the batch ends amber and counts
  // it. An item without an answer turns the batch amber too.
  updateNotification(id, (card) => ({
    status: 'completed',
    progress: FULL_PROGRESS_PERCENT,
    message: t(text.completeKey, {
      count: succeeded,
      total
    }),
    ...(warnedDetail || unansweredDetail
      ? {
          detailMessage,
          details: { ...card.details, notificationType: 'warning' as const }
        }
      : {})
  }));
};
