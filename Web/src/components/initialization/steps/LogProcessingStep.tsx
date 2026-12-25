import React, { useState, useEffect } from 'react';
import {
  FileText,
  CheckCircle,
  FolderOpen,
  ChevronDown,
  ChevronUp,
  PlayCircle,
  XCircle
} from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';
import { ProgressBar } from '@components/ui/ProgressBar';
import { Tooltip } from '@components/ui/Tooltip';
import Badge from '@components/ui/Badge';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type {
  ProcessingProgressEvent,
  LogProcessingCompleteEvent
} from '@contexts/SignalRContext/types';
import ApiService from '@services/api.service';
import { ApiError } from '@services/apiError';
import { useConfig } from '@contexts/useConfig';
import { useSelectionSet } from '@hooks/useSelectionSet';
import { getChangeErrorMessage, getErrorMessage, isUnansweredError } from '@utils/error';
import { formatCount } from '@utils/formatters';
import { rowToggleHandlers } from '@utils/rowToggle';
import { datasourceFailureValues, translateRecoveryStage } from '@utils/stageKeyMessage';
import { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } from '@utils/statusVariant';

interface LogProcessingStepProps {
  onComplete: () => void;
  onSkip: () => void;
  onProcessingStateChange?: (isProcessing: boolean) => void;
}

interface ProcessingProgress {
  isProcessing: boolean;
  progress: number;
  status: string;
  linesProcessed?: number;
  totalLines?: number;
  entriesProcessed?: number;
  mbProcessed?: number;
  mbTotal?: number;
}

// A run that the user stopped on purpose is neither a failure nor a success, so the shared banner
// carries a tone instead of the message being pushed through the error channel.
interface StepNotice {
  tone: 'error' | 'info';
  message: string;
}

export const LogProcessingStep: React.FC<LogProcessingStepProps> = ({
  onComplete,
  onSkip,
  onProcessingStateChange
}) => {
  const { t } = useTranslation();
  const signalR = useSignalR();
  const { config } = useConfig();
  const [processing, setProcessing] = useState(false);
  const [progress, setProgress] = useState<ProcessingProgress | null>(null);
  const [complete, setComplete] = useState(false);
  const [notice, setNotice] = useState<StepNotice | null>(null);
  const [formatWarning, setFormatWarning] = useState(false);

  // Multi-datasource state
  const { selected: expandedDatasources, toggle: toggleExpanded } = useSelectionSet<string>();
  const [actionLoading, setActionLoading] = useState<string | null>(null);
  const [activeOperationId, setActiveOperationId] = useState<string | null>(null);
  const [lastEventAt, setLastEventAt] = useState<number>(Date.now());
  const [isCanceling, setIsCanceling] = useState(false);
  const [forceStopConfirmOpen, setForceStopConfirmOpen] = useState<boolean>(false);
  const completionHandledRef = React.useRef(false);
  const sessionStartedRef = React.useRef(false);
  const activeOperationIdRef = React.useRef<string | null>(null);
  const processingRef = React.useRef(false);
  // Set once the pass is ending (a force stop was sent, or the processor is idle while the run still saves its
  // outcome): the tracker drops a finished run 10 s after it ends, so the watchdog then reads it at its next tick.
  const endingPendingRef = React.useRef(false);

  useEffect(() => {
    activeOperationIdRef.current = activeOperationId;
  }, [activeOperationId]);

  useEffect(() => {
    processingRef.current = processing;
  }, [processing]);

  useEffect(() => {
    onProcessingStateChange?.(processing);
  }, [processing, onProcessingStateChange]);

  useEffect(() => {
    const handleLogProcessingStarted = (started: { operationId?: string }) => {
      if (!sessionStartedRef.current && !processingRef.current) {
        return;
      }
      // Only a step with no pass of its own takes a pass from this event; once it has one, another tab's pass that
      // starts later is not this step's, and a pass that handed off is followed by its run's next id.
      if (started.operationId && !activeOperationIdRef.current) {
        setActiveOperationId(started.operationId);
      }
      sessionStartedRef.current = true;
      completionHandledRef.current = false;
      setLastEventAt(Date.now());
    };

    const handleProcessingProgress = (progress: ProcessingProgressEvent) => {
      const currentOperationId = activeOperationIdRef.current;
      if (currentOperationId && progress.operationId !== currentOperationId) {
        return;
      }

      if (!currentOperationId && !sessionStartedRef.current) {
        return;
      }

      if (progress.operationId) {
        setActiveOperationId(progress.operationId);
        sessionStartedRef.current = true;
      }
      setLastEventAt(Date.now());
      const currentProgress = progress.percentComplete || 0;
      const status = progress.status || 'processing';

      if (status.toLowerCase() === 'completed') {
        if (completionHandledRef.current) return;
        completionHandledRef.current = true;
        setNotice(null);
        setProgress({
          isProcessing: false,
          progress: 100,
          status: 'completed',
          entriesProcessed: progress.entriesSaved,
          linesProcessed: progress.linesParsed || progress.totalLines,
          totalLines: progress.totalLines,
          mbProcessed: progress.mbTotal,
          mbTotal: progress.mbTotal
        });
        setComplete(true);
        setProcessing(false);
        return;
      }

      setProgress({
        isProcessing: true,
        progress: Math.min(99.9, currentProgress),
        status: status,
        mbProcessed: progress.mbProcessed,
        mbTotal: progress.mbTotal,
        entriesProcessed: progress.entriesSaved,
        totalLines: progress.totalLines,
        linesProcessed: progress.linesParsed
      });
    };

    const handleLogProcessingComplete = (data: LogProcessingCompleteEvent) => {
      const currentOperationId = activeOperationIdRef.current;
      if (currentOperationId && data.operationId !== currentOperationId) {
        return;
      }
      if (!currentOperationId && !sessionStartedRef.current) {
        return;
      }
      if (completionHandledRef.current) {
        return;
      }
      completionHandledRef.current = true;
      setLastEventAt(Date.now());

      if (data.canceled) {
        setNotice({
          tone: 'info',
          // A cancel carries no reason, so the notice uses the step's own key.
          message: t('initialization.logProcessing.canceled')
        });
        setProgress({
          isProcessing: false,
          progress: 0,
          status: 'canceled'
        });
        setComplete(false);
        setProcessing(false);
        return;
      }

      // Check if processing failed
      if (!data.success) {
        setNotice({
          tone: 'error',
          // The server sends the reason as a key with the values its text names; a message with no key
          // reads as the step's own failure line, as the card and the reloaded step do.
          message: translateRecoveryStage(
            data.message,
            { ...datasourceFailureValues(data.datasource), ...data.context },
            'initialization.logProcessing.failedToProcess'
          )
        });
        setProgress({
          isProcessing: false,
          progress: 0,
          status: 'error'
        });
        setComplete(false);
        setProcessing(false);
        return;
      }

      // Success case
      setNotice(null);
      setProgress({
        isProcessing: false,
        progress: 100,
        status: 'completed',
        entriesProcessed: data.entriesProcessed,
        linesProcessed: data.linesProcessed,
        totalLines: data.linesProcessed
      });
      setComplete(true);
      setProcessing(false);
    };

    // Register SignalR handlers BEFORE checking status to prevent race condition.
    // If handlers were registered in a separate effect, a LogProcessingComplete event
    // could fire between the status check (which sees isProcessing: true) and handler
    // registration, causing the event to be lost and the UI to be stuck forever.
    signalR.on('LogProcessingStarted', handleLogProcessingStarted);
    signalR.on('LogProcessingProgress', handleProcessingProgress);
    signalR.on('LogProcessingComplete', handleLogProcessingComplete);

    const checkActiveProcessing = async () => {
      try {
        const status = await ApiService.getProcessingStatus();
        // A status with no pass id is a log position reset holding the processor, not a pass this step can follow.
        if (status.isProcessing && status.operationId) {
          completionHandledRef.current = false;
          sessionStartedRef.current = true;
          setActiveOperationId(status.operationId);
          setLastEventAt(Date.now());
          setProcessing(true);
          setProgress({
            ...status,
            progress: status.progress ?? 0,
            status: status.status ?? 'processing'
          });
        } else if (status.status?.toLowerCase() === 'completed' && sessionStartedRef.current) {
          // Processing already finished before component mounted
          setProgress({
            isProcessing: false,
            progress: 100,
            status: 'completed',
            entriesProcessed: status.entriesProcessed,
            linesProcessed: status.linesProcessed,
            totalLines: status.totalLines
          });
          setComplete(true);
          setProcessing(false);
        }
      } catch (error) {
        // Background mount check - SignalR events still drive the real processing state.
        console.error('[LogProcessing] Failed to check processing status:', getErrorMessage(error));
      }
    };
    checkActiveProcessing();

    return () => {
      signalR.off('LogProcessingProgress', handleProcessingProgress);
      signalR.off('LogProcessingComplete', handleLogProcessingComplete);
      signalR.off('LogProcessingStarted', handleLogProcessingStarted);
    };
  }, [signalR, t]);

  useEffect(() => {
    if (!processing) return;

    const watchdog = setInterval(async () => {
      if (Date.now() - lastEventAt < (endingPendingRef.current ? 4000 : 30000)) {
        return;
      }

      // A tick belongs to the pass that was current when it fired. A pass whose completion was shown, or that a new pass
      // replaced while this tick's reads were out, is left alone.
      const pass = activeOperationIdRef.current;
      // A Process click's start can wait on another job's log step; until it answers there is no pass to read.
      if (pass === null && actionLoading !== null) return;
      const stale = () => activeOperationIdRef.current !== pass || completionHandledRef.current;

      try {
        const status = await ApiService.getProcessingStatus();
        if (stale()) return;
        // Another tab's pass names itself in the processing status; this step still reads only the pass it started.
        const otherPass =
          pass !== null && Boolean(status.operationId) && status.operationId !== pass;
        if (!status.isProcessing || otherPass) {
          // Once no pass runs the processing status only says idle, so the pass's own run says how it ended.
          // The server keeps a reaped run's ending readable for 5 minutes; after a longer sleep or disconnect
          // status comes back null and the step reports an unknown outcome instead of dropping silently to idle.
          const run = pass ? await ApiService.getTrackedOperation(pass) : null;
          if (stale()) return;
          if (run?.nextOperationId) {
            // A waiting pass handed its work to the run that took over. The quiet is counted as 26 seconds, so the next
            // 5 second tick reads that run once, and a run still processing then goes back to the 30 second wait.
            setActiveOperationId(run.nextOperationId);
            endingPendingRef.current = false;
            setLastEventAt(Date.now() - 26000);
            return;
          }
          if (
            run?.status === 'running' ||
            run?.status === 'canceling' ||
            run?.status === 'queued'
          ) {
            // The pass is still saving its outcome; its run is read again at the next tick.
            endingPendingRef.current = true;
            setLastEventAt(Date.now());
            return;
          }
          setProcessing(false);
          if (run?.status === 'completed') {
            setNotice(null);
            setComplete(true);
            setProgress({
              isProcessing: false,
              progress: 100,
              status: 'completed'
            });
          } else if (run?.status === 'canceled') {
            setNotice({ tone: 'info', message: t('initialization.logProcessing.canceled') });
          } else if (run?.status === 'failed') {
            setNotice({
              tone: 'error',
              message: translateRecoveryStage(
                run.error,
                { ...datasourceFailureValues(run.failedDatasource), ...run.context },
                'initialization.logProcessing.failedToProcess'
              )
            });
          } else if (run?.status === 'skipped') {
            // The queue could not start this pass; the person can start it again.
            setNotice({
              tone: 'info',
              message: t('initialization.logProcessing.failedToProcessDatasource')
            });
          } else {
            setNotice({
              tone: 'info',
              message: t('initialization.logProcessing.outcomeUnknown')
            });
          }
        } else {
          setLastEventAt(Date.now());
          if (status.operationId && !pass) {
            setActiveOperationId(status.operationId);
          }
        }
      } catch (err) {
        // A read refused because the session ended gets the same answer on every later tick.
        if (err instanceof ApiError && (err.status === 401 || err.status === 403)) {
          clearInterval(watchdog);
          return;
        }
        // Background watchdog poll - retries on the next 5s tick, no user-visible action to take.
        console.error('[LogProcessing] Watchdog poll failed:', getErrorMessage(err));
      }
    }, 5000);

    return () => clearInterval(watchdog);
  }, [processing, lastEventAt, actionLoading, t]);

  // When a run finishes having imported nothing, the log format may not be recognized.
  // Surface a hint only if the datasource diagnostics confirm unrecognized/misplaced lines.
  useEffect(() => {
    if (!complete) {
      setFormatWarning(false);
      return;
    }
    if ((progress?.entriesProcessed ?? 0) > 0) {
      setFormatWarning(false);
      return;
    }

    let canceled = false;
    (async () => {
      try {
        const positions = await ApiService.getLogPositions();
        if (canceled) return;
        const hasWarning = positions.some(
          (p) => (p.unparsedLines ?? 0) > 0 || (p.hintlessHttpDetailedLines ?? 0) > 0
        );
        setFormatWarning(hasWarning);
      } catch {
        // Background check only; without a positive signal the hint stays hidden.
      }
    })();

    return () => {
      canceled = true;
    };
  }, [complete, progress?.entriesProcessed]);

  // Always reset to beginning (position 0) and process all logs
  const handleProcessAll = async () => {
    if (processing) return;

    setProcessing(true);
    setComplete(false);
    setProgress(null);
    setForceStopConfirmOpen(false);
    setActionLoading('all');
    completionHandledRef.current = false;
    endingPendingRef.current = false;
    sessionStartedRef.current = true;
    setActiveOperationId(null);
    setLastEventAt(Date.now());

    try {
      // Always start from the beginning for initialization
      await ApiService.resetLogPosition('top');
      // The start answer names the pass, so a pass whose events are lost is still read by its own id.
      const started = await ApiService.processAllLogs();
      // The last outcome stays until this start answers. A notice the new pass's own events wrote
      // before the answer is newer, so it stays.
      setNotice((current) => (current === notice ? null : current));
      const operationId =
        started.operationId ?? (await ApiService.getProcessingStatus()).operationId;
      if (operationId) {
        setActiveOperationId(operationId);
      }
    } catch (err: unknown) {
      setNotice({
        tone: 'error',
        message: getChangeErrorMessage(err)
      });
      setProcessing(false);
    } finally {
      setActionLoading(null);
    }
  };

  // Always reset to beginning (position 0) and process single datasource
  const handleProcessDatasource = async (datasourceName: string) => {
    if (processing) return;

    setProcessing(true);
    setComplete(false);
    setProgress(null);
    setForceStopConfirmOpen(false);
    setActionLoading(datasourceName);
    completionHandledRef.current = false;
    endingPendingRef.current = false;
    sessionStartedRef.current = true;
    setActiveOperationId(null);
    setLastEventAt(Date.now());

    try {
      // Always start from the beginning for initialization
      await ApiService.resetDatasourceLogPosition(datasourceName, 'top');
      // The start answer names the pass, so a pass whose events are lost is still read by its own id.
      const started = await ApiService.processDatasourceLogs(datasourceName);
      // The last outcome stays until this start answers, as in Process all.
      setNotice((current) => (current === notice ? null : current));
      const operationId =
        started.operationId ?? (await ApiService.getProcessingStatus()).operationId;
      if (operationId) {
        setActiveOperationId(operationId);
      }
    } catch (err: unknown) {
      setNotice({
        tone: 'error',
        message: getChangeErrorMessage(err)
      });
      setProcessing(false);
    } finally {
      setActionLoading(null);
    }
  };

  const handleCancelProcessing = async () => {
    try {
      setIsCanceling(true);

      // The run may have been started moments ago, before any status poll or SignalR event
      // supplied its id, so fall back to a fresh status read rather than leaving the button inert.
      let operationId = activeOperationIdRef.current;
      if (!operationId) {
        const status = await ApiService.getProcessingStatus();
        operationId = status.operationId ?? null;
        if (operationId) {
          setActiveOperationId(operationId);
        }
      }

      if (!operationId) {
        setNotice({
          tone: 'error',
          message: t('initialization.logProcessing.cancelFailed')
        });
        return;
      }

      // The completion event that follows a force stop says how the pass ended, and the watchdog below ends the step if
      // that event is lost, so the step keeps its running view until one of them does.
      try {
        await ApiService.forceKillOperation(operationId);
      } catch (err: unknown) {
        const status = err instanceof ApiError ? err.status : null;
        // A 404: the run already ended and was dropped. The watchdog reads how the step ends.
        if (status !== 404) {
          // The server answered with a refusal, even when its body names no reason.
          const answered = status !== null && ![502, 503, 504].includes(status);
          if (answered || !isUnansweredError(err)) throw err;
          // The stop may be under way or may never have arrived, so Cancel can be pressed again.
          setNotice({ tone: 'error', message: t('common.errors.changeNoAnswer') });
        }
      }
      endingPendingRef.current = true;
      setLastEventAt(Date.now());
    } catch (err: unknown) {
      setNotice({
        tone: 'error',
        message: getErrorMessage(err)
      });
    } finally {
      setIsCanceling(false);
    }
  };

  const datasources = config.dataSources;

  const hasMultiple = datasources.length > 1;
  const progressPercent = progress?.progress || 0;
  const headerSurface =
    STATUS_SURFACE_CLASSES[
      complete
        ? VARIANT_BY_STATUS.completed
        : processing
          ? VARIANT_BY_STATUS.running
          : VARIANT_BY_STATUS.queued
    ];
  const noticeSurface = notice
    ? STATUS_SURFACE_CLASSES[
        notice.tone === 'error' ? VARIANT_BY_STATUS.failed : VARIANT_BY_STATUS.running
      ]
    : null;

  return (
    <div className="space-y-5">
      {/* Header */}
      <div className="flex flex-col items-center text-center">
        <div
          className={`w-16 h-16 rounded-full flex items-center justify-center mb-4 ${headerSurface.bg}`}
        >
          {complete ? (
            <CheckCircle className={`w-8 h-8 ${headerSurface.icon}`} />
          ) : processing ? (
            <LoadingSpinner inline size="xl" className={headerSurface.icon} />
          ) : (
            <FileText className={`w-8 h-8 ${headerSurface.icon}`} />
          )}
        </div>
        <h3 className="text-xl font-semibold text-themed-primary mb-1">
          {complete
            ? t('initialization.logProcessing.titleComplete')
            : t('initialization.logProcessing.title')}
        </h3>
        <p className="text-sm text-themed-secondary max-w-md">
          {hasMultiple
            ? t('initialization.logProcessing.subtitleMultiple', { count: datasources.length })
            : complete
              ? t('initialization.logProcessing.subtitleComplete')
              : t('initialization.logProcessing.subtitle')}
        </p>
      </div>

      {/* Progress Display (when processing) */}
      {processing && progress && !complete && (
        <div className="space-y-4">
          <ProgressBar
            value={progressPercent}
            height="lg"
            duration={500}
            label={t('aria.progressLabel')}
            caption={
              <p className="text-sm text-themed-secondary text-center mt-2">
                {t('initialization.logProcessing.percentComplete', {
                  percent: progressPercent.toFixed(1)
                })}
              </p>
            }
          />

          <div className="grid grid-cols-2 gap-3 p-4 rounded-lg bg-themed-tertiary">
            <div>
              <p className="text-xs text-themed-muted">
                {t('initialization.logProcessing.status')}
              </p>
              <p className="text-sm font-medium text-themed-primary">{progress.status}</p>
            </div>
            {progress.linesProcessed !== undefined && (
              <div>
                <p className="text-xs text-themed-muted">
                  {t('initialization.logProcessing.lines')}
                </p>
                <p className="text-sm font-medium text-themed-primary">
                  {formatCount(progress.linesProcessed)}
                </p>
              </div>
            )}
            {progress.entriesProcessed !== undefined && (
              <div>
                <p className="text-xs text-themed-muted">
                  {t('initialization.logProcessing.entries')}
                </p>
                <p className="text-sm font-medium text-themed-primary">
                  {formatCount(progress.entriesProcessed)}
                </p>
              </div>
            )}
            {progress.mbProcessed !== undefined && progress.mbTotal !== undefined && (
              <div>
                <p className="text-xs text-themed-muted">
                  {t('initialization.logProcessing.data')}
                </p>
                <p className="text-sm font-medium text-themed-primary">
                  {t('initialization.logProcessing.dataMbProgress', {
                    processed: progress.mbProcessed.toFixed(1),
                    total: progress.mbTotal.toFixed(1)
                  })}
                </p>
              </div>
            )}
          </div>
        </div>
      )}

      {/* Datasource list: while nothing runs. With several datasources it stays after an import, so
          the next one can be started. */}
      {!processing && (!complete || hasMultiple) && (
        <>
          {/* Info text */}
          {!complete && (
            <div className="p-4 rounded-lg bg-themed-tertiary">
              <p className="text-sm text-themed-secondary mb-2">
                {t('initialization.logProcessing.description')}
              </p>
              <p className="text-sm text-themed-muted">
                {t('initialization.logProcessing.canSkip')}
              </p>
            </div>
          )}

          {/* Process All button */}
          <Button
            variant="filled"
            color="run"
            leftSection={<PlayCircle className="w-4 h-4" />}
            onClick={handleProcessAll}
            disabled={(actionLoading !== null && actionLoading !== 'all') || processing}
            loading={actionLoading === 'all'}
            fullWidth
          >
            {t('initialization.logProcessing.processAllLogs')}
          </Button>

          {/* Datasource list */}
          <div className="space-y-2">
            {datasources.map((ds) => {
              const isExpanded = expandedDatasources.has(ds.name);

              return (
                <div
                  key={ds.name}
                  className={`rounded-lg border ${
                    ds.enabled
                      ? 'bg-themed-secondary border-themed-primary'
                      : 'bg-themed-secondary border-themed-secondary opacity-60'
                  }`}
                >
                  {/* Header - clickable to expand */}
                  <div
                    className="p-3 rounded-lg cursor-pointer focus-ring--inset"
                    aria-expanded={isExpanded}
                    {...rowToggleHandlers(() => toggleExpanded(ds.name))}
                  >
                    <div className="flex items-center justify-between">
                      <div className="flex items-center gap-2">
                        <span className="font-semibold text-themed-primary">{ds.name}</span>
                        {!ds.enabled && (
                          <Badge variant="neutral">
                            {t('initialization.logProcessing.disabled')}
                          </Badge>
                        )}
                      </div>
                      {isExpanded ? (
                        <ChevronUp className="w-4 h-4 text-themed-muted" />
                      ) : (
                        <ChevronDown className="w-4 h-4 text-themed-muted" />
                      )}
                    </div>
                    <div className="flex flex-wrap gap-x-3 gap-y-1 mt-1 text-xs">
                      <Tooltip
                        content={
                          ds.cacheWritable
                            ? t('initialization.logProcessing.cacheWritable')
                            : ds.cacheDiskFull
                              ? t('errors.cache.diskFull')
                              : t('initialization.logProcessing.cacheReadOnly')
                        }
                        position="top"
                      >
                        <span className="flex items-start gap-1">
                          {ds.cacheWritable ? (
                            <CheckCircle className="w-3.5 h-3.5 text-themed-success flex-shrink-0" />
                          ) : (
                            <XCircle className="w-3.5 h-3.5 icon-warning flex-shrink-0" />
                          )}
                          <span className="text-themed-muted">
                            {t('initialization.logProcessing.cache')}
                          </span>
                          <span className="text-themed-secondary">
                            {ds.cacheWritable
                              ? t('initialization.permissionsCheck.writable')
                              : ds.cacheDiskFull
                                ? t('errors.cache.diskFull')
                                : t('initialization.permissionsCheck.readOnly')}
                          </span>
                        </span>
                      </Tooltip>
                      <Tooltip
                        content={
                          ds.logsWritable
                            ? t('initialization.logProcessing.logsWritable')
                            : ds.logsDiskFull
                              ? t('errors.cache.diskFull')
                              : t('initialization.logProcessing.logsReadOnly')
                        }
                        position="top"
                      >
                        <span className="flex items-start gap-1">
                          {ds.logsWritable ? (
                            <CheckCircle className="w-3.5 h-3.5 text-themed-success flex-shrink-0" />
                          ) : (
                            <XCircle className="w-3.5 h-3.5 icon-warning flex-shrink-0" />
                          )}
                          <span className="text-themed-muted">
                            {t('initialization.logProcessing.logs')}
                          </span>
                          <span className="text-themed-secondary">
                            {ds.logsWritable
                              ? t('initialization.permissionsCheck.writable')
                              : ds.logsDiskFull
                                ? t('errors.cache.diskFull')
                                : t('initialization.permissionsCheck.readOnly')}
                          </span>
                        </span>
                      </Tooltip>
                    </div>
                  </div>

                  {/* Expanded details */}
                  <CollapsibleRegion open={isExpanded} contentClassName="px-3 pb-3">
                    <div className="py-2 space-y-1">
                      <div className="flex items-center gap-2 text-xs">
                        <FolderOpen className="w-3.5 h-3.5 text-themed-muted flex-shrink-0" />
                        <span className="text-themed-muted">
                          {t('initialization.logProcessing.cache')}
                        </span>
                        <code className="bg-themed-tertiary px-1.5 py-0.5 rounded text-themed-secondary truncate">
                          {ds.cachePath}
                        </code>
                      </div>
                      <div className="flex items-center gap-2 text-xs">
                        <FileText className="w-3.5 h-3.5 text-themed-muted flex-shrink-0" />
                        <span className="text-themed-muted">
                          {t('initialization.logProcessing.logs')}
                        </span>
                        <code className="bg-themed-tertiary px-1.5 py-0.5 rounded text-themed-secondary truncate">
                          {ds.logsPath}
                        </code>
                      </div>
                    </div>

                    {/* Process single datasource */}
                    <div className="pt-2">
                      <Button
                        variant="filled"
                        color="run"
                        size="sm"
                        leftSection={<PlayCircle className="w-3.5 h-3.5" />}
                        onClick={(e) => {
                          e.stopPropagation();
                          handleProcessDatasource(ds.name);
                        }}
                        disabled={!ds.enabled}
                        aria-disabled={actionLoading !== null || processing}
                        loading={actionLoading === ds.name}
                        fullWidth
                      >
                        {t('initialization.logProcessing.processThisDatasource')}
                      </Button>
                    </div>
                  </CollapsibleRegion>
                </div>
              );
            })}
          </div>
        </>
      )}

      {/* Success */}
      {complete && (
        <div className="p-4 rounded-lg text-center bg-themed-success">
          <p className="text-sm text-themed-success">
            {t('initialization.logProcessing.complete')}
          </p>
        </div>
      )}

      {complete && formatWarning && (
        <p className="text-sm text-themed-muted text-center">
          {t('initialization.logProcessing.formatHint')}
        </p>
      )}

      {/* Outcome banner - carries failures and deliberate cancellations */}
      {notice && noticeSurface && (
        <div className={`p-3 rounded-lg ${noticeSurface.bg}`}>
          <p className={`text-sm ${noticeSurface.text}`}>{notice.message}</p>
        </div>
      )}

      {/* Action Buttons */}
      <div className="pt-2">
        {!processing && !complete && (
          <Button variant="default" onClick={onSkip} fullWidth>
            {t('initialization.logProcessing.skipForNow')}
          </Button>
        )}

        {complete && (
          <Button variant="filled" color="secondary" onClick={onComplete} fullWidth>
            {t('initialization.logProcessing.continue')}
          </Button>
        )}
        {processing && !complete && (
          <Button
            variant="filled"
            color="stop"
            onClick={() => setForceStopConfirmOpen(true)}
            loading={isCanceling}
            fullWidth
          >
            {t('initialization.logProcessing.cancel')}
          </Button>
        )}
      </div>
      {/* This stop force-kills the run, so it asks first, as a notification card's force stop does.
          A run that ends on its own closes the dialog, and the next run starts with it closed. Its
          buttons stay pressable through the close animation, so Confirm checks the run again. */}
      <ConfirmationModal
        opened={forceStopConfirmOpen && processing && !complete}
        onClose={() => setForceStopConfirmOpen(false)}
        onConfirm={() => {
          setForceStopConfirmOpen(false);
          if (!processing || complete) return;
          void handleCancelProcessing();
        }}
        title={t('common.notifications.forceStopConfirm.title')}
        confirmLabel={t('common.notifications.forceStop')}
      >
        <p className="text-sm text-themed-secondary">
          {t('common.notifications.forceStopConfirm.message')}
        </p>
      </ConfirmationModal>
    </div>
  );
};
