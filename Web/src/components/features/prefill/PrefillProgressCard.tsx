// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useTranslation } from 'react-i18next';
import { useContext, useEffect, useId, useState } from 'react';
import { PrefillContext } from '@contexts/PrefillContext.types';
import { Card } from '../../ui/Card';
import { Button } from '../../ui/Button';
import { ChevronDown } from 'lucide-react';
import { formatBytes, formatSpeed, formatPercent, formatCount } from '@utils/formatters';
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
import { shownGameName } from '@utils/shownGameName';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';
import { FormattedTimestamp } from '@components/common/FormattedDateTime';
import type { GameServiceId } from '@/types/gameService';
import type { TerminalOperationStatus } from '@/types/operations';

interface PrefillProgressCardProps {
  run: PrefillRun;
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
    if (!isPrefillRunActive(run)) recordRunCompletion?.(run);
  }, [run, recordRunCompletion]);

  // Per-app percent (the daemon reports current-app progress in percentComplete).
  const appPercent = Math.min(100, Math.max(0, progress.percentComplete));

  const expectedAppCount = progress.totalApps ?? 0;
  // PROCESSED (not "completed"): includes failed, skipped, and canceled apps so the monotonic
  // overall bar advances past every app the job has finished with.
  const processedApps =
    (progress.updatedApps ?? 0) +
    (progress.alreadyUpToDate ?? 0) +
    (progress.failedApps ?? 0) +
    (progress.skippedApps ?? 0) +
    (progress.canceledApps ?? 0);
  const showOverall = expectedAppCount > 1;
  const overallPercent =
    expectedAppCount > 0
      ? Math.min(100, ((processedApps + appPercent / 100) / expectedAppCount) * 100)
      : 0;

  const currentAppLabel = shownGameName(progress.currentAppName, progress.currentAppId, t);

  const active = isPrefillRunActive(run);
  if (!active && !history && completionContext?.isRunCompletionDismissed(run)) return null;
  const { snapshot } = run;
  // The title names the schedule, else the game being prefilled now, else the platform. The
  // platform title also stands in before the first progress tick and on a finished card.
  const gameName = active && progress.currentAppName ? progress.currentAppName : '';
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
  const name = run.scheduleName || gameName || platformTitle;
  // The bar carries the run's percent; the progress line carries the percent of the game whose
  // bytes it prints, so the line's number always matches the bytes beside it.
  const barPercent = Math.floor(showOverall ? overallPercent : appPercent);
  const finished =
    snapshot.completedApps +
    snapshot.cachedApps +
    snapshot.failedApps +
    snapshot.skippedApps +
    snapshot.canceledApps;
  // A run that found every game it finished already cached downloaded nothing on purpose.
  const allCached =
    snapshot.bytesTransferred === 0 && snapshot.cachedApps > 0 && snapshot.cachedApps === finished;
  const label =
    run.recovering && active
      ? t('prefill.progress.reconnecting')
      : active
        ? t(getPrefillProgressStateKey(progress.state))
        : t(`status.words.${snapshot.state}`);
  const reasonKey = getPrefillRunReasonKey(snapshot.reason, serviceId);
  const itemsText = t('prefill.runs.items', {
    count: finished,
    total: snapshot.totalApps
  });
  // A run on a picked value runs its options' count; an Auto run's count moves and is 0 until the daemon accepts one.
  const connectionCount =
    run.autoConcurrencyCap == null ? run.options.maxConcurrency : run.currentMaxConcurrency;
  const outcomes: { kind: TerminalOperationStatus; count: number }[] = [
    { kind: 'completed', count: snapshot.completedApps + snapshot.cachedApps },
    { kind: 'failed', count: snapshot.failedApps },
    { kind: 'skipped', count: snapshot.skippedApps },
    { kind: 'canceled', count: snapshot.canceledApps }
  ];
  // A line of completed items alone repeats the processed count, so it shows only when some
  // item ended another way.
  const outcomeText = outcomes.some((outcome) => outcome.kind !== 'completed' && outcome.count > 0)
    ? outcomes
        .filter((outcome) => outcome.count > 0)
        .map((outcome) => t(`prefill.runs.${outcome.kind}Count`, { count: outcome.count }))
        .join(t('user.panes.separator'))
    : '';
  const results = outcomeText ? <span className="prefill-run-outcomes">{outcomeText}</span> : null;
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
            </div>
            {active && run.recovering && onEnd ? (
              <Button
                type="button"
                size="sm"
                variant="default"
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
                  size="sm"
                  variant="default"
                  onClick={onCancel}
                  loading={isCanceling}
                  disabled={disabled}
                  aria-label={t('prefill.runs.cancel', { name })}
                >
                  {t('common.cancel')}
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
                aria-label={t('prefill.runs.dismiss', { name })}
              >
                {t('common.dismiss')}
              </Button>
            )}
          </div>
          {active &&
            progress.currentAppId &&
            progress.currentAppId !== '0' &&
            (run.scheduleName || !gameName) && (
              <p className="text-sm text-themed-primary break-words">{currentAppLabel}</p>
            )}
          {/* The status sits under the title, beside the progress it describes. */}
          <div className="prefill-run-status" role="status">
            <span>{t('prefill.runs.statusLabel')}</span>
            <Badge
              variant={
                active
                  ? run.recovering
                    ? VARIANT_BY_STATUS.warning
                    : VARIANT_BY_STATUS.running
                  : (VARIANT_BY_STATUS[snapshot.state] ?? VARIANT_BY_STATUS.unknown)
              }
            >
              {label}
            </Badge>
          </div>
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
                <dd>
                  {allCached
                    ? t('prefill.commands.alreadyCached')
                    : formatBytes(snapshot.bytesTransferred)}
                </dd>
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
            <Alert color="warning">{t('prefill.runs.historyIncomplete')}</Alert>
          )}
          {error && <Alert color="error">{error}</Alert>}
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
              <CollapsibleRegion open={detailsOpen} contentClassName="prefill-run-details-content">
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
                  {/* The Prefill page's Connections row shows the picked count, so the run's
                      own count waits in its details. */}
                  {active && connectionCount > 0 && (
                    <div className="prefill-run-detail-grid__item">
                      <dt>{t('prefill.settings.downloadThreads')}</dt>
                      <dd className="tabular-nums">{formatCount(connectionCount)}</dd>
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
