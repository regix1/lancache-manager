// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { ProgressBar } from '@components/ui/ProgressBar';
import { useHeldValue } from '@hooks/useHeldValue';
import type { FailureAttempt } from '@utils/failureAttempt';
import { formatBytes, formatCount, formatPercent } from '@utils/formatters';
import type { UnmappedService } from '../../../types';
import UnmappedCountServicesList from './UnmappedCountServicesList';

interface UnmappedRemovalModalProps {
  opened: boolean;
  onClose: () => void;
  onConfirm: () => void;
  onRetry: () => void;
  /** True while the retried count's start is unanswered; only Retry shows it. */
  retryBusy: boolean;
  /** Files the removal would delete; null until the count returns. */
  files: number | null;
  bytes: number | null;
  services: UnmappedService[];
  /** The count failed before it produced a number. */
  failed: boolean;
  /**
   * How many counts have failed; it moves on every failure, so a Retry that fails the same way
   * draws a new failure box that is read out again.
   */
  failures: number;
  /** Why the count failed, when the server said; shown under the failure line. */
  failureReason: string | null;
  /** What the running count is doing. Shown beside the spinner until the count returns. */
  statusMessage: string;
  /** Progress percentage (0-100) reported while the count is running; null otherwise. */
  countPercent?: number | null;
  /** True from the confirm click until the server answers; only Confirm shows it. */
  confirming: boolean;
  /** Why the server refused the removal; stays until a new count or confirm replaces it. */
  error: FailureAttempt | null;
  /** Formatted server expiry of a finished count; rendered with the shared kept-until key. */
  keptUntilTime?: string;
  /** True when the shown count's kept time passed while the dialog stayed open. */
  countExpired?: boolean;
}

const UnmappedRemovalModal: React.FC<UnmappedRemovalModalProps> = ({
  opened,
  onClose,
  onConfirm,
  onRetry,
  retryBusy: liveRetryBusy,
  files: liveFiles,
  bytes: liveBytes,
  services: liveServices,
  failed: liveFailed,
  failures: liveFailures,
  failureReason: liveFailureReason,
  statusMessage: liveStatusMessage,
  countPercent: liveCountPercent,
  confirming: liveConfirming,
  error: liveError,
  keptUntilTime: liveKeptUntilTime,
  countExpired: liveCountExpired
}) => {
  const { t } = useTranslation();

  // The parent shares one set of count figures with the game and service removal dialogs and
  // resets them when either opens, and clears the busy flag as the dialog closes. A dialog that is
  // fading out keeps what it showed as it closed.
  const liveFigures = useMemo(
    () => ({
      files: liveFiles,
      bytes: liveBytes,
      services: liveServices,
      failed: liveFailed,
      failures: liveFailures,
      failureReason: liveFailureReason,
      statusMessage: liveStatusMessage,
      countPercent: liveCountPercent,
      confirming: liveConfirming,
      error: liveError,
      retryBusy: liveRetryBusy,
      keptUntilTime: liveKeptUntilTime,
      countExpired: liveCountExpired
    }),
    [
      liveFiles,
      liveBytes,
      liveServices,
      liveFailed,
      liveFailures,
      liveFailureReason,
      liveStatusMessage,
      liveCountPercent,
      liveConfirming,
      liveError,
      liveRetryBusy,
      liveKeptUntilTime,
      liveCountExpired
    ]
  );
  const {
    files,
    bytes,
    services,
    failed,
    failures,
    failureReason,
    statusMessage,
    countPercent,
    confirming,
    error,
    retryBusy,
    keptUntilTime,
    countExpired
  } = useHeldValue(opened ? liveFigures : null) ?? liveFigures;

  let countBody: React.ReactNode;
  if (failed) {
    countBody = (
      <Alert
        color="error"
        key={failures}
        action={
          <Button type="button" size="sm" variant="default" onClick={onRetry} loading={retryBusy}>
            {t('common.retry')}
          </Button>
        }
      >
        <p className="text-sm">{t('modals.unmappedRemoval.countFailed')}</p>
        {failureReason && <p className="text-sm">{failureReason}</p>}
      </Alert>
    );
  } else if (files === null || bytes === null) {
    countBody = (
      <div className="space-y-2" role="status">
        <div className="flex items-center gap-2 text-sm text-themed-secondary">
          <LoadingSpinner inline size="sm" className="text-themed-accent flex-shrink-0" />
          <span>{statusMessage}</span>
        </div>
        {countPercent !== null && countPercent !== undefined && countPercent > 0 && (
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
        )}
      </div>
    );
  } else if (files === 0) {
    countBody = (
      <p className="text-sm text-themed-secondary">{t('modals.unmappedRemoval.nothingToRemove')}</p>
    );
  } else {
    countBody = (
      <>
        <p className="font-medium text-themed-primary tabular-nums">
          {t('modals.unmappedRemoval.summary', {
            count: files,
            formattedCount: formatCount(files),
            size: formatBytes(bytes)
          })}
        </p>
        <UnmappedCountServicesList services={services} />
        {keptUntilTime && (
          <p className="text-xs text-themed-muted tabular-nums">
            {t('modals.cacheRemoval.keptUntil', { time: keptUntilTime })}
          </p>
        )}
        {countExpired && (
          <p className="text-xs text-themed-muted">{t('modals.cacheRemoval.countOutOfDate')}</p>
        )}
      </>
    );
  }

  return (
    <ConfirmationModal
      opened={opened}
      onClose={onClose}
      onConfirm={onConfirm}
      title={t('modals.unmappedRemoval.title')}
      confirmLabel={t('modals.unmappedRemoval.confirm')}
      confirmColor="red"
      confirmDisabled={!files}
      loading={confirming}
    >
      <p className="text-themed-secondary">{t('modals.unmappedRemoval.description')}</p>
      <div className="unmapped-removal-count">{countBody}</div>
      {error !== null && (
        <Alert color="error" key={error.attempt}>
          <p className="text-sm">{error.text}</p>
        </Alert>
      )}
    </ConfirmationModal>
  );
};

export default UnmappedRemovalModal;
