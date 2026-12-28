// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useEffect, useState, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Cloud, Database, CheckCircle } from 'lucide-react';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { ProgressBar } from '@components/ui/ProgressBar';
import { StepHeader } from '@components/initialization/StepHeader';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import type {
  DepotMappingStartedEvent,
  DepotMappingProgressEvent,
  DepotMappingCompleteEvent
} from '@contexts/SignalRContext/types';
import ApiService from '@services/api.service';
import { ApiError, type OperationConflictBody } from '@services/apiError';
import { getChangeErrorMessage, getErrorMessage, isAbortError } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';
import { formatCount, formatPercent } from '@utils/formatters';
import { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } from '@utils/statusVariant';
import type { PicsStatus } from '@/types';

interface DepotInitStepProps {
  picsData: PicsStatus | null;
  usingSteamAuth?: boolean;
  hideOptions?: boolean;
  onGenerateOwn: () => void;
  onContinue: () => void;
  onBackToSteamAuth?: () => void;
  onComplete: () => void;
}

export const DepotInitStep: React.FC<DepotInitStepProps> = ({
  picsData,
  usingSteamAuth = false,
  hideOptions = false,
  onGenerateOwn,
  onContinue,
  onBackToSteamAuth,
  onComplete
}) => {
  const { t } = useTranslation();
  const signalR = useSignalR();
  const [initializing, setInitializing] = useState(false);
  const [selectedMethod, setSelectedMethod] = useState<'cloud' | 'generate' | 'continue' | null>(
    null
  );
  const [downloadStatus, setDownloadStatus] = useState<string | null>(null);
  const [error, setError] = useState<FailureAttempt | null>(null);
  const [progress, setProgress] = useState(0);
  // The depot endpoints answer 409 when something else is already running. The pre-checks above each
  // call cover the common case, but a run started between the check and the request still lands here,
  // and without this the generic path prints the backend's untranslated English sentence on the
  // onboarding screen. A duplicate request is only one of the reasons: a global operation or a bulk
  // eviction blocks these endpoints too, so the reason travels on the response as a stage key and is
  // translated here rather than assumed. (App.tsx handles its own 409s by staying silent instead,
  // which is why this does not share a helper with it.)
  const describeError = (err: unknown) => {
    if (err instanceof ApiError && err.kind === 'conflict') {
      const conflict = err.cause as OperationConflictBody | undefined;
      const duplicate = t('errors.conflict.duplicate');
      // apiError.ts:169 leaves `cause` unset for a 409 that names no stage key.
      return conflict?.stageKey ? t(conflict.stageKey, conflict.context ?? undefined) : duplicate;
    }
    return getChangeErrorMessage(err);
  };

  const selectedMethodRef = useRef<'cloud' | 'generate' | 'continue' | null>(null);
  // True while this tab's GitHub import request is open. That request answers with the import's
  // own outcome, so a reconnect check meanwhile must not report one from the stored mappings.
  const importRequestRef = useRef(false);
  // True once the open import's failed completion event has drawn its per-cause sentence.
  const importFailedRef = useRef(false);
  // The mount and reconnect status checks answer with what the server held when they left. An
  // import event that writes the step meanwhile is newer, so it moves this number and the older
  // answer is dropped.
  const statusRequestRef = useRef(0);
  const completeTimeoutRef = useRef<ReturnType<typeof setTimeout>>(undefined);
  const delayTimeoutRef = useRef<ReturnType<typeof setTimeout>>(undefined);

  useEffect(() => {
    selectedMethodRef.current = selectedMethod;
  }, [selectedMethod]);

  useEffect(() => {
    return () => {
      if (completeTimeoutRef.current) clearTimeout(completeTimeoutRef.current);
      if (delayTimeoutRef.current) clearTimeout(delayTimeoutRef.current);
    };
  }, []);

  const finishImport = useCallback(() => {
    setError(null);
    setDownloadStatus(t('initialization.depotInit.mappingsImportedSuccess'));
    setProgress(100);
    setInitializing(false);
    // A reconnect re-check can land inside the delay after a success event; one timer keeps
    // onComplete to a single call.
    if (completeTimeoutRef.current) clearTimeout(completeTimeoutRef.current);
    completeTimeoutRef.current = setTimeout(() => {
      setSelectedMethod(null);
      setDownloadStatus(null);
      onComplete();
    }, 1500);
  }, [onComplete, t]);

  const checkActiveOperation = useCallback(async () => {
    const request = ++statusRequestRef.current;
    try {
      const status: PicsStatus = await ApiService.getPicsStatus();
      if (request !== statusRequestRef.current) return;
      if (status.steamKit2?.isRebuildRunning) {
        setInitializing(true);
        setDownloadStatus(t('initialization.depotInit.operationInProgress'));
      } else if (selectedMethodRef.current === 'cloud' && !importRequestRef.current) {
        // The cloud import ended while the socket was down, so its completion event was lost.
        if ((status.database?.totalMappings ?? 0) > 0) {
          finishImport();
        } else {
          setError(failedAttempt(t('initialization.depotInit.failedToDownload')));
          setInitializing(false);
          setSelectedMethod(null);
          setDownloadStatus(null);
          setProgress(0);
        }
      } else if (selectedMethodRef.current === null && !completeTimeoutRef.current) {
        // The run this step was waiting for has ended. After a finished import the success text
        // stays until the step moves on.
        setInitializing(false);
        setDownloadStatus(null);
      }
    } catch (error) {
      // Background check only - if it fails the "operation in progress" banner just
      // doesn't show; SignalR events still drive the real state. Explicit silent background.
      console.error('[DepotInit] Failed to check status:', getErrorMessage(error));
    }
  }, [finishImport, t]);

  useReconnectRefetch(signalR.isConnected, checkActiveOperation);

  // A canceled scan keeps the depot lock for a moment after its last event, so a wait for a run
  // that is not this window's ends on a status read. The next read is armed once the last one
  // answered, because a newer read drops an older answer.
  useEffect(() => {
    if (!initializing || selectedMethod !== null) return;
    let ended = false;
    let timer: ReturnType<typeof setTimeout>;
    const readAgain = () => {
      timer = setTimeout(async () => {
        await checkActiveOperation();
        if (!ended) readAgain();
      }, 2000);
    };
    readAgain();
    return () => {
      ended = true;
      clearTimeout(timer);
    };
  }, [initializing, selectedMethod, checkActiveOperation]);

  useEffect(() => {
    const handleDepotMappingStarted = (event: DepotMappingStartedEvent) => {
      if (event.scanMode === 'github') {
        statusRequestRef.current += 1;
        setInitializing(true);
        setSelectedMethod('cloud');
        setDownloadStatus(t(event.stageKey, event.context ?? undefined));
        setProgress(0);
      }
    };

    const handleDepotMappingProgress = (event: DepotMappingProgressEvent) => {
      if (selectedMethodRef.current === 'cloud') {
        statusRequestRef.current += 1;
        setProgress(event.percentComplete || 0);
        setDownloadStatus(t(event.stageKey, event.context ?? undefined));
      }
    };

    const handleDepotMappingComplete = (event: DepotMappingCompleteEvent) => {
      if (event.scanMode === 'github') {
        statusRequestRef.current += 1;
        if (event.success) {
          finishImport();
        } else {
          importFailedRef.current = true;
          setError(failedAttempt(t(event.stageKey, event.context ?? undefined)));
          setInitializing(false);
          setSelectedMethod(null);
          setDownloadStatus(null);
          setProgress(0);
        }
      }
    };

    // Register SignalR handlers BEFORE checking status to prevent race condition.
    // If handlers were registered in a separate effect, a DepotMappingComplete event
    // could fire between the status check (which sees isRebuildRunning: true) and handler
    // registration, causing the event to be lost and the UI to be stuck forever.
    signalR.on('DepotMappingStarted', handleDepotMappingStarted);
    signalR.on('DepotMappingProgress', handleDepotMappingProgress);
    signalR.on('DepotMappingComplete', handleDepotMappingComplete);

    checkActiveOperation();

    return () => {
      signalR.off('DepotMappingStarted', handleDepotMappingStarted);
      signalR.off('DepotMappingProgress', handleDepotMappingProgress);
      signalR.off('DepotMappingComplete', handleDepotMappingComplete);
    };
  }, [signalR, finishImport, checkActiveOperation, t]);

  useEffect(() => {
    if (hideOptions && !initializing && !selectedMethod && !error) {
      handleDownload();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [hideOptions]);

  const shouldShowContinueOption = () => {
    if (!picsData) return false;
    return picsData.jsonFile?.exists === true;
  };

  const handleDownload = async () => {
    setInitializing(true);
    setSelectedMethod('cloud');
    setProgress(0);
    setDownloadStatus(t('initialization.depotInit.startingDownload'));

    importRequestRef.current = true;
    importFailedRef.current = false;
    try {
      await ApiService.downloadPrecreatedDepotData();
      // The request returns once the import has stored its mappings, so a completion event lost
      // while the socket was down still ends the step.
      finishImport();
    } catch (err: unknown) {
      // A status read sent before this answer is older than it.
      statusRequestRef.current += 1;
      // Don't show error for user-initiated cancellation
      if (!isAbortError(err)) {
        // The server sends the failed completion event before it answers the request, so the
        // event's per-cause sentence is already shown and the request's generic text must not
        // replace it.
        if (!importFailedRef.current) setError(failedAttempt(describeError(err)));
      }
      setInitializing(false);
      setSelectedMethod(null);
      setDownloadStatus(null);
      setProgress(0);
    } finally {
      importRequestRef.current = false;
    }
  };

  const handleGenerate = async () => {
    setInitializing(true);
    setSelectedMethod('generate');

    try {
      const response = await ApiService.triggerSteamKitRebuild(false);
      if (response.requiresFullScan) {
        setError(failedAttempt(t('initialization.depotInit.unableToStart')));
        setInitializing(false);
        setSelectedMethod(null);
        setDownloadStatus(null);
        return;
      }
      if (!response.started) {
        // The conflict check ahead of this call already covers the common case; this is the
        // narrower race where a rebuild claimed the lock between that check and this request.
        setError(
          failedAttempt(
            response.rebuildInProgress
              ? t('initialization.depotInit.operationInProgress')
              : t('initialization.depotInit.failedToGenerate')
          )
        );
        setInitializing(false);
        setSelectedMethod(null);
        setDownloadStatus(null);
        return;
      }
      onGenerateOwn();
    } catch (err: unknown) {
      setError(failedAttempt(describeError(err)));
      setInitializing(false);
      setSelectedMethod(null);
      setDownloadStatus(null);
    }
  };

  const handleContinueUpdate = async () => {
    setInitializing(true);
    setSelectedMethod('continue');
    setDownloadStatus(t('initialization.depotInit.startingIncremental'));

    try {
      const response = await ApiService.triggerSteamKitRebuild(true);
      if (response.requiresFullScan) {
        setDownloadStatus(t('initialization.depotInit.changeGapLarge'));
        await new Promise<void>((resolve) => {
          delayTimeoutRef.current = setTimeout(resolve, 1000);
        });
        const fullScanResponse = await ApiService.triggerSteamKitRebuild(false);
        if (fullScanResponse.requiresFullScan) {
          setError(failedAttempt(t('initialization.depotInit.unableToStartScan')));
          setInitializing(false);
          setSelectedMethod(null);
          setDownloadStatus(null);
          return;
        }
        if (!fullScanResponse.started) {
          setError(
            failedAttempt(
              fullScanResponse.rebuildInProgress
                ? t('initialization.depotInit.operationInProgress')
                : t('initialization.depotInit.unableToStartScan')
            )
          );
          setInitializing(false);
          setSelectedMethod(null);
          setDownloadStatus(null);
          return;
        }
      } else if (!response.started) {
        // Same race as the full-scan branch above: something else claimed the rebuild lock
        // between the conflict check and this request.
        setError(
          failedAttempt(
            response.rebuildInProgress
              ? t('initialization.depotInit.operationInProgress')
              : t('initialization.depotInit.unableToStartScan')
          )
        );
        setInitializing(false);
        setSelectedMethod(null);
        setDownloadStatus(null);
        return;
      }
      onContinue();
    } catch (err: unknown) {
      setError(failedAttempt(describeError(err)));
      setInitializing(false);
      setSelectedMethod(null);
      setDownloadStatus(null);
    }
  };

  // GitHub-only mode - auto-download view
  if (hideOptions) {
    // A Retry keeps the error on screen until its answer, so the error alone does not say this.
    const downloadFailed = error !== null && !initializing;
    const headerSurface =
      STATUS_SURFACE_CLASSES[
        progress === 100
          ? VARIANT_BY_STATUS.completed
          : initializing
            ? VARIANT_BY_STATUS.running
            : VARIANT_BY_STATUS.queued
      ];

    return (
      <div className="space-y-5">
        {/* Header */}
        <div className="flex flex-col items-center text-center">
          <div
            className={`w-16 h-16 rounded-full flex items-center justify-center mb-4 ${headerSurface.bg}`}
          >
            {progress === 100 ? (
              <CheckCircle className={`w-8 h-8 ${headerSurface.icon}`} />
            ) : initializing ? (
              <LoadingSpinner inline size="xl" className={headerSurface.icon} />
            ) : (
              <Cloud className={`w-8 h-8 ${headerSurface.icon}`} />
            )}
          </div>
          <h3 className="text-xl font-semibold text-themed-primary mb-1">
            {progress === 100
              ? t('initialization.depotInit.downloadComplete')
              : initializing
                ? t('initialization.depotInit.downloadingMappings')
                : downloadFailed
                  ? t('initialization.depotInit.downloadFailed')
                  : t('initialization.depotInit.preparingDownload')}
          </h3>
          {!downloadFailed && (
            <p className="text-sm text-themed-secondary max-w-md">
              {progress === 100
                ? t('initialization.depotInit.downloadCompleteDesc')
                : t('initialization.depotInit.fetchingDesc')}
            </p>
          )}
        </div>

        {/* Progress */}
        {initializing && progress < 100 && (
          <div className="space-y-3">
            <div className="p-3 rounded-lg text-center bg-themed-tertiary">
              <p className="text-sm font-medium text-themed-primary">{downloadStatus}</p>
            </div>
            {progress > 0 && (
              <ProgressBar
                value={progress}
                height="lg"
                duration={500}
                label={t('aria.progressLabel')}
                caption={
                  <p className="text-sm text-themed-secondary text-center mt-2">
                    {formatPercent(progress, 1)}
                  </p>
                }
              />
            )}
          </div>
        )}

        {/* Success */}
        {progress === 100 && (
          <div className="p-4 rounded-lg text-center bg-themed-success">
            <p className="text-sm text-themed-success">{downloadStatus}</p>
          </div>
        )}

        {/* Error */}
        {error && (
          <Alert
            color="error"
            key={error.attempt}
            action={
              <Button
                type="button"
                size="sm"
                variant="default"
                onClick={handleDownload}
                loading={initializing && selectedMethod === 'cloud'}
                disabled={initializing && selectedMethod !== 'cloud'}
              >
                {t('common.retry')}
              </Button>
            }
          >
            {error.text}
          </Alert>
        )}
      </div>
    );
  }

  // Regular mode - show choice options
  return (
    <div className="space-y-5">
      <StepHeader
        icon={<Database className="w-7 h-7 icon-info" />}
        iconBackground="bg-themed-info"
        title={t('initialization.depotInit.title')}
        description={t('initialization.depotInit.subtitle')}
      />

      {/* Steam Auth Warning */}
      {usingSteamAuth && (
        <Alert
          color="warning"
          action={
            onBackToSteamAuth && (
              <Button
                variant="filled"
                color="secondary"
                size="sm"
                className="pointer-target-44"
                onClick={onBackToSteamAuth}
                disabled={initializing && selectedMethod !== null}
              >
                {t('initialization.depotInit.changeAuthMethod')}
              </Button>
            )
          }
        >
          <p>{t('initialization.depotInit.githubUnavailable')}</p>
        </Alert>
      )}

      {/* Status Display */}
      {downloadStatus &&
        (() => {
          const statusSurface =
            STATUS_SURFACE_CLASSES[
              progress === 100 ? VARIANT_BY_STATUS.completed : VARIANT_BY_STATUS.running
            ];
          return (
            <div className={`p-3 rounded-lg ${statusSurface.bg}`}>
              <div className="flex items-center gap-2 mb-2">
                {progress === 100 ? (
                  <CheckCircle className={`w-4 h-4 flex-shrink-0 ${statusSurface.icon}`} />
                ) : (
                  <LoadingSpinner inline size="sm" className={statusSurface.icon} />
                )}
                <p className={`text-sm font-medium ${statusSurface.text}`}>{downloadStatus}</p>
              </div>
              {progress > 0 && progress < 100 && (
                <ProgressBar value={progress} height="md" label={t('aria.progressLabel')} />
              )}
            </div>
          );
        })()}

      {/* Error */}
      {error && (
        <Alert color="error" key={error.attempt}>
          {error.text}
        </Alert>
      )}

      {/* PICS Status */}
      {picsData && (
        <div className="p-3 rounded-lg text-sm bg-themed-tertiary">
          <p className="text-themed-secondary">
            <strong className="text-themed-primary">
              {t('initialization.depotInit.currentStatus')}
            </strong>{' '}
            {picsData.jsonFile?.exists &&
              t('initialization.depotInit.jsonMappings', {
                count: picsData.jsonFile.totalMappings ?? 0,
                formattedCount: formatCount(picsData.jsonFile.totalMappings ?? 0)
              }) + ' '}
            {t('initialization.depotInit.dbMappings', {
              count: picsData.database?.totalMappings ?? 0,
              formattedCount: formatCount(picsData.database?.totalMappings ?? 0)
            })}
            {picsData.steamKit2?.isReady ? ' ' + t('initialization.depotInit.steamKitReady') : ''}
          </p>
          {picsData.jsonFile?.stageKey && (
            <p className="mt-1 text-themed-warning">{t(picsData.jsonFile.stageKey)}</p>
          )}
        </div>
      )}

      {/* Options Grid */}
      <div
        className={`grid grid-cols-1 gap-3 ${shouldShowContinueOption() ? 'md:grid-cols-3' : 'md:grid-cols-2'}`}
      >
        {/* Cloud Download */}
        <div
          className={`p-4 rounded-lg border-2 flex flex-col ${
            selectedMethod === 'cloud'
              ? 'bg-themed-primary-subtle border-[var(--theme-primary)]'
              : 'bg-themed-tertiary border-themed-primary'
          }`}
        >
          <div className="flex items-center gap-2 mb-2">
            <Cloud className="w-5 h-5 icon-info" />
            <h4 className="font-semibold text-themed-primary">
              {t('initialization.depotInit.precreated')}
            </h4>
          </div>
          <p className="text-xs text-themed-secondary mb-3 flex-grow">
            {t('initialization.depotInit.precreatedDesc')}
          </p>
          <Button
            variant="filled"
            color="run"
            size="sm"
            onClick={handleDownload}
            loading={initializing && selectedMethod === 'cloud'}
            disabled={(initializing && selectedMethod !== 'cloud') || usingSteamAuth}
            fullWidth
          >
            {usingSteamAuth
              ? t('initialization.depotInit.unavailable')
              : t('initialization.depotInit.download')}
          </Button>
        </div>

        {/* Generate Fresh */}
        <div
          className={`p-4 rounded-lg border-2 flex flex-col ${
            selectedMethod === 'generate'
              ? 'bg-themed-primary-subtle border-[var(--theme-primary)]'
              : 'bg-themed-tertiary border-themed-primary'
          }`}
        >
          <div className="flex items-center gap-2 mb-2">
            <Database className="w-5 h-5 icon-success" />
            <h4 className="font-semibold text-themed-primary">
              {t('initialization.depotInit.generateFresh')}
            </h4>
          </div>
          <p className="text-xs text-themed-secondary mb-3 flex-grow">
            {t('initialization.depotInit.generateDesc')}
          </p>
          <Button
            variant="filled"
            color="run"
            size="sm"
            onClick={handleGenerate}
            loading={initializing && selectedMethod === 'generate'}
            disabled={initializing && selectedMethod !== 'generate'}
            fullWidth
          >
            {t('initialization.depotInit.generate')}
          </Button>
        </div>

        {/* Continue Update */}
        {shouldShowContinueOption() && (
          <div
            className={`p-4 rounded-lg border-2 flex flex-col ${
              selectedMethod === 'continue'
                ? 'bg-themed-primary-subtle border-[var(--theme-primary)]'
                : 'bg-themed-tertiary border-themed-primary'
            }`}
          >
            <div className="flex items-center gap-2 mb-2">
              <Database className="w-5 h-5 icon-warning" />
              <h4 className="font-semibold text-themed-primary">
                {t('initialization.depotInit.continue')}
              </h4>
            </div>
            <p className="text-xs text-themed-secondary mb-3 flex-grow">
              {t('initialization.depotInit.continueDesc')}
            </p>
            <Button
              variant="filled"
              color="run"
              size="sm"
              onClick={handleContinueUpdate}
              loading={initializing && selectedMethod === 'continue'}
              disabled={initializing && selectedMethod !== 'continue'}
              fullWidth
            >
              {t('initialization.depotInit.update')}
            </Button>
          </div>
        )}
      </div>
    </div>
  );
};
