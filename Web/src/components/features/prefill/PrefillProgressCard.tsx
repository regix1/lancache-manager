import { useTranslation } from 'react-i18next';
import { useContext, useEffect, useId, useState } from 'react';
import { PrefillContext } from '@contexts/PrefillContext.types';
import { Card } from '../../ui/Card';
import { Button } from '../../ui/Button';
import { Tooltip } from '../../ui/Tooltip';
import { ChevronDown, Download } from 'lucide-react';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { formatBytes, formatSpeed, formatPercent, formatCount } from '@utils/formatters';
import { formatTimeRemaining, formatEtaShort } from './types';
import {
  getPrefillProgressStateKey,
  getPrefillRunReasonKey,
  isPrefillRunActive,
  type PrefillRun,
  type PrefillProgress
} from './hooks/prefillTypes';
import { Alert } from '../../ui/Alert';
import { CollapsibleRegion } from '../../ui/CollapsibleRegion';
import { ProgressBar } from '../../ui/ProgressBar';
import Badge from '@components/ui/Badge';
import { FormattedTimestamp } from '@components/common/FormattedDateTime';
import type { GameServiceId } from '@/types/gameService';

interface PrefillProgressCardProps {
  run?: PrefillRun;
  serviceId: GameServiceId;
  error?: string;
  disabled?: boolean;
  history?: boolean;
  progress: PrefillProgress;
  onCancel?: () => void;
  /** When true the Cancel button shows a disabled "Canceling..." state. */
  isCanceling?: boolean;
  /** Ends a run the server still shows reconnecting; shown in Cancel's place. */
  onEnd?: () => void;
  isEnding?: boolean;
}

export function PrefillProgressCard({
  progress,
  onCancel,
  isCanceling = false,
  onEnd,
  isEnding = false,
  run,
  serviceId,
  error,
  disabled = false,
  history = false
}: PrefillProgressCardProps) {
  const { t } = useTranslation();
  const [detailsOpen, setDetailsOpen] = useState(false);
  const detailsId = useId();
  const completionContext = useContext(PrefillContext);
  const recordRunCompletion = completionContext?.recordRunCompletion;
  useEffect(() => {
    if (run && !isPrefillRunActive(run)) recordRunCompletion?.(run);
  }, [run, recordRunCompletion]);

  const getStateLabel = () => t(getPrefillProgressStateKey(progress.state));

  const showAppInfo =
    progress.state === 'downloading' ||
    progress.state === 'app_completed' ||
    progress.state === 'already_cached';
  const isReconnecting = progress.state === 'reconnecting';

  // Per-app percent (the daemon reports current-app progress in percentComplete).
  const appPercent = Math.min(100, Math.max(0, progress.percentComplete));

  // ---- Two-tier "overall" progress (Game X of N + aggregate %) ----
  const expectedAppCount = progress.expectedAppCount ?? progress.totalApps ?? 0;
  const failedApps = progress.failedApps ?? 0;
  // PROCESSED (not "completed"): includes failed apps so the position count ("Game X of N") and the
  // monotonic overall bar advance past every app the job has finished with — success OR failure.
  const processedApps = (progress.updatedApps ?? 0) + (progress.alreadyUpToDate ?? 0) + failedApps;
  const showOverall = expectedAppCount > 1;
  // 1-based number of the game currently being worked on, capped to the total.
  const currentGameNumber = Math.min(processedApps + 1, expectedAppCount);
  const overallPercent =
    expectedAppCount > 0
      ? Math.min(100, ((processedApps + appPercent / 100) / expectedAppCount) * 100)
      : 0;

  // ---- ETA from rolling bytesPerSecond ----
  const remainingBytes = Math.max(0, progress.totalBytes - progress.bytesDownloaded);
  const etaSeconds =
    progress.state === 'downloading' && progress.bytesPerSecond > 0
      ? Math.floor(remainingBytes / progress.bytesPerSecond)
      : null;

  const currentAppLabel =
    progress.currentAppName || t('prefill.progress.appId', { id: progress.currentAppId });

  if (run) {
    const active = isPrefillRunActive(run);
    if (!active && !history && completionContext?.isRunCompletionDismissed(run)) return null;
    const { snapshot } = run;
    // The title names the schedule, else the one game being prefilled, else the platform. The
    // platform title also stands in before the first progress tick and on a finished card.
    const singleGameName =
      active && snapshot.totalApps <= 1 && progress.currentAppName ? progress.currentAppName : '';
    const platformTitle =
      serviceId === 'epic'
        ? t('prefill.titleEpic')
        : serviceId === 'battlenet'
          ? t('prefill.titleBattlenet')
          : serviceId === 'riot'
            ? t('prefill.titleRiot')
            : serviceId === 'xbox'
              ? t('prefill.titleXbox')
              : t('prefill.title');
    const name = run.scheduleName || singleGameName || platformTitle;
    // The bar carries the run's percent; the progress line carries the percent of the game whose
    // bytes it prints, so the line's number always matches the bytes beside it.
    const barPercent = Math.floor(showOverall ? overallPercent : appPercent);
    const finished =
      snapshot.completedApps +
      snapshot.cachedApps +
      snapshot.failedApps +
      snapshot.skippedApps +
      snapshot.canceledApps;
    const label =
      run.recovering && active
        ? t('prefill.progress.reconnecting')
        : active
          ? getStateLabel()
          : t(`prefill.runs.${snapshot.state}`);
    const reasonKey = getPrefillRunReasonKey(snapshot.reason, serviceId);
    const itemsText = t('prefill.runs.items', {
      count: finished,
      total: snapshot.totalApps
    });
    // A run on a picked value runs its options' count; an Auto run's count moves and is 0 until the daemon accepts one.
    const connectionCount =
      run.autoConcurrencyCap == null ? run.options.maxConcurrency : run.currentMaxConcurrency;
    const outcomes: { kind: 'completed' | 'failed' | 'skipped' | 'canceled'; count: number }[] = [
      { kind: 'completed', count: snapshot.completedApps + snapshot.cachedApps },
      { kind: 'failed', count: snapshot.failedApps },
      { kind: 'skipped', count: snapshot.skippedApps },
      { kind: 'canceled', count: snapshot.canceledApps }
    ];
    // A line of completed items alone repeats the processed count, so it shows only when some
    // item ended another way.
    const outcomeText = outcomes.some(
      (outcome) => outcome.kind !== 'completed' && outcome.count > 0
    )
      ? outcomes
          .filter((outcome) => outcome.count > 0)
          .map((outcome) => t(`prefill.runs.${outcome.kind}Count`, { count: outcome.count }))
          .join(t('user.panes.separator'))
      : '';
    const results = outcomeText ? (
      <span className="prefill-run-outcomes">{outcomeText}</span>
    ) : null;
    return (
      <section data-prefill-run={run.runId} aria-label={name}>
        <Card
          padding="sm"
          className={`overflow-hidden prefill-progress-card${
            active ? '' : ' prefill-progress-card--terminal'
          }`}
        >
          <div className="prefill-progress-card__body">
            <div className="prefill-run-heading">
              <div className="prefill-run-title">
                <h4 className="font-medium text-themed-primary break-words">{name}</h4>
                <span role="status">
                  <Badge
                    variant={
                      active
                        ? run.recovering
                          ? 'warning'
                          : 'info'
                        : snapshot.state === 'completed'
                          ? 'success'
                          : snapshot.state === 'failed'
                            ? 'error'
                            : snapshot.state === 'skipped'
                              ? 'warning'
                              : 'neutral'
                    }
                  >
                    {label}
                  </Badge>
                </span>
              </div>
              {active && run.recovering && onEnd ? (
                <Button
                  type="button"
                  size="md"
                  variant="transparent"
                  className="text-themed-secondary delete-hover"
                  onClick={onEnd}
                  loading={isEnding}
                  disabled={disabled}
                  aria-label={t('prefill.runs.endRun', { name })}
                >
                  {t('prefill.runs.end')}
                </Button>
              ) : (
                active &&
                onCancel && (
                  <Button
                    type="button"
                    size="md"
                    variant="transparent"
                    className="text-themed-secondary delete-hover"
                    onClick={onCancel}
                    disabled={disabled || isCanceling}
                    aria-label={t('prefill.runs.cancel', { name })}
                  >
                    {isCanceling && <LoadingSpinner inline size="xs" />}
                    {isCanceling ? t('prefill.progress.canceling') : t('common.cancel')}
                  </Button>
                )
              )}
              {!active && !history && completionContext && (
                <Button
                  type="button"
                  size="sm"
                  variant="filled"
                  color="secondary"
                  disabled={disabled}
                  onClick={() => completionContext.dismissRunCompletion(run)}
                  aria-label={`${t('common.dismiss')}: ${name}`}
                >
                  {t('common.dismiss')}
                </Button>
              )}
            </div>
            {active &&
              progress.currentAppId &&
              progress.currentAppId !== '0' &&
              name !== singleGameName && (
                <p className="text-sm text-themed-primary break-words">
                  {progress.currentAppName ||
                    t('prefill.progress.appId', { id: progress.currentAppId })}
                </p>
              )}
            {active && !run.recovering && progress.state === 'downloading' && (
              <>
                <ProgressBar
                  value={barPercent}
                  height="sm"
                  label={
                    showOverall
                      ? t('prefill.runs.overallProgress', { name })
                      : t('prefill.runs.gameProgress', { name })
                  }
                />
                <p className="prefill-run-counts text-xs text-themed-muted">
                  {t('prefill.runs.progressLine', {
                    done: formatBytes(progress.bytesDownloaded),
                    total: formatBytes(progress.totalBytes),
                    speed: formatSpeed(progress.bytesPerSecond),
                    percent: formatPercent(Math.floor(appPercent), 0)
                  })}
                </p>
              </>
            )}
            {active ? (
              <>
                {snapshot.totalApps > 1 && (
                  <p className="prefill-run-counts text-sm text-themed-muted">{itemsText}</p>
                )}
                {connectionCount > 0 && (
                  <p className="prefill-run-counts text-sm text-themed-muted">
                    {t(
                      run.autoConcurrencyCap == null
                        ? 'prefill.runs.connections'
                        : 'prefill.runs.connectionsAuto',
                      { connections: formatCount(connectionCount) }
                    )}
                  </p>
                )}
                {results}
              </>
            ) : (
              <dl className="prefill-run-terminal-summary">
                <div>
                  <dt>{t('prefill.runs.processedLabel')}</dt>
                  <dd aria-label={itemsText}>
                    {formatCount(finished)} / {formatCount(snapshot.totalApps)}
                  </dd>
                </div>
                <div>
                  <dt>{t('prefill.runs.transferredLabel')}</dt>
                  <dd>{formatBytes(snapshot.bytesTransferred)}</dd>
                </div>
                {results && (
                  <div>
                    <dt>{t('prefill.runs.resultsLabel')}</dt>
                    <dd>{results}</dd>
                  </div>
                )}
              </dl>
            )}
            {reasonKey && <p className="text-sm text-themed-muted">{t(reasonKey)}</p>}
            {run.historyIncomplete && (
              <Alert color="yellow">{t('prefill.runs.historyIncomplete')}</Alert>
            )}
            {error && <Alert color="red">{error}</Alert>}
            <div className="text-sm text-themed-muted">
              <button
                type="button"
                className="prefill-run-details"
                disabled={disabled}
                aria-expanded={detailsOpen}
                aria-controls={detailsId}
                onClick={() => setDetailsOpen((open) => !open)}
              >
                <ChevronDown
                  size={16}
                  aria-hidden="true"
                  className={`prefill-run-details__icon${
                    detailsOpen ? ' prefill-run-details__icon--open' : ''
                  }`}
                />
                <span>{t('prefill.runs.details')}</span>
              </button>
              <div id={detailsId} inert={!detailsOpen}>
                <CollapsibleRegion
                  open={detailsOpen}
                  contentClassName="prefill-run-details-content"
                >
                  <dl className="prefill-run-detail-grid">
                    <div className="prefill-run-detail-grid__item">
                      <dt>{t('prefill.runs.startedLabel')}</dt>
                      <dd>
                        <FormattedTimestamp timestamp={snapshot.startedAt} />
                      </dd>
                    </div>
                    <div className="prefill-run-detail-grid__item">
                      <dt>{t('prefill.runs.selectionLabel')}</dt>
                      <dd className="prefill-run-selection">
                        {t('prefill.runs.selectionValue', {
                          selection: run.options.selection
                        })}
                      </dd>
                    </div>
                    {run.options.operatingSystems.length > 0 && (
                      <div className="prefill-run-detail-grid__item">
                        <dt>{t('prefill.runs.platformsLabel')}</dt>
                        <dd>{run.options.operatingSystems.join(', ')}</dd>
                      </div>
                    )}
                    {run.options.appIds && (
                      <div className="prefill-run-detail-grid__item">
                        <dt>{t('prefill.runs.appIdsLabel')}</dt>
                        <dd className="tabular-nums">{run.options.appIds.join(', ')}</dd>
                      </div>
                    )}
                    <div className="prefill-run-detail-grid__item prefill-run-detail-grid__item--wide">
                      <dt>{t('prefill.runs.identifierLabel')}</dt>
                      <dd className="prefill-run-detail-grid__identifier">{run.runId}</dd>
                    </div>
                  </dl>
                </CollapsibleRegion>
              </div>
            </div>
          </div>
        </Card>
      </section>
    );
  }

  return (
    <Card padding="md" className="overflow-hidden prefill-progress-card">
      <div className="space-y-4">
        <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
          <div className="flex items-center gap-3">
            <div className="w-10 h-10 rounded-lg flex items-center justify-center bg-[var(--theme-primary-subtle)]">
              {isReconnecting ? (
                <LoadingSpinner inline size="md" className="text-[var(--theme-primary)]" />
              ) : (
                <Download className="h-5 w-5 animate-pulse text-[var(--theme-primary)]" />
              )}
            </div>
            <div>
              <p className="font-medium text-themed-primary">{getStateLabel()}</p>
              {showAppInfo && (
                <Tooltip content={currentAppLabel} position="top" className="block min-w-0">
                  <p className="text-sm text-themed-muted truncate max-w-[180px] sm:max-w-[300px]">
                    {currentAppLabel}
                  </p>
                </Tooltip>
              )}
            </div>
          </div>

          <div className="flex items-center justify-between gap-3 w-full sm:w-auto">
            {progress.state === 'downloading' && (
              <div className="text-left sm:text-right">
                <p className="text-sm font-medium text-themed-primary">
                  {formatSpeed(progress.bytesPerSecond)}
                </p>
                <p className="text-xs text-themed-muted">
                  {/* V7: ETA is derived from the CURRENT game's bytes, not the whole job, so it is
                      labeled per-game to avoid being read as an overall-job ETA (which would
                      sawtooth at every game boundary). */}
                  {etaSeconds !== null && etaSeconds > 0
                    ? t('prefill.progress.etaCurrentGame', {
                        time: formatEtaShort(etaSeconds)
                      })
                    : `${formatTimeRemaining(Math.floor(progress.elapsedSeconds))} ${t('prefill.progress.elapsed')}`}
                </p>
              </div>
            )}
            <Button
              variant="filled"
              color="stop"
              size="md"
              onClick={onCancel}
              disabled={isCanceling}
              className="min-h-[44px] sm:min-h-10 flex-1 sm:flex-initial"
            >
              {isCanceling ? (
                <>
                  <LoadingSpinner inline size="xs" />
                  {t('prefill.progress.canceling')}
                </>
              ) : (
                t('common.cancel')
              )}
            </Button>
          </div>
        </div>

        {/* Hide the now-frozen progress bars while the cancel request is in flight so a stale,
            non-advancing bar isn't shown for seconds. The cancel button carries the pending
            state, so no separate status row is needed here. */}
        {!isCanceling && (
          <>
            {/* Overall progress (multi-game jobs only) */}
            {showOverall && !isReconnecting && (
              <div className="space-y-2">
                <div className="flex items-center justify-between text-xs text-themed-muted">
                  <span>
                    {t('prefill.progress.gameXofN', {
                      current: currentGameNumber,
                      total: expectedAppCount
                    })}
                    {failedApps > 0 && (
                      <span className="ml-1.5 font-medium text-[var(--theme-warning)]">
                        {t('prefill.progress.failedCount', { count: failedApps })}
                      </span>
                    )}
                  </span>
                  <span className="font-medium text-[var(--theme-primary)]">
                    {formatPercent(Math.floor(overallPercent), 0)}
                  </span>
                </div>
                <div className="h-2 rounded-full overflow-hidden bg-[var(--theme-progress-bg)]">
                  <div
                    className="h-full rounded-full transition-[width] duration-300 ease-out bg-[var(--theme-primary)] prefill-progress-bar"
                    style={{ '--progress-width': `${overallPercent}%` } as React.CSSProperties}
                  />
                </div>
              </div>
            )}

            {/* Per-app progress bar */}
            <div className="space-y-2">
              <div className="h-3 rounded-full overflow-hidden bg-[var(--theme-progress-bg)]">
                {isReconnecting ? (
                  <div className="h-full rounded-full animate-pulse w-full opacity-50 bg-[var(--theme-warning-indicator)]" />
                ) : progress.state === 'already_cached' ? (
                  <div
                    key={`cached-${progress.currentAppId}`}
                    className="h-full rounded-full bg-[var(--theme-info)] prefill-progress-bar"
                    style={{ '--progress-width': `${appPercent}%` } as React.CSSProperties}
                  />
                ) : progress.state === 'downloading' || progress.state === 'app_completed' ? (
                  <div
                    key={`download-${progress.currentAppId}`}
                    className="h-full rounded-full transition-[width] duration-300 ease-out bg-[var(--theme-primary)] prefill-progress-bar animate-progress-bar-enter"
                    style={{ '--progress-width': `${appPercent}%` } as React.CSSProperties}
                  />
                ) : (
                  <div className="h-full rounded-full animate-pulse w-full opacity-50 bg-[var(--theme-primary)]" />
                )}
              </div>

              {/* The heading already says reconnecting, cached or loading the next game, so those
                  states add no sentence here. */}
              {progress.state === 'reconnecting' ? null : progress.state === 'downloading' ? (
                <div className="flex items-center justify-between text-xs text-themed-muted">
                  <span>
                    {formatBytes(progress.bytesDownloaded)} / {formatBytes(progress.totalBytes)}
                  </span>
                  <span className="font-medium text-[var(--theme-primary)]">
                    {formatPercent(appPercent, 1)}
                  </span>
                </div>
              ) : progress.state === 'already_cached' ? (
                <div className="flex items-center justify-end text-xs text-themed-muted">
                  <span className="font-medium text-[var(--theme-info)]">
                    {formatPercent(appPercent, 0)}
                  </span>
                </div>
              ) : progress.state === 'app_completed' ? null : (
                <p className="text-sm text-themed-muted text-center">
                  {t('prefill.progress.preparingOperation')}
                </p>
              )}
            </div>
          </>
        )}
      </div>
    </Card>
  );
}
