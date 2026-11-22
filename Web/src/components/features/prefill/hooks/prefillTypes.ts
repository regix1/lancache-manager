import type { GameServiceId } from '@/types/gameService';
import type { ScheduledPrefillServiceKey } from '@components/features/management/schedules/scheduled-prefill/types';

export interface PrefillProgress {
  operationId?: string;
  daemonInstanceId?: string;
  sequence?: number;
  skippedApps?: number;
  canceledApps?: number;
  stageKey?: string;
  errorMessage?: string;
  totalBytesTransferred?: number;
  reason?: string | null;
  updatedAt?: string;
  state: string;
  message?: string;
  currentAppId: string;
  currentAppName?: string;
  percentComplete: number;
  bytesDownloaded: number;
  totalBytes: number;
  bytesPerSecond: number;
  elapsedSeconds: number;
  /**
   * Total number of apps in this prefill job (when known). Used to render the two-tier
   * "Game X of N" overall bar. Seeded from `expectedAppCount` / the daemon's `totalApps`.
   */
  expectedAppCount?: number;
  /** Total apps in the job per the daemon (camelCase via SignalR). */
  totalApps?: number;
  /** Count of apps downloaded so far in the job (camelCase via SignalR). */
  updatedApps?: number;
  /** Count of apps already up-to-date in the job (camelCase via SignalR). */
  alreadyUpToDate?: number;
  /** Count of apps that failed in the job (camelCase via SignalR). */
  failedApps?: number;
}

export interface PrefillRunItem {
  appId: string;
  name?: string | null;
  state: string;
  result?: string | null;
  reason?: string | null;
  sequence: number;
  bytesTransferred: number;
  totalBytes?: number | null;
}

export interface PrefillRun {
  runId: string;
  sessionId: string;
  daemonInstanceId: string;
  scheduleId?: string | null;
  scheduleName?: string | null;
  notificationMode?: string | null;
  parentOperationId?: string | null;
  options: {
    appIds?: string[] | null;
    selection: string;
    force: boolean;
    operatingSystems: string[];
    maxConcurrency: number;
    topCount?: number | null;
  };
  // The request count the daemon runs now; 0 while unknown, after a restart or a failed change.
  currentMaxConcurrency: number;
  // Set only for a run on Auto: the most Auto may give it.
  autoConcurrencyCap?: number | null;
  snapshot: {
    operationId: string;
    daemonInstanceId: string;
    sequence: number;
    startedAt: string;
    updatedAt: string;
    state: string;
    reason?: string | null;
    selectionResolved: boolean;
    currentItem?: PrefillRunItem | null;
    totalApps: number;
    completedApps: number;
    cachedApps: number;
    failedApps: number;
    canceledApps: number;
    skippedApps: number;
    bytesTransferred: number;
  };
  progress?: PrefillProgress | null;
  recovering: boolean;
  cancelRequested: boolean;
  historyIncomplete: boolean;
  completedAtUtc?: string | null;
}

export function isPrefillRunActive(run: PrefillRun): boolean {
  return !['completed', 'failed', 'canceled'].includes(run.snapshot.state);
}

// The run a session row describes, picked as the server picks it: the oldest active run, else the run that
// ended last. Both run lists arrive ordered by start time. End times are compared as instants because the
// server trims trailing zeros from the fraction, so the strings do not sort.
export function currentPrefillRun(runs: PrefillRun[] | undefined): PrefillRun | undefined {
  const list = runs ?? [];
  return (
    list.find(isPrefillRunActive) ??
    list.reduce<PrefillRun | undefined>(
      (latest: PrefillRun | undefined, run: PrefillRun) =>
        latest === undefined ||
        (run.completedAtUtc ? Date.parse(run.completedAtUtc) : 0) >
          (latest.completedAtUtc ? Date.parse(latest.completedAtUtc) : 0)
          ? run
          : latest,
      undefined
    )
  );
}

export function prefillRunKey(run: PrefillRun): string {
  return `${run.sessionId}:${run.daemonInstanceId}:${run.runId}`;
}

export interface PrefillRunFailedGame {
  appId: string;
  name?: string;
  reasonKey: string;
}

export function getPrefillRunReasonKey(
  reason: string | null | undefined,
  service: GameServiceId | ScheduledPrefillServiceKey
): string | null {
  switch (reason) {
    case 'skippedOverlap':
      return 'prefill.runs.overlap';
    case 'instance-changed':
      return 'errors.prefill.instanceChanged';
    case 'outcome-unknown':
      return 'errors.prefill.outcomeUnknown';
    case 'runtime-exceeded':
      return 'signalr.scheduledPrefill.failedMaxRuntime';
    case 'operation-not-found':
      return 'errors.prefill.operationNotFound';
    case 'stalled':
      return 'signalr.scheduledPrefill.failedStalled';
    case 'auth-lost':
      // Only a Steam container signs in again by itself with its saved login
      return service === 'steam' ? 'errors.prefill.signInLost' : 'errors.prefill.loginRequired';
    // A run in which a game failed; the server builds the same key for these codes.
    case 'download-failed':
    case 'prefill-failed':
      return 'errors.prefill.requestFailed';
    // A Start the daemon refused, stored with the refusal's code and the key that refusal showed.
    case 'run-limit':
      return 'errors.prefill.runLimit';
    case 'operation-conflict':
      return 'errors.prefill.operationConflict';
    case 'daemon-outdated':
      return 'errors.prefill.daemonOutdated';
    case 'game-details-unavailable':
      return 'errors.steam.gameDetailsUnavailable';
    default:
      return null;
  }
}

export function getPrefillProgressStateKey(state: PrefillProgress['state']): string {
  switch (state) {
    case 'reconnecting':
      return 'prefill.progress.reconnecting';
    case 'loading-metadata':
      return 'prefill.progress.loadingGameData';
    case 'metadata-loaded':
      return 'prefill.progress.preparingDownload';
    case 'starting':
      return 'prefill.progress.starting';
    case 'preparing':
      return 'prefill.progress.preparing';
    case 'app_completed':
      return 'prefill.progress.loadingNextGame';
    case 'already_cached':
      return 'prefill.progress.alreadyCached';
    case 'downloading':
      return 'prefill.progress.downloading';
    default:
      // Unknown/transitional state must NOT assert an active download — use a neutral label.
      return 'prefill.progress.preparing';
  }
}

export interface PrefillCompletion {
  key: string;
  completedAt: number;
  dismissed: boolean;
}

export function retainPrefillCompletions(
  entries: PrefillCompletion[],
  now = Date.now()
): PrefillCompletion[] {
  if (!Array.isArray(entries)) return [];
  return entries
    .filter(
      (entry) =>
        entry &&
        typeof entry.key === 'string' &&
        Number.isFinite(entry.completedAt) &&
        entry.completedAt > now - 86400000 &&
        entry.completedAt <= now
    )
    .sort((a, b) => a.completedAt - b.completedAt)
    .slice(-256);
}

export function mergePrefillRuns(current: PrefillRun[], incoming: PrefillRun[]): PrefillRun[] {
  const merged = new Map(current.map((run) => [run.runId, run]));
  for (const run of incoming) {
    const previous = merged.get(run.runId);
    if (
      previous &&
      (previous.sessionId !== run.sessionId ||
        previous.daemonInstanceId !== run.daemonInstanceId ||
        previous.snapshot.sequence > run.snapshot.sequence ||
        (!isPrefillRunActive(previous) && isPrefillRunActive(run)))
    )
      continue;
    merged.set(
      run.runId,
      previous
        ? {
            ...run,
            progress:
              (previous.progress?.sequence ?? -1) > (run.progress?.sequence ?? -1)
                ? previous.progress
                : run.progress,
            cancelRequested:
              isPrefillRunActive(run) && (previous.cancelRequested || run.cancelRequested)
          }
        : run
    );
  }
  return [...merged.values()].sort(
    (a, b) =>
      a.snapshot.startedAt.localeCompare(b.snapshot.startedAt) || a.runId.localeCompare(b.runId)
  );
}

/**
 * A full run list from the server is the whole set it still holds, so a finished run it leaves out
 * was deleted (a Prefill Sessions reset) and must leave the page too. A running run it leaves out
 * stays: its own terminal push or the next list settles it. Pushes name single runs and never call
 * this.
 */
export function dropUnlistedFinishedRuns(
  current: PrefillRun[],
  listed: PrefillRun[]
): PrefillRun[] {
  return current.filter(
    (run) => isPrefillRunActive(run) || listed.some((entry) => entry.runId === run.runId)
  );
}

export function getPrefillRunProgress(run: PrefillRun): PrefillProgress {
  const { snapshot, progress } = run;
  const item = snapshot.currentItem;
  const terminal = !isPrefillRunActive(run);
  return {
    state: terminal
      ? snapshot.state
      : run.recovering
        ? 'reconnecting'
        : (progress?.state ?? snapshot.state),
    currentAppId: item?.appId ?? progress?.currentAppId ?? '',
    currentAppName: item?.name ?? progress?.currentAppName,
    percentComplete:
      item?.totalBytes && item.totalBytes > 0
        ? Math.min(100, (100 * item.bytesTransferred) / item.totalBytes)
        : (progress?.percentComplete ?? 0),
    bytesDownloaded: item?.bytesTransferred ?? progress?.bytesDownloaded ?? 0,
    totalBytes: item?.totalBytes ?? progress?.totalBytes ?? 0,
    bytesPerSecond: run.recovering || terminal ? 0 : (progress?.bytesPerSecond ?? 0),
    elapsedSeconds: progress?.elapsedSeconds ?? 0,
    message: progress?.message,
    totalApps: snapshot.totalApps,
    updatedApps: snapshot.completedApps,
    alreadyUpToDate: snapshot.cachedApps,
    failedApps: snapshot.failedApps,
    canceledApps: snapshot.canceledApps,
    skippedApps: snapshot.skippedApps,
    operationId: run.runId,
    daemonInstanceId: run.daemonInstanceId,
    sequence: snapshot.sequence
  };
}

export function applyPrefillRunProgress(
  runs: PrefillRun[],
  progress: PrefillProgress
): PrefillRun[] {
  return runs.map((run) => {
    if (
      run.runId !== progress.operationId ||
      run.daemonInstanceId !== progress.daemonInstanceId ||
      progress.sequence === undefined ||
      progress.sequence <= run.snapshot.sequence ||
      !isPrefillRunActive(run)
    )
      return run;
    // A newer progress is the server's live state; it cleared its own recovering mark when it applied it.
    return {
      ...run,
      progress,
      recovering: false,
      snapshot: {
        ...run.snapshot,
        sequence: progress.sequence,
        state: progress.state,
        reason: progress.reason ?? run.snapshot.reason,
        bytesTransferred: progress.totalBytesTransferred ?? run.snapshot.bytesTransferred,
        updatedAt: progress.updatedAt ?? run.snapshot.updatedAt,
        totalApps: progress.totalApps ?? run.snapshot.totalApps,
        completedApps: progress.updatedApps ?? run.snapshot.completedApps,
        cachedApps: progress.alreadyUpToDate ?? run.snapshot.cachedApps,
        failedApps: progress.failedApps ?? run.snapshot.failedApps,
        skippedApps: progress.skippedApps ?? run.snapshot.skippedApps,
        canceledApps: progress.canceledApps ?? run.snapshot.canceledApps,
        currentItem:
          progress.currentAppId && progress.currentAppId !== '0'
            ? {
                appId: String(progress.currentAppId),
                name: progress.currentAppName,
                state: progress.state,
                sequence: progress.sequence,
                bytesTransferred: progress.bytesDownloaded,
                totalBytes: progress.totalBytes
              }
            : null
      }
    };
  });
}

export function canStartPrefill(session: {
  features?: string[];
  maxConcurrentRuns?: number;
  activeRunCount?: number;
  recovering?: boolean;
  runs?: PrefillRun[];
}): boolean {
  if (session.recovering || session.runs?.some((run) => isPrefillRunActive(run) && run.recovering))
    return false;
  // Features are empty until the server has read the daemon status; one Start is offered then, and the
  // server either runs it or refuses with the daemon-outdated key.
  if (!supportsConcurrentPrefill(session)) return !session.runs?.some(isPrefillRunActive);
  const activeRuns = Math.max(
    session.activeRunCount ?? 0,
    session.runs?.filter(isPrefillRunActive).length ?? 0
  );
  return typeof session.maxConcurrentRuns === 'number'
    ? activeRuns < session.maxConcurrentRuns
    : activeRuns === 0;
}

export function supportsConcurrentPrefill(
  session: { features?: string[] } | null | undefined
): boolean {
  return [
    'concurrentPrefill',
    'operationProgress',
    'targetedCancel',
    'inlineSelection',
    'activeOperations'
  ].every((feature) => session?.features?.includes(feature));
}
