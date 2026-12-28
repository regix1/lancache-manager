// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { Database, CheckCircle } from 'lucide-react';
import { Button } from '@components/ui/Button';
import { ProgressBar } from '@components/ui/ProgressBar';
import { usePicsProgress } from '@contexts/usePicsProgress';
import type { PicsProgress } from '@contexts/PicsProgressContext.types';
import ApiService from '@services/api.service';
import { ApiError } from '@services/apiError';
import { getChangeErrorMessage, getErrorMessage } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';
import { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } from '@utils/statusVariant';

interface PicsProgressStepProps {
  onComplete: () => void;
  onProcessingStateChange?: (isProcessing: boolean) => void;
  onCancel?: () => void;
}

export const PicsProgressStep: React.FC<PicsProgressStepProps> = ({
  onComplete,
  onProcessingStateChange,
  onCancel
}) => {
  const { t } = useTranslation();
  const { progress, dropProgressReads, refreshProgress } = usePicsProgress();
  const [isComplete, setIsComplete] = useState(false);
  // cancelInFlight tracks the local HTTP round-trip for cancelSteamKitRebuild().
  // This is intentionally separate from progress?.canceling (the server-ack state
  // propagated via usePicsProgress SignalR). The local flag covers the click→HTTP-response
  // window before the server has acknowledged the cancel; progress?.canceling covers
  // the server-ack→completion window. UniversalNotificationBar is NOT mounted during
  // onboarding, so this component owns its own cancel-button spinner lifecycle.
  const [cancelInFlight, setCancelInFlight] = useState(false);
  const [cancelFailure, setCancelFailure] = useState<FailureAttempt | null>(null);
  // The progress Retry was pressed on, whether the server started a run for it, and why that press
  // started nothing. Both belong to that failure only. A read of the same run hands back a new
  // object with the same start time and status, so until the server says it started one, only a
  // change of those is a new run. Once it has, any newer progress is that run (its Started event,
  // its other events or a read), which ends the wait even when that run fails at once with the same
  // start time and its start and end land in the same update, so no render ever sees it running.
  const [retry, setRetry] = useState<{
    run: PicsProgress | null;
    started: boolean;
    error: string | null;
  } | null>(null);
  // Moves on every Retry, so a press that fails the same way again is read out.
  const [retryAttempt, setRetryAttempt] = useState(0);
  // Every Retry start request still out, so a cancel waits for each crawl those requests may start.
  const retryStartRef = React.useRef<Set<Promise<void>>>(new Set());
  const completeTimerRef = React.useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => {
    return () => {
      if (completeTimerRef.current) {
        clearTimeout(completeTimerRef.current);
      }
    };
  }, []);

  // A failed crawl reports `failed` on both its completion event and the progress poll. A canceled
  // one reports `canceled` on both, also when the cancel came from another window, and it offers
  // the same way back as a failed one.
  const isFailed = !!progress && !progress.isProcessing && progress.status === 'failed';
  const isCanceled = !!progress && !progress.isProcessing && progress.status === 'canceled';
  const hasEnded = isFailed || isCanceled;
  const sameRun =
    retry !== null &&
    (retry.started
      ? progress === retry.run
      : progress?.startTime === retry.run?.startTime && progress?.status === retry.run?.status);
  const shownRetry = sameRun ? retry : null;
  const retrying = shownRetry !== null && shownRetry.error === null;

  const handleCancel = async () => {
    if (cancelInFlight) return;
    if (hasEnded && !retrying) {
      onCancel?.();
      return;
    }
    setCancelInFlight(true);
    try {
      // Until a Retry's start answers, the server may have no crawl yet and answer 404 for one that
      // is about to start, so the cancel goes out once every start has answered. With none out it
      // goes out in the click itself.
      if (retryStartRef.current.size > 0) await Promise.all(retryStartRef.current);
      await ApiService.cancelSteamKitRebuild();
      onCancel?.();
    } catch (error: unknown) {
      // No crawl running: it already ended, which is what the cancel asked for.
      if (error instanceof ApiError && error.status === 404) {
        onCancel?.();
        return;
      }
      console.error('Failed to cancel PICS rebuild:', getErrorMessage(error));
      setCancelFailure(failedAttempt(getChangeErrorMessage(error)));
    } finally {
      setCancelInFlight(false);
    }
  };

  const handleRetry = async () => {
    if (retrying) return;
    const run = progress;
    // A read sent before this press can answer after the new crawl started, with the old failure.
    dropProgressReads();
    setRetry({ run, started: false, error: null });
    setRetryAttempt((attempt) => attempt + 1);
    const start = ApiService.triggerSteamKitRebuild(false).then(
      (response) => {
        if (response.started) {
          // A cancel failure belonged to the crawl the new one replaces.
          setCancelFailure(null);
          setRetry({ run, started: true, error: null });
        } else {
          setRetry({
            run,
            started: false,
            error: response.rebuildInProgress
              ? t('initialization.depotInit.operationInProgress')
              : t('initialization.depotInit.failedToGenerate')
          });
        }
      },
      (error: unknown) => {
        setRetry({ run, started: false, error: getChangeErrorMessage(error) });
      }
    );
    retryStartRef.current.add(start);
    await start;
    retryStartRef.current.delete(start);
    await refreshProgress();
  };

  useEffect(() => {
    const isProcessing = progress?.isProcessing || false;
    onProcessingStateChange?.(isProcessing);
    return () => {
      onProcessingStateChange?.(false);
    };
  }, [progress?.isProcessing, onProcessingStateChange]);

  const isInitializing = () => {
    if (!progress) return true;
    if (progress.isProcessing && (progress.progressPercent === 0 || !progress.progressPercent)) {
      return true;
    }
    return false;
  };

  const getStatusMessage = () => {
    if (!progress) return t('initialization.picsProgress.initializing');
    // The last depot mapping event names its step; a polled answer alone carries only the phase.
    if (progress.stageKey) return t(progress.stageKey, progress.context ?? {});
    if (progress.status === 'connecting') {
      return t('initialization.picsProgress.connecting');
    }
    return t('initialization.picsProgress.processing');
  };

  useEffect(() => {
    if (progress && !progress.isProcessing && progress.status === 'completed') {
      if (!isComplete) {
        setIsComplete(true);
        // Auto-advance after showing success
        completeTimerRef.current = setTimeout(() => {
          onComplete();
        }, 1500);
      }
    }
  }, [progress, isComplete, onComplete]);

  const progressPercent = Math.min(100, Math.max(0, progress?.progressPercent || 0));
  const headerSurface =
    STATUS_SURFACE_CLASSES[
      isComplete
        ? VARIANT_BY_STATUS.completed
        : isCanceled
          ? VARIANT_BY_STATUS.canceled
          : hasEnded
            ? VARIANT_BY_STATUS.failed
            : VARIANT_BY_STATUS.running
    ];

  return (
    <div className="space-y-5">
      {/* Header */}
      <div className="flex flex-col items-center text-center">
        <div
          className={`w-16 h-16 rounded-full flex items-center justify-center mb-4 ${headerSurface.bg}`}
        >
          {isComplete ? (
            <CheckCircle className={`w-8 h-8 ${headerSurface.icon}`} />
          ) : hasEnded ? (
            <Database className={`w-8 h-8 ${headerSurface.icon}`} />
          ) : (
            <Database className={`w-8 h-8 animate-pulse ${headerSurface.icon}`} />
          )}
        </div>
        <h3 className="text-xl font-semibold text-themed-primary mb-1">
          {isComplete
            ? t('initialization.picsProgress.complete')
            : isCanceled
              ? t('initialization.picsProgress.canceled')
              : isFailed
                ? t('initialization.picsProgress.failed')
                : t('initialization.picsProgress.building')}
        </h3>
        <p className="text-sm text-themed-secondary max-w-md">
          {isComplete
            ? t('initialization.picsProgress.completeDesc')
            : isCanceled
              ? t('initialization.picsProgress.canceledDesc')
              : isFailed
                ? t('initialization.picsProgress.failedDesc')
                : t('initialization.picsProgress.buildingDesc')}
        </p>
      </div>

      {/* Progress Section */}
      {hasEnded ? (
        (progress.stageKey || shownRetry?.error) && (
          <div className="p-4 rounded-lg text-center bg-themed-tertiary">
            {progress.stageKey && (
              <p className="text-base font-medium text-themed-primary">{getStatusMessage()}</p>
            )}
            {shownRetry?.error && (
              <p key={retryAttempt} className="text-sm text-themed-error mt-1" role="alert">
                {shownRetry.error}
              </p>
            )}
          </div>
        )
      ) : isComplete ? (
        <div className="p-4 rounded-lg text-center bg-themed-success">
          <p className="text-sm font-medium text-themed-success">
            {progress?.depotMappingsFound
              ? t('initialization.picsProgress.mappingsReady', {
                  count: progress.depotMappingsFound
                })
              : t('initialization.picsProgress.mappingsReadyGeneric')}
          </p>
        </div>
      ) : (
        <div className="space-y-4">
          {/* Status */}
          <div className="p-4 rounded-lg text-center bg-themed-tertiary">
            <p className="text-base font-medium text-themed-primary mb-1">{getStatusMessage()}</p>
            {!isInitializing() &&
              progress?.processedBatches !== undefined &&
              progress.totalBatches > 0 &&
              progress.stageKey !== 'signalr.depotMapping.batchProgress' && (
                <p className="text-sm text-themed-secondary">
                  {t('initialization.picsProgress.batches', {
                    processed: progress.processedBatches,
                    total: progress.totalBatches
                  })}
                </p>
              )}
            {!isInitializing() &&
              progress?.depotMappingsFound !== undefined &&
              progress.depotMappingsFound > 0 && (
                <p className="text-xs text-themed-muted mt-1">
                  {t('initialization.picsProgress.mappingsFound', {
                    count: progress.depotMappingsFound
                  })}
                </p>
              )}
          </div>

          {/* Progress Bar */}
          <ProgressBar
            value={progressPercent}
            height="lg"
            label={t('aria.progressLabel')}
            caption={
              <p className="text-sm text-themed-secondary text-center mt-2">
                {Math.round(progressPercent)}%
                {isInitializing() && ` - ${t('initialization.picsProgress.preparing')}`}
              </p>
            }
          />

          {/* Info */}
          <p className="text-xs text-themed-muted text-center">
            {t('initialization.picsProgress.timeEstimate')}
          </p>
        </div>
      )}

      {/* Action Buttons */}
      <div className="pt-2 space-y-3">
        {hasEnded && (
          <Button
            variant="filled"
            color="primary"
            onClick={handleRetry}
            loading={retrying}
            fullWidth
          >
            {t('common.retry')}
          </Button>
        )}
        {isComplete ? (
          <Button variant="filled" color="secondary" onClick={onComplete} fullWidth>
            {t('initialization.picsProgress.continue')}
          </Button>
        ) : onCancel ? (
          <>
            <Button
              variant="filled"
              color="stop"
              onClick={handleCancel}
              loading={cancelInFlight}
              fullWidth
            >
              {t('initialization.picsProgress.cancelUseGithub')}
            </Button>
            {cancelFailure && (
              <p
                key={cancelFailure.attempt}
                className="text-sm text-themed-error text-center"
                role="alert"
              >
                {cancelFailure.text}
              </p>
            )}
          </>
        ) : null}
      </div>
    </div>
  );
};
