import React, { useState, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { Database, CheckCircle } from 'lucide-react';
import { Button } from '@components/ui/Button';
import { ProgressBar } from '@components/ui/ProgressBar';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { usePicsProgress } from '@contexts/usePicsProgress';
import ApiService from '@services/api.service';
import { getErrorMessage } from '@utils/error';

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
  const { progress } = usePicsProgress();
  const [isComplete, setIsComplete] = useState(false);
  // cancelInFlight tracks the local HTTP round-trip for cancelSteamKitRebuild().
  // This is intentionally separate from progress?.canceling (the server-ack state
  // propagated via usePicsProgress SignalR). The local flag covers the click→HTTP-response
  // window before the server has acknowledged the cancel; progress?.canceling covers
  // the server-ack→completion window. UniversalNotificationBar is NOT mounted during
  // onboarding, so this component owns its own cancel-button spinner lifecycle.
  const [cancelInFlight, setCancelInFlight] = useState(false);
  // The start time the progress held when Retry was pressed, and why that press started nothing.
  // Both belong to that failure only: the next run's Started event writes a new start time, which
  // ends the wait even when that run fails at once and its start and end land in the same update,
  // so no render ever sees it running.
  const [retry, setRetry] = useState<{
    startTime: string | undefined;
    error: string | null;
  } | null>(null);
  // Moves on every Retry, so a press that fails the same way again is read out.
  const [retryAttempt, setRetryAttempt] = useState(0);
  const completeTimerRef = React.useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => {
    return () => {
      if (completeTimerRef.current) {
        clearTimeout(completeTimerRef.current);
      }
    };
  }, []);

  const handleCancel = async () => {
    try {
      setCancelInFlight(true);
      await ApiService.cancelSteamKitRebuild();
      onCancel?.();
    } catch (error: unknown) {
      // UniversalNotificationBar is not mounted during onboarding (see class comment above), so
      // there is no notification surface to route this through - proceed optimistically like the
      // success path; the technical detail still goes to the console for diagnosis.
      console.error('Failed to cancel PICS rebuild:', getErrorMessage(error));
      onCancel?.();
    } finally {
      setCancelInFlight(false);
    }
  };

  // A failed crawl reports `failed` on its completion event and `error` on the progress poll. A
  // canceled one reports `canceled` on both, also when the cancel came from another window, and it
  // offers the same way back as a failed one.
  const isFailed =
    !!progress &&
    !progress.isProcessing &&
    (progress.status === 'failed' || progress.status === 'error');
  const isCanceled = !!progress && !progress.isProcessing && progress.status === 'canceled';
  const hasEnded = isFailed || isCanceled;
  const shownRetry = retry !== null && progress?.startTime === retry.startTime ? retry : null;
  const retrying = shownRetry !== null && shownRetry.error === null;

  const handleRetry = async () => {
    if (retrying) return;
    const startTime = progress?.startTime;
    setRetry({ startTime, error: null });
    setRetryAttempt((attempt) => attempt + 1);
    try {
      const response = await ApiService.triggerSteamKitRebuild(false);
      if (!response.started) {
        setRetry({
          startTime,
          error: response.rebuildInProgress
            ? t('initialization.depotInit.operationInProgress')
            : t('initialization.depotInit.failedToGenerate')
        });
      }
    } catch (error: unknown) {
      setRetry({ startTime, error: getErrorMessage(error) });
    }
  };

  useEffect(() => {
    const isProcessing = progress?.isProcessing || false;
    onProcessingStateChange?.(isProcessing);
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

  return (
    <div className="space-y-5">
      {/* Header */}
      <div className="flex flex-col items-center text-center">
        <div
          className={`w-16 h-16 rounded-full flex items-center justify-center mb-4 ${
            isComplete
              ? 'bg-themed-success'
              : hasEnded
                ? 'bg-themed-error'
                : 'bg-themed-primary-subtle'
          }`}
        >
          {isComplete ? (
            <CheckCircle className="w-8 h-8 icon-success" />
          ) : hasEnded ? (
            <Database className="w-8 h-8 icon-error" />
          ) : (
            <Database className="w-8 h-8 animate-pulse icon-primary" />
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
          <Button
            variant="filled"
            color="stop"
            onClick={handleCancel}
            disabled={cancelInFlight}
            fullWidth
          >
            {cancelInFlight && <LoadingSpinner inline size="sm" className="mr-2" />}
            {cancelInFlight
              ? t('initialization.picsProgress.canceling')
              : t('initialization.picsProgress.cancelUseGithub')}
          </Button>
        ) : null}
      </div>
    </div>
  );
};
