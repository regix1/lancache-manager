// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useMemo } from 'react';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { ProgressBar } from '@components/ui/ProgressBar';
import type { FailureAttempt } from '@utils/failureAttempt';
import { formatBytes, formatCount, formatPercent } from '@utils/formatters';
import { detectionGameKey } from '@utils/gameDetection';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { useHeldValue } from '@hooks/useHeldValue';
import { useTranslation } from 'react-i18next';
import type { GameCacheInfo, ServiceCacheInfo } from '../../../types';

type RemovalTarget =
  | { type: 'game'; data: GameCacheInfo }
  | { type: 'service'; data: ServiceCacheInfo };

interface CacheRemovalModalProps {
  target: RemovalTarget | null;
  onClose: () => void;
  onConfirm: () => void;
  titleOverride?: string;
  descriptionOverride?: string;
  evictedCount?: number;
  evictedBytes?: number;
  /**
   * Files the removal will actually delete, counted against the disk when this dialog opened.
   * Replaces the detection snapshot's number, which describes a different set: the snapshot
   * counts what the last scan saw, the removal reaches every URL the service ever logged.
   */
  fileCount?: number;
  /** Total size of the counted files; null until a count has returned (or when none was run). */
  fileBytes: number | null;
  /** What the count is doing, or why it produced no number. Shown until `fileCount` arrives. */
  statusMessage?: string;
  /** Progress percentage (0-100) reported while the count is running; null otherwise. */
  countPercent?: number | null;
  confirmDisabled?: boolean;
  /** True while the count is still walking, so the confirm button spins rather than only graying out. */
  confirmBusy?: boolean;
  /** True from the confirm click until the server answers; only Confirm shows it. */
  confirming: boolean;
  /** Why the server refused the removal; the dialog stays open to show it. */
  error: FailureAttempt | null;
  /** Counts again; set only while the count failed, and shown as Retry beside its line. */
  onRetry?: () => void;
  /** True while the retried count's start is unanswered; only Retry shows it. */
  retryBusy?: boolean;
  /** Moves the running count to the background and closes the dialog; unset when unavailable. */
  onBackground?: () => void;
  /** True while the background handoff request is in flight; only that button shows it. */
  backgroundBusy?: boolean;
  /** Formatted server expiry of a finished count; rendered with the shared kept-until key. */
  keptUntilTime?: string;
  /**
   * True when a reopened dialog starts a new count after an earlier kept result expired, or when
   * the shown count's kept time passed while the dialog stayed open.
   */
  countExpired?: boolean;
}

const CacheRemovalModal: React.FC<CacheRemovalModalProps> = ({
  target,
  onClose,
  onConfirm,
  titleOverride,
  descriptionOverride,
  evictedCount,
  evictedBytes,
  fileCount: liveFileCount,
  fileBytes: liveFileBytes,
  statusMessage: liveStatusMessage,
  countPercent: liveCountPercent,
  confirmDisabled: liveConfirmDisabled,
  confirmBusy: liveConfirmBusy,
  confirming: liveConfirming,
  error: liveError,
  onRetry: liveOnRetry,
  retryBusy: liveRetryBusy,
  onBackground: liveOnBackground,
  backgroundBusy: liveBackgroundBusy,
  keptUntilTime: liveKeptUntilTime,
  countExpired: liveCountExpired
}) => {
  const { t } = useTranslation();
  // The dialog closes when `target` clears, and the parent resets the shared count figures when
  // another removal dialog opens. The held copy keeps what it showed on screen while it fades.
  const live = useMemo(
    () => ({
      shownTarget: target,
      fileCount: liveFileCount,
      fileBytes: liveFileBytes,
      statusMessage: liveStatusMessage,
      countPercent: liveCountPercent,
      confirmDisabled: liveConfirmDisabled,
      confirmBusy: liveConfirmBusy,
      confirming: liveConfirming,
      error: liveError,
      onRetry: liveOnRetry,
      retryBusy: liveRetryBusy,
      onBackground: liveOnBackground,
      backgroundBusy: liveBackgroundBusy,
      keptUntilTime: liveKeptUntilTime,
      countExpired: liveCountExpired
    }),
    [
      target,
      liveFileCount,
      liveFileBytes,
      liveStatusMessage,
      liveCountPercent,
      liveConfirmDisabled,
      liveConfirmBusy,
      liveConfirming,
      liveError,
      liveOnRetry,
      liveRetryBusy,
      liveOnBackground,
      liveBackgroundBusy,
      liveKeptUntilTime,
      liveCountExpired
    ]
  );
  const {
    shownTarget,
    fileCount,
    fileBytes,
    statusMessage,
    countPercent,
    confirmDisabled,
    confirmBusy,
    confirming,
    error,
    onRetry,
    retryBusy,
    onBackground,
    backgroundBusy,
    keptUntilTime,
    countExpired
  } = useHeldValue(target ? live : null) ?? live;

  const isGame = shownTarget?.type === 'game';
  const isEvictedRemoval = titleOverride !== undefined && evictedCount !== undefined;

  const modalTitle =
    titleOverride ??
    (isGame ? t('modals.cacheRemoval.titleGame') : t('modals.cacheRemoval.titleService'));

  let body: React.ReactNode = null;
  if (shownTarget) {
    const name = isGame
      ? shownTarget.data.game_name
      : formatServiceLabel(shownTarget.data.service_name);
    const filesCount = shownTarget.data.cache_files_found;
    const totalSize = shownTarget.data.total_size_bytes;
    const depotCount = isGame ? shownTarget.data.depot_ids.length : 0;
    // Two editions of one title are told apart by their key, the same one the game card shows.
    const gameKey = isGame ? detectionGameKey(shownTarget.data) : null;
    const modalDescription =
      descriptionOverride ??
      (gameKey
        ? t('modals.cacheRemoval.confirmGameKeyed', { name, gameKey })
        : isGame
          ? t('modals.cacheRemoval.confirmGame', { name })
          : t('modals.cacheRemoval.confirmService', { name }));

    // A counted number describes exactly what the removal will delete, so it replaces the
    // detection snapshot rather than sitting beside it. Until the count returns there is no
    // honest number to show, only what the count is doing.
    let summary: string;
    if (isEvictedRemoval) {
      summary = t('modals.cacheRemoval.summaryEvicted', {
        count: evictedCount,
        size: formatBytes(evictedBytes ?? 0)
      });
    } else if (fileCount !== undefined && fileBytes !== null) {
      summary = t(
        isGame
          ? 'modals.cacheRemoval.summaryGameCounted'
          : 'modals.cacheRemoval.summaryServiceCounted',
        { formattedCount: formatCount(fileCount), size: formatBytes(fileBytes) }
      );
    } else if (statusMessage !== undefined) {
      summary = statusMessage;
    } else {
      summary = t(
        isGame ? 'modals.cacheRemoval.summaryGame' : 'modals.cacheRemoval.summaryService',
        {
          formattedCount: formatCount(filesCount),
          size: formatBytes(totalSize)
        }
      );
    }

    body = (
      <>
        <p className="text-themed-secondary">{modalDescription}</p>

        {/* One sentence rather than the six bullets this used to be. The old list spelled out the
            record tables and where progress appears, which is not what the reader is deciding. */}
        <Alert
          color="warning"
          icon={null}
          action={
            onRetry && (
              <Button
                type="button"
                size="sm"
                variant="default"
                onClick={onRetry}
                loading={retryBusy}
              >
                {t('common.retry')}
              </Button>
            )
          }
        >
          <div className="space-y-1">
            {!isEvictedRemoval && countExpired && fileCount === undefined && (
              <p className="text-sm">{t('modals.cacheRemoval.countExpired')}</p>
            )}
            <p className="text-sm">{summary}</p>
            {!isEvictedRemoval &&
              fileCount === undefined &&
              countPercent !== null &&
              countPercent !== undefined &&
              countPercent > 0 && (
                <div className="pt-1">
                  <ProgressBar
                    value={countPercent}
                    height="sm"
                    label={t('aria.progressLabel')}
                    caption={
                      <p className="text-xs mt-1 text-right text-themed-muted tabular-nums">
                        {formatPercent(countPercent, 1)}
                      </p>
                    }
                  />
                </div>
              )}
            {!isEvictedRemoval && isGame && depotCount > 0 && (
              <p className="text-sm">
                {t('modals.cacheRemoval.depotScope', { count: depotCount })}
              </p>
            )}
            {!isEvictedRemoval &&
              fileCount !== undefined &&
              fileBytes !== null &&
              keptUntilTime && (
                <p className="text-sm tabular-nums">
                  {t('modals.cacheRemoval.keptUntil', { time: keptUntilTime })}
                </p>
              )}
            {!isEvictedRemoval && fileCount !== undefined && countExpired && (
              <p className="text-sm">{t('modals.cacheRemoval.countOutOfDate')}</p>
            )}
            {!isEvictedRemoval && onBackground !== undefined && (
              <p className="text-sm">{t('modals.cacheRemoval.backgroundKeptHint')}</p>
            )}
          </div>
        </Alert>
      </>
    );
  }

  const secondaryAction = !isEvictedRemoval ? (
    <Button
      type="button"
      variant="default"
      onClick={onBackground}
      loading={onBackground ? backgroundBusy : false}
      aria-hidden={onBackground ? undefined : true}
      tabIndex={onBackground ? undefined : -1}
      className={`confirmation-modal__secondary min-h-[44px] sm:min-h-10${onBackground ? '' : ' invisible'}`}
    >
      {t('modals.cacheRemoval.keepCountingInBackground')}
    </Button>
  ) : undefined;

  return (
    <ConfirmationModal
      opened={target !== null}
      onClose={onClose}
      onConfirm={onConfirm}
      title={modalTitle}
      size={isEvictedRemoval ? undefined : 'lg'}
      confirmDisabled={confirmDisabled}
      confirmBusy={confirmBusy}
      loading={confirming}
      secondaryAction={secondaryAction}
      confirmLabel={
        titleOverride !== undefined && evictedCount !== undefined
          ? t('modals.cacheRemoval.removeEvictedButton')
          : t('modals.cacheRemoval.removeButton')
      }
    >
      {body}
      {error !== null && (
        <Alert color="error" key={error.attempt}>
          <p className="text-sm">{error.text}</p>
        </Alert>
      )}
    </ConfirmationModal>
  );
};

export default CacheRemovalModal;
