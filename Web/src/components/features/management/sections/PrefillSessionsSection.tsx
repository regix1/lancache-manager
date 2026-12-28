// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Container,
  Play,
  StopCircle,
  Ban,
  Shield,
  Clock,
  ChevronDown,
  XCircle,
  Server,
  RefreshCw
} from 'lucide-react';
import { Button } from '@components/ui/Button';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { GroupHeading } from '@components/ui/GroupHeading';
import { TabPanel } from '@components/features/management/TabPanel';
import { RowActionsMenu } from '@components/ui/RowActionsMenu';
import { ActionMenuItem, ActionMenuDangerItem, ActionMenuDivider } from '@components/ui/ActionMenu';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { Alert } from '@components/ui/Alert';
import { Pagination } from '@components/ui/Pagination';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { EnhancedDropdown, type DropdownOption } from '@components/ui/EnhancedDropdown';
import { Checkbox } from '@components/ui/Checkbox';
import { AccordionSection } from '@components/ui/AccordionSection';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { AccordionGroupToggle } from '@components/ui/AccordionGroupToggle';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import { SectionErrorChip, SectionHeaderActions } from '@components/ui/SectionHeaderActions';
import Badge from '@components/ui/Badge';
import { BAN_LEVEL, PRESENCE_LEVEL, VARIANT_BY_STATUS } from '@utils/statusVariant';
import ApiService, {
  type PrefillSessionDto,
  type DaemonSessionDto,
  type BannedPrefillUserDto,
  type PrefillHistoryEntryDto
} from '@services/api.service';
import type { PrefillSessionStatus } from '@/types/operations';
import { GAME_SERVICES, type GameServiceId } from '@/types/gameService';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { translateStageKeyMessage } from '@utils/stageKeyMessage';
import { formatBytes } from '@utils/formatters';
import { shownGameName } from '@utils/shownGameName';
import { FormattedTimestamp } from '@components/common/FormattedDateTime';
import { useConnectionLost } from '@hooks/useConnectionLost';
import { useHeldValue } from '@hooks/useHeldValue';
import { usePaginatedList } from '@hooks/usePaginatedList';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useAuth } from '@contexts/useAuth';
import {
  overlayPushedSessions,
  pushedSessionsSince,
  recordSessionPush,
  snapshotSessionPushes
} from '@components/features/prefill/hooks/sessionPushOrder';
import { useActivityStatus } from '@contexts/ActivityContext/useActivityStatus';
import { useRefreshRate } from '@contexts/useRefreshRate';
import { useRefreshThrottle } from '@hooks/useRefreshThrottle';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { cleanIpAddress } from '@components/features/user/types';
import { rowToggleHandlers } from '@utils/rowToggle';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { PrefillRuns } from '@components/features/prefill/PrefillRuns';
import {
  currentPrefillRun,
  getPrefillRunReasonKey
} from '@components/features/prefill/hooks/prefillTypes';
import { LoadingState, EmptyState } from '@components/ui/ManagerCard';
import StatusDot from '@components/common/StatusDot';
import '../managementSectionContent.css';
import type {
  PersistentPrefillContainerDto,
  PersistentPrefillServiceId
} from '@components/features/prefill/persistentPrefillTypes';
import { usePersistentPrefillContainerSignalR } from '@components/features/management/schedules/scheduled-prefill/usePersistentPrefillContainerSignalR';
import { SCHEDULED_PREFILL_SERVICE_RUN_ORDER } from '@components/features/management/schedules/scheduled-prefill/constants';
import type {
  ScheduledPrefillConfigDto,
  ScheduledPrefillSchedule
} from '@components/features/management/schedules/scheduled-prefill/types';
import {
  failedResetIncludes,
  type DaemonSessionCreatedEvent,
  type DaemonSessionUpdatedEvent,
  type DaemonSessionTerminatedEvent,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId,
  type PrefillHistoryUpdatedEvent
} from '@contexts/SignalRContext/types';
import './PrefillSessionsSection.css';

/** The reset tables whose rows this page lists; a failed reset of any of them reads again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = [
  'PrefillSessions',
  'PrefillHistoryEntries',
  'BannedPrefillUsers'
];

interface PrefillSessionsSectionProps {
  isAdmin: boolean;
  onError: (message: string, error?: unknown) => void;
  onSuccess: (message: string) => void;
}

// The reason a history entry was stored with (a stop's translation key, or a run's reason code).
// A value no translation names is a daemon-side token, so nothing is shown for it.
const HistoryReason: React.FC<{ reason: string; serviceId: GameServiceId }> = ({
  reason,
  serviceId
}) => {
  const { t, i18n } = useTranslation();
  const key = getPrefillRunReasonKey(reason, serviceId) ?? reason;
  return i18n.exists(key) ? <span>{t(key)}</span> : null;
};

// Prefill history status badge
const HistoryStatusBadge: React.FC<{ status: string; completedAtUtc?: string }> = ({
  status,
  completedAtUtc
}) => {
  const { t } = useTranslation();

  const getEffectiveStatus = () => {
    const normalizedStatus = status.toLowerCase();
    if (completedAtUtc && normalizedStatus === 'running') {
      return 'completed';
    }
    return normalizedStatus;
  };

  const effectiveStatus = getEffectiveStatus();

  const getDisplayStatus = () => {
    switch (effectiveStatus) {
      case 'completed':
        return t('status.words.completed');
      case 'running':
        return t('status.words.running');
      case 'failed':
        return t('status.words.failed');
      case 'canceled':
        return t('status.words.canceled');
      case 'skipped':
        return t('prefill.runs.skipped');
      case 'cached':
        return t('management.prefillSessions.historyStatusBadges.cached');
      default:
        return status;
    }
  };

  return (
    <Badge variant={VARIANT_BY_STATUS[effectiveStatus] ?? VARIANT_BY_STATUS.unknown}>
      {getDisplayStatus()}
    </Badge>
  );
};

// Resolve a session's raw platform string (e.g. "Steam", "Epic", "battlenet")
// to a strongly-typed GameServiceId. Defaults to Steam for legacy/unknown values.
const resolveServiceId = (platform: string): GameServiceId => {
  switch (platform.toLowerCase()) {
    case 'epic':
      return 'epic';
    case 'battlenet':
    case 'blizzard':
      return 'battlenet';
    case 'riot':
    case 'riotgames':
      return 'riot';
    case 'xbox':
      return 'xbox';
    case 'steam':
    default:
      return 'steam';
  }
};

// Friendly display name for the platform badge ("Steam" / "Epic Games" / "Battle.net").
const serviceDisplayName = (serviceId: GameServiceId): string =>
  GAME_SERVICES.find((service) => service.id === serviceId)?.name ?? serviceId;

// Battle.net and Riot are anonymous prefill services (no account login).
const isAnonymousServiceId = (serviceId: GameServiceId): boolean =>
  serviceId === 'battlenet' || serviceId === 'riot';

// Session lifecycle label keys for the row status dot and ended badges.
const STATUS_BADGE_KEY: Record<string, string> = {
  active: 'management.prefillSessions.statusBadges.active',
  orphaned: 'management.prefillSessions.statusBadges.orphaned',
  cleaned: 'management.prefillSessions.statusBadges.cleaned',
  canceled: 'status.words.canceled',
  failed: 'status.words.failed'
};

// Locator source values are opaque backend strings; unknown values fall back to the "unknown"
// label instead of throwing. dockerInspect and envFile share one label since both mean the value
// came from the lancache-dns container's settings.
const CACHE_ROUTE_SOURCE_KEY: Record<string, string> = {
  config: 'config',
  dns: 'dns',
  dockerInspect: 'lancacheDns',
  envFile: 'lancacheDns',
  detected: 'detected'
};

const getStatusBadgeLabelKey = (status: string): string | null =>
  STATUS_BADGE_KEY[status.toLowerCase()] ?? null;

// Session card component for both live and historical sessions
const SessionCard: React.FC<{
  session: DaemonSessionDto | PrefillSessionDto;
  isLive: boolean;
  isAdmin: boolean;
  historyData: PrefillHistoryEntryDto[];
  isHistoryExpanded: boolean;
  isLoadingHistory: boolean;
  onToggleHistory: () => void;
  onTerminate?: () => void;
  onBan?: () => void;
  isTerminating?: boolean;
  isBanning?: boolean;
  historyPage: number;
  onHistoryPageChange: (page: number) => void;
}> = ({
  session,
  isLive,
  isAdmin,
  historyData,
  isHistoryExpanded,
  isLoadingHistory,
  onToggleHistory,
  onTerminate,
  onBan,
  isTerminating,
  isBanning,
  historyPage,
  onHistoryPageChange
}) => {
  const { t } = useTranslation();
  const [menuOpen, setMenuOpen] = useState(false);
  const historyPageSize = 5;
  // Downloading state flows through the unified activity registry for live daemon sessions; the DTO's
  // active run count stays the pre-seed fallback (activity.isActive(...) || existing).
  const activity = useActivityStatus();

  // Normalize session data between DaemonSessionDto and PrefillSessionDto
  const isDaemonSession = 'id' in session && !('sessionId' in session);
  const status = session.status;
  const daemonSessionId = isDaemonSession ? session.id : null;
  const isPrefilling =
    (daemonSessionId !== null &&
      activity.isActive('prefillSession', daemonSessionId, 'downloading')) ||
    (isDaemonSession ? (session.activeRunCount ?? 0) > 0 : false);

  const platform = isDaemonSession ? session.platform || 'Steam' : session.platform || 'Steam';
  const serviceId = resolveServiceId(platform);
  const isAnonymousService = isAnonymousServiceId(serviceId);
  const platformDisplayName = serviceDisplayName(serviceId);
  const isPersistentSession = isDaemonSession
    ? (session.isPersistent ?? false)
    : (session.isPersistent ?? false);

  const displayUsername = isDaemonSession
    ? session.username || session.accountUsername
    : session.username || session.accountUsername;
  const containerName = isDaemonSession ? session.containerName : session.containerName;
  const createdAt = isDaemonSession ? session.createdAt : session.createdAtUtc;
  const endedAt = isDaemonSession ? undefined : session.endedAtUtc;
  const ipAddress = isDaemonSession ? session.ipAddress : undefined;
  const operatingSystem = isDaemonSession ? session.operatingSystem : undefined;
  const browser = isDaemonSession ? session.browser : undefined;
  const currentRun = isDaemonSession ? currentPrefillRun(session.runs) : undefined;
  const currentItem = currentRun?.completedAtUtc ? undefined : currentRun?.snapshot.currentItem;
  const totalBytesTransferred = currentRun?.snapshot.bytesTransferred;
  const isAuthenticated_ = isDaemonSession
    ? session.authState === 'Authenticated'
    : session.isAuthenticated;

  const totalBytesFromHistory = historyData.reduce(
    (sum, e) => sum + Math.max(e.bytesDownloaded, e.totalBytes || 0),
    0
  );
  const gamesCount = historyData.length || 0;

  const { paginatedItems: paginatedEntries, totalPages } = usePaginatedList<PrefillHistoryEntryDto>(
    {
      items: historyData,
      pageSize: historyPageSize,
      page: historyPage,
      onPageChange: onHistoryPageChange
    }
  );

  const sessionTitle = displayUsername
    ? displayUsername
    : isAnonymousService
      ? t('management.prefillSessions.labels.anonymousAccount', {
          service: platformDisplayName
        })
      : isAuthenticated_
        ? t('management.prefillSessions.labels.authenticatedAccount', {
            service: platformDisplayName
          })
        : t('management.prefillSessions.labels.notLoggedInSession');

  const normalizedStatus = status.toLowerCase();
  const isActiveStatus = normalizedStatus === 'active';
  const statusLabelKey = getStatusBadgeLabelKey(status);
  const statusLabel = statusLabelKey ? t(statusLabelKey) : status;
  const sessionDotLabel = isPrefilling
    ? t('management.prefillSessions.labels.loading')
    : statusLabel;

  return (
    <div className="session-item">
      <div
        className="mgmt-row mgmt-row--interactive focus-ring--inset session-row"
        aria-expanded={isHistoryExpanded}
        {...rowToggleHandlers(onToggleHistory)}
      >
        <span className="session-row__lead">
          {isActiveStatus &&
            (isPrefilling ? (
              <StatusDot tone={VARIANT_BY_STATUS.running} label={sessionDotLabel} />
            ) : isLive ? (
              <StatusDot tone={PRESENCE_LEVEL.active} label={sessionDotLabel} />
            ) : (
              <StatusDot tone={VARIANT_BY_STATUS.unknown} label={sessionDotLabel} />
            ))}
        </span>
        <div className="mgmt-row__body">
          <div className="session-row__titleline">
            <span className="mgmt-row__title block truncate">{sessionTitle}</span>
            <Badge variant="neutral">{platformDisplayName}</Badge>
            {isPersistentSession && (
              <Badge variant="neutral">
                {t('management.prefillSessions.labels.persistentBadge')}
              </Badge>
            )}
            {!isActiveStatus && (
              <Badge variant={VARIANT_BY_STATUS[normalizedStatus] ?? VARIANT_BY_STATUS.unknown}>
                {statusLabel}
              </Badge>
            )}
          </div>
          <div className="mgmt-row__meta session-row__meta">
            {isPrefilling && (
              <span>
                {currentItem === undefined || currentItem === null
                  ? t('management.prefillSessions.labels.loading')
                  : shownGameName(currentItem.name, currentItem.appId, t)}
                {(totalBytesTransferred ?? 0) > 0
                  ? ` · ${formatBytes(totalBytesTransferred!)}`
                  : ''}
              </span>
            )}
            {gamesCount > 0 && (
              <span className="tabular-nums">
                {t('management.prefillSessions.tooltips.gamesPrefilled', { count: gamesCount })}
              </span>
            )}
            {(totalBytesFromHistory > 0 || (!isPrefilling && (totalBytesTransferred ?? 0) > 0)) && (
              <span className="tabular-nums">
                {formatBytes(totalBytesFromHistory || totalBytesTransferred || 0)}
              </span>
            )}
            {containerName && <span className="font-mono">{containerName}</span>}
            <span>
              <FormattedTimestamp timestamp={createdAt} />
            </span>
            {endedAt && (
              <span>
                <FormattedTimestamp timestamp={endedAt} />
              </span>
            )}
            {ipAddress && <span className="font-mono">{cleanIpAddress(ipAddress)}</span>}
            {(operatingSystem || browser) && <span>{operatingSystem || browser}</span>}
          </div>
        </div>
        {isAdmin && isLive && (onBan || onTerminate) && (
          <div
            className="mgmt-row__actions session-row__actions"
            onClick={(e: React.MouseEvent) => e.stopPropagation()}
          >
            <RowActionsMenu open={menuOpen} onOpenChange={setMenuOpen}>
              {(close) => (
                <>
                  {onTerminate && (
                    <ActionMenuItem
                      onClick={() => {
                        close();
                        onTerminate();
                      }}
                      icon={<StopCircle className="w-4 h-4" />}
                      disabled={isTerminating}
                    >
                      {t('management.prefillSessions.tooltips.terminateSession')}
                    </ActionMenuItem>
                  )}
                  {onBan && (
                    <>
                      {onTerminate && <ActionMenuDivider />}
                      <ActionMenuDangerItem
                        onClick={() => {
                          close();
                          onBan();
                        }}
                        icon={<Ban className="w-4 h-4" />}
                        disabled={isBanning}
                      >
                        {t('management.prefillSessions.tooltips.banUser')}
                      </ActionMenuDangerItem>
                    </>
                  )}
                </>
              )}
            </RowActionsMenu>
          </div>
        )}
        {isLoadingHistory ? (
          <span className="session-row__chevron">
            <LoadingSpinner inline size="xs" />
          </span>
        ) : (
          <Button
            type="button"
            variant="accordion"
            size="sm"
            open={isHistoryExpanded}
            className="session-row__chevron btn-icon-square btn-icon-square--sm pointer-target-44"
            onClick={(e) => {
              e.stopPropagation();
              onToggleHistory();
            }}
            aria-label={
              isHistoryExpanded
                ? t('ui.accordion.collapseSection')
                : t('ui.accordion.expandSection')
            }
            aria-expanded={isHistoryExpanded}
          >
            <ChevronDown
              className={`w-4 h-4 transition duration-200 ease-out${
                isHistoryExpanded ? ' rotate-180 text-themed-accent' : ' rotate-0 text-themed-muted'
              }`}
            />
          </Button>
        )}
      </div>

      <CollapsibleRegion open={isHistoryExpanded} contentClassName="mgmt-row-detail">
        <div className="session-detail">
          {isDaemonSession && Boolean(session.runs?.length) && (
            <PrefillRuns runs={session.runs} serviceId={serviceId} />
          )}
          <p className="mgmt-subhead caps-label">
            {t('management.prefillSessions.labels.prefillHistory')}
          </p>

          {isLoadingHistory && historyData.length === 0 ? (
            <div className="flex items-center gap-2 text-xs text-themed-muted">
              <LoadingSpinner inline size="xs" />
              {t('management.prefillSessions.labels.loadingHistory')}
            </div>
          ) : historyData.length === 0 ? (
            <p className="mgmt-scanmeta">
              {isLive
                ? t('management.prefillSessions.labels.noPrefillHistoryYet')
                : t('management.prefillSessions.labels.noPrefillHistoryRecorded')}
            </p>
          ) : (
            <>
              <div className="mgmt-list divided-list">
                {paginatedEntries.map((entry) => (
                  <div key={entry.id} className="mgmt-row">
                    <div className="mgmt-row__body">
                      <div className="session-row__titleline">
                        <span className="mgmt-row__title block truncate">
                          {shownGameName(entry.appName, entry.appId, t)}
                        </span>
                        <HistoryStatusBadge
                          status={entry.status}
                          completedAtUtc={entry.completedAtUtc}
                        />
                      </div>
                      <div className="mgmt-row__meta session-row__meta">
                        {entry.runId && (
                          <span>{t('prefill.runs.name', { id: entry.runId.slice(0, 8) })}</span>
                        )}
                        <span>
                          {t('management.prefillSessions.historyStarted')}{' '}
                          <FormattedTimestamp timestamp={entry.startedAtUtc} />
                        </span>
                        {entry.completedAtUtc && (
                          <span>
                            {t('management.prefillSessions.historyCompleted')}{' '}
                            <FormattedTimestamp timestamp={entry.completedAtUtc} />
                          </span>
                        )}
                        {(entry.bytesDownloaded > 0 || entry.totalBytes > 0) && (
                          <span>
                            {entry.totalBytes > 0 &&
                            entry.bytesDownloaded !== entry.totalBytes &&
                            entry.status.toLowerCase() !== 'cached'
                              ? `${formatBytes(entry.bytesDownloaded)} / ${formatBytes(entry.totalBytes)}`
                              : formatBytes(entry.bytesDownloaded || entry.totalBytes)}
                          </span>
                        )}
                        {entry.reason && (
                          <HistoryReason reason={entry.reason} serviceId={serviceId} />
                        )}
                        {entry.errorMessage && (
                          <span className="is-error">
                            <XCircle className="w-3 h-3" />
                            {translateStageKeyMessage(entry.errorMessage)}
                          </span>
                        )}
                      </div>
                    </div>
                  </div>
                ))}
              </div>
              {totalPages > 1 && (
                <Pagination
                  currentPage={historyPage}
                  totalPages={totalPages}
                  totalItems={historyData.length}
                  itemsPerPage={historyPageSize}
                  onPageChange={onHistoryPageChange}
                  itemLabel={t('management.prefillSessions.labels.games')}
                  compact
                />
              )}
            </>
          )}
        </div>
      </CollapsibleRegion>
    </div>
  );
};

// Banned user card component
const BannedUserCard: React.FC<{
  ban: BannedPrefillUserDto;
  isAdmin: boolean;
  onLiftBan: () => void;
  isLifting: boolean;
}> = ({ ban, isAdmin, onLiftBan, isLifting }) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();

  return (
    <div className="mgmt-row">
      <StatusDot
        tone={BAN_LEVEL[ban.isActive ? 'active' : 'lifted']}
        label={
          ban.isActive
            ? t('management.prefillSessions.bannedUsers.active')
            : t('management.prefillSessions.bannedUsers.lifted')
        }
      />
      <div className="mgmt-row__body">
        <div className="session-row__titleline">
          <span className="mgmt-row__title block truncate">
            {ban.username === undefined
              ? t('management.prefillSessions.bannedUsers.unknown')
              : ban.username}
          </span>
        </div>
        <div className="mgmt-row__meta session-row__meta">
          <span>
            {t('management.prefillSessions.bannedUsers.banned', { time: '' })}
            <FormattedTimestamp timestamp={ban.bannedAtUtc} />
          </span>
          {ban.banReason && (
            <span>
              {t('management.prefillSessions.bannedUsers.reason', { reason: ban.banReason })}
            </span>
          )}
          {ban.isLifted && ban.liftedAtUtc && (
            <span>
              {t('management.prefillSessions.bannedUsers.liftedAt', { time: '' })}
              <FormattedTimestamp timestamp={ban.liftedAtUtc} />
            </span>
          )}
        </div>
      </div>
      {isAdmin && ban.isActive && (
        <div className="mgmt-row__actions">
          <DisabledActionGate
            disabled={mockMode}
            reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
            label={t('management.prefillSessions.tooltips.liftBan')}
          >
            <Button
              variant="default"
              size="xs"
              onClick={onLiftBan}
              disabled={mockMode}
              loading={isLifting}
            >
              {t('management.prefillSessions.tooltips.liftBan')}
            </Button>
          </DisabledActionGate>
        </div>
      )}
    </div>
  );
};

/**
 * The saved schedules that run inside one container, in the order the config stores them: the
 * platform's primary schedule (named "Default", written first by the server's v6 migration) and
 * then the ones added after it, which both creators append. A container's `service` and a config
 * service's `serviceId` are the same union, so the platform is matched on that value directly.
 */
const persistentContainerSchedules = (
  config: ScheduledPrefillConfigDto | null,
  service: PersistentPrefillServiceId
): ScheduledPrefillSchedule[] =>
  SCHEDULED_PREFILL_SERVICE_RUN_ORDER.map((serviceKey) => config?.[serviceKey]).find(
    (serviceConfig) => serviceConfig?.serviceId === service
  )?.schedules ?? [];

/**
 * How often a saved schedule runs, in the words the Schedules page uses for the same schedule: the
 * two interval sentinels read as that page's next-run summary, a plain interval as its interval
 * label. A saved recurrence is decided first because it runs in preference to the interval it sits
 * beside, which would otherwise claim the line and word it as paused.
 */
const scheduleIntervalLabel = (
  schedule: ScheduledPrefillSchedule,
  t: ReturnType<typeof useTranslation>['t']
): string => {
  const nextRunKey = 'management.schedules.services.scheduledPrefill.config.nextRunSummary';
  if (schedule.customSchedule) {
    return t(`${nextRunKey}.customSchedule`);
  }
  if (schedule.intervalHours === 0) {
    return t(`${nextRunKey}.paused`);
  }
  if (schedule.intervalHours === -1) {
    return t(`${nextRunKey}.startupOnly`);
  }
  if (schedule.intervalHours < 1) {
    return t('management.schedules.everyNMinutes', {
      count: Math.round(schedule.intervalHours * 60)
    });
  }
  return t('management.schedules.everyNHours', { count: schedule.intervalHours });
};

// Running state and login state are separate facts; schedules and run history share the container.
const PersistentContainerCard: React.FC<{
  container: PersistentPrefillContainerDto;
  schedules: ScheduledPrefillSchedule[];
}> = ({ container, schedules }) => {
  const { t } = useTranslation();
  const baseKey = 'management.prefillSessions.persistentSessions';
  const serviceId = resolveServiceId(container.service);
  const isAnonymous = isAnonymousServiceId(serviceId);
  const displayName = serviceDisplayName(serviceId);

  // Persistent-container run/login state now flows through the unified activity registry, keyed by the
  // lowercase platform token (BattleNet -> battlenet). The fetched container stays the pre-seed fallback
  // (activity.isActive(...) || existing).
  const activity = useActivityStatus();
  const activityPlatformKey = container.service.toLowerCase();
  const isRunning =
    activity.isActive('persistentContainer', activityPlatformKey, 'running') || container.isRunning;
  const isAuthenticated =
    activity.isActive('persistentContainer', activityPlatformKey, 'authenticated') ||
    container.isAuthenticated;

  const runTone = isRunning ? VARIANT_BY_STATUS.running : VARIANT_BY_STATUS.stopped;
  const runLabel = isRunning ? t('status.words.running') : t('prefill.persistent.stopped');

  const showLoginState = isRunning && !isAnonymous;
  const loginLabel = container.needsRelogin
    ? t(`${baseKey}.status.needsRelogin`)
    : isAuthenticated
      ? t(`${baseKey}.status.authenticated`)
      : container.authUnknown
        ? t('status.words.unknown')
        : t(`${baseKey}.status.notLoggedIn`);

  const isPrefilling = isRunning && (container.activeRunCount ?? 0) > 0;
  const containerRun = currentPrefillRun(container.runs);
  const containerAppName = containerRun?.completedAtUtc
    ? undefined
    : containerRun?.snapshot.currentItem?.name;

  const [isSchedulesExpanded, setIsSchedulesExpanded] = useState(false);
  const toggleSchedules = () => setIsSchedulesExpanded((expanded) => !expanded);

  return (
    <div className="session-item">
      <div
        className="mgmt-row mgmt-row--interactive focus-ring--inset session-row"
        aria-expanded={isSchedulesExpanded}
        {...rowToggleHandlers(toggleSchedules)}
      >
        <StatusDot tone={runTone} label={runLabel} />
        <div className="mgmt-row__body">
          <div className="session-row__titleline">
            <span className="mgmt-row__title">{displayName}</span>
            {showLoginState && (
              <Badge variant={isAuthenticated && !container.needsRelogin ? 'success' : 'neutral'}>
                {loginLabel}
              </Badge>
            )}
          </div>
          <div className="mgmt-row__meta session-row__meta">
            <span>{runLabel}</span>
            {isPrefilling && (
              <span>
                {containerAppName
                  ? t(`${baseKey}.prefilling`, { game: containerAppName })
                  : t(`${baseKey}.prefillingGeneric`)}
                {(containerRun?.snapshot.bytesTransferred ?? 0) > 0
                  ? ` · ${formatBytes(containerRun?.snapshot.bytesTransferred ?? 0)}`
                  : ''}
              </span>
            )}
          </div>
        </div>
        <Button
          type="button"
          variant="accordion"
          size="sm"
          open={isSchedulesExpanded}
          className="session-row__chevron btn-icon-square btn-icon-square--sm pointer-target-44"
          onClick={(e) => {
            e.stopPropagation();
            toggleSchedules();
          }}
          aria-label={
            isSchedulesExpanded
              ? t('ui.accordion.collapseSection')
              : t('ui.accordion.expandSection')
          }
          aria-expanded={isSchedulesExpanded}
        >
          <ChevronDown
            className={`w-4 h-4 transition duration-200 ease-out${
              isSchedulesExpanded ? ' rotate-180 text-themed-accent' : ' rotate-0 text-themed-muted'
            }`}
          />
        </Button>
      </div>

      <CollapsibleRegion open={isSchedulesExpanded} contentClassName="mgmt-row-detail">
        <div className="session-detail prefill-session-detail" inert={!isSchedulesExpanded}>
          <dl className="prefill-session-detail__facts">
            <div>
              <dt>{t('activeSessions.labels.sessionId')}</dt>
              <dd className="font-mono">{container.sessionId}</dd>
            </div>
            {isRunning && !isAnonymous && isAuthenticated && container.authExpiresAtUtc && (
              <div>
                <dt>{t('prefill.persistent.reloginRequiredBy')}</dt>
                <dd>
                  <FormattedTimestamp timestamp={container.authExpiresAtUtc} />
                </dd>
              </div>
            )}
          </dl>
          <div className="prefill-session-detail__content">
            <PrefillRuns
              runs={container.runs}
              serviceId={serviceId}
              activeCount={container.activeRunCount ?? 0}
            />
            <section
              className="prefill-session-detail__schedules"
              aria-label={t(`${baseKey}.schedules`)}
            >
              <h4 className="prefill-runs__label">{t(`${baseKey}.schedules`)}</h4>
              {schedules.length === 0 ? (
                <EmptyState variant="text" title={t(`${baseKey}.noSchedules`)} />
              ) : (
                <div className="mgmt-list divided-list">
                  {schedules.map((schedule) => (
                    <div key={schedule.id} className="mgmt-row">
                      <div className="mgmt-row__body">
                        <div className="session-row__titleline">
                          <span className="mgmt-row__title block truncate">{schedule.name}</span>
                          <Badge variant={schedule.enabled ? 'success' : 'neutral'}>
                            {schedule.enabled ? t('common.on') : t('common.off')}
                          </Badge>
                        </div>
                        <div className="mgmt-row__meta session-row__meta">
                          <span>{scheduleIntervalLabel(schedule, t)}</span>
                        </div>
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </section>
          </div>
        </div>
      </CollapsibleRegion>
    </div>
  );
};

const PrefillSessionsSection: React.FC<PrefillSessionsSectionProps> = ({
  isAdmin,
  onError,
  onSuccess
}) => {
  const { t } = useTranslation();
  const { sessionType } = useAuth();
  const { mockMode } = useMockMode();
  const { on, off, isConnected } = useSignalR();
  const connectionLost = useConnectionLost();
  const bansVisible = sessionType !== 'user';

  // Accordion states
  const [liveSessionsExpanded, setLiveSessionsExpanded] = useState(true);
  useAccordionGroupItem('prefill-live-sessions', liveSessionsExpanded, () =>
    setLiveSessionsExpanded(!liveSessionsExpanded)
  );
  const [persistentExpanded, setPersistentExpanded] = useState(true);
  useAccordionGroupItem('prefill-persistent-sessions', persistentExpanded, () =>
    setPersistentExpanded(!persistentExpanded)
  );
  const [historyExpanded, setHistoryExpanded] = useState(true);
  useAccordionGroupItem('prefill-session-history', historyExpanded, () =>
    setHistoryExpanded(!historyExpanded)
  );
  const [bansExpanded, setBansExpanded] = useState(true);
  useAccordionGroupItem('prefill-banned-users', bansVisible && bansExpanded, () => {
    if (bansVisible) setBansExpanded(!bansExpanded);
  });

  // Persistent containers state (system-owned, read-only monitoring)
  const [persistentContainers, setPersistentContainers] = useState<PersistentPrefillContainerDto[]>(
    []
  );
  const [loadingPersistent, setLoadingPersistent] = useState(true);
  const [persistentError, setPersistentError] = useState<string | null>(null);
  // The saved schedules each container runs. Null until a read succeeds; a failed read fails the
  // whole persistent block, so the rows never claim a container has no schedules. It lands with
  // the container list, so the header also reads it to tell a list never read from an empty one.
  const [scheduledPrefillConfig, setScheduledPrefillConfig] =
    useState<ScheduledPrefillConfigDto | null>(null);

  // Sessions state
  const [sessions, setSessions] = useState<PrefillSessionDto[]>([]);
  const [activeSessions, setActiveSessions] = useState<DaemonSessionDto[]>([]);
  const [loadingSessions, setLoadingSessions] = useState(true);
  const [hasLoadedSessions, setHasLoadedSessions] = useState(false);
  const [page, setPage] = useState(1);
  const [pageSize] = useState(20);
  const [totalCount, setTotalCount] = useState(0);
  const [statusFilter, setStatusFilter] = useState<PrefillSessionStatus | ''>('');
  const [platformFilter, setPlatformFilter] = useState<string>('all');
  // The filters the list on hand was read with; null before a read and in mock mode.
  const [answeredFilters, setAnsweredFilters] = useState<{
    status: PrefillSessionStatus | '';
    platform: string;
  } | null>(null);

  // Cache routing target injected into prefill daemon containers; null until the sessions
  // response has loaded once (the backend reports null values until the first container starts).
  const [cacheRoute, setCacheRoute] = useState<{ ip: string | null; source: string | null } | null>(
    null
  );

  // In-view load-error states (per data view; null = no error)
  const [sessionsError, setSessionsError] = useState<string | null>(null);
  const [bansError, setBansError] = useState<string | null>(null);

  // Bans state
  const [bans, setBans] = useState<BannedPrefillUserDto[]>([]);
  const [hasLoadedBans, setHasLoadedBans] = useState(false);
  const [loadingBans, setLoadingBans] = useState(true);
  const [includeLifted, setIncludeLifted] = useState(false);

  // Action states
  const [terminatingSession, setTerminatingSession] = useState<string | null>(null);
  const [terminatingAll, setTerminatingAll] = useState(false);
  const [liftingBan, setLiftingBan] = useState<number | null>(null);
  const [banningSession, setBanningSession] = useState<string | null>(null);

  // Modal states
  const [terminateAllConfirm, setTerminateAllConfirm] = useState(false);
  const [terminateAllError, setTerminateAllError] = useState<ChangeFailure | null>(null);
  const [banConfirm, setBanConfirm] = useState<{
    sessionId: string;
    reason: string;
    error?: ChangeFailure;
  } | null>(null);
  const [liftBanConfirm, setLiftBanConfirm] = useState<BannedPrefillUserDto | null>(null);
  const [liftBanError, setLiftBanError] = useState<ChangeFailure | null>(null);
  const shownLiftBan = useHeldValue(liftBanConfirm);

  // Prefill history states
  const [expandedHistory, setExpandedHistory] = useState<Set<string>>(new Set());
  const [historyData, setHistoryData] = useState<Record<string, PrefillHistoryEntryDto[]>>({});
  const [loadingHistory, setLoadingHistory] = useState<Set<string>>(new Set());
  const [historyPage, setHistoryPage] = useState<Record<string, number>>({});

  // Mount, a page or filter change, reconnect, SignalR events and the actions each start a read of
  // these lists; only the newest read of each one writes, so an older page or failure never lands
  // over a newer answer.
  const sessionsRequestRef = useRef(0);
  const bansRequestRef = useRef(0);
  const persistentRequestRef = useRef(0);
  // Each history read takes the next number for its session, and only the newest read of a session
  // stores or reports, so a read that started before a run's last save never replaces the read after it.
  const newestHistoryReadRef = useRef<Map<string, number>>(new Map());
  // Live create and update events counted per session, so a list read that started before a push
  // keeps the pushed row instead of its own older one.
  const sessionPushesRef = useRef<Map<string, number>>(new Map());
  // Sessions whose history event arrived since the last refresh, and sessions whose last read failed.
  const pendingHistoryRef = useRef(new Set<string>());
  const failingHistoryRef = useRef(new Set<string>());
  const { getRefreshInterval } = useRefreshRate();
  const scheduleHistoryRefresh = useRefreshThrottle(getRefreshInterval);

  // Reads still open when the section closes store nothing and report nothing.
  useEffect(() => {
    const newestReads = newestHistoryReadRef.current;
    return () => newestReads.clear();
  }, []);

  // A read that a newer read has passed never replaces a session's history, but it fills a session
  // that has none, so a newer read that fails does not leave an expanded row empty. A section that
  // closed cleared the reads and stores nothing. An answer also ends the session's run of failures.
  const storeHistory = useCallback(
    (sessionId: string, read: number, history: PrefillHistoryEntryDto[]) => {
      const newest = newestHistoryReadRef.current.get(sessionId);
      if (newest === undefined) return;
      failingHistoryRef.current.delete(sessionId);
      setHistoryData((prev) =>
        newest === read || !prev[sessionId] ? { ...prev, [sessionId]: history } : prev
      );
    },
    []
  );

  // A session keeps its loading mark until the newest read of it ends, whichever path started that
  // read, so an older read that ends first does not turn the row into "No prefill history yet".
  const finishHistoryRead = useCallback((sessionId: string, read: number) => {
    if (newestHistoryReadRef.current.get(sessionId) !== read) return;
    setLoadingHistory((prev) => {
      const next = new Set(prev);
      next.delete(sessionId);
      return next;
    });
  }, []);

  // Load sessions and pre-fetch history
  const loadSessions = useCallback(async () => {
    const request = ++sessionsRequestRef.current;
    // Mock mode has no prefill container behind it, so the list stays empty rather than showing a
    // real machine's sessions, bans and cache route.
    if (mockMode) {
      setSessions([]);
      setAnsweredFilters(null);
      setActiveSessions([]);
      setTotalCount(0);
      // Nothing real was read, so leaving mock mode shows the loading rows until the list lands.
      setHasLoadedSessions(false);
      setLoadingSessions(false);
      return;
    }
    setLoadingSessions(true);
    const pushesAtStart = snapshotSessionPushes(sessionPushesRef.current);
    let readsLastPage = false;
    try {
      const [sessionsRes, activeRes] = await Promise.all([
        ApiService.getPrefillSessions(
          page,
          pageSize,
          statusFilter || undefined,
          platformFilter === 'all' ? undefined : platformFilter
        ),
        ApiService.getActivePrefillSessions()
      ]);
      if (request !== sessionsRequestRef.current) return;
      // The list got shorter than the page asked for. The page change reads the last page, and the
      // rows and the loading mark stay until that answer, so the list is not called empty.
      const lastPage = Math.max(1, Math.ceil(sessionsRes.totalCount / pageSize));
      if (page > lastPage) {
        readsLastPage = true;
        setPage(lastPage);
        return;
      }
      setSessionsError(null);
      setSessions(sessionsRes.sessions);
      setAnsweredFilters({ status: statusFilter, platform: platformFilter });
      setTotalCount(sessionsRes.totalCount);
      // A row pushed during the read is newer than the answer, and a session created during the
      // read is missing from it; a row the answer leaves out that nothing pushed has ended.
      setActiveSessions((prev) => {
        const pushed = pushedSessionsSince(prev, sessionPushesRef.current, pushesAtStart);
        return [
          ...overlayPushedSessions(activeRes, pushed),
          ...pushed.filter((p) => !activeRes.some((s) => s.id === p.id))
        ];
      });
      setCacheRoute({
        ip: sessionsRes.lastPrefillCacheIp ?? null,
        source: sessionsRes.lastPrefillCacheIpSource ?? null
      });
      setHasLoadedSessions(true);

      // Pre-fetch history for all sessions
      const historySessionIds = [
        ...sessionsRes.sessions.map((session) => session.sessionId),
        ...activeRes.map((session) => session.id)
      ];
      const historyReads = historySessionIds.map((sessionId) => {
        const read = (newestHistoryReadRef.current.get(sessionId) ?? 0) + 1;
        newestHistoryReadRef.current.set(sessionId, read);
        return read;
      });
      // A failed read keeps the session's last confirmed history, or leaves it absent so that
      // expanding the row fetches it, instead of recording an empty history.
      Promise.allSettled(
        historySessionIds.map((sessionId) => ApiService.getPrefillSessionHistory(sessionId))
      ).then((results) => {
        // A newer load reads the same sessions again, so only its answers are kept.
        if (request === sessionsRequestRef.current) {
          results.forEach((result, index) => {
            if (result.status === 'fulfilled') {
              storeHistory(historySessionIds[index], historyReads[index], result.value);
            }
          });
        }
        historySessionIds.forEach((sessionId, index) =>
          finishHistoryRead(sessionId, historyReads[index])
        );
      });
    } catch (error) {
      if (request !== sessionsRequestRef.current) return;
      setSessionsError(getErrorMessage(error));
    } finally {
      if (request === sessionsRequestRef.current && !readsLastPage) setLoadingSessions(false);
    }
  }, [mockMode, page, pageSize, statusFilter, platformFilter, storeHistory, finishHistoryRead]);

  // Load bans
  const loadBans = useCallback(async () => {
    const request = ++bansRequestRef.current;
    if (mockMode || sessionType === 'user') {
      setBans([]);
      setLoadingBans(false);
      return;
    }
    setLoadingBans(true);
    try {
      // Always fetch full ban list so toggling the filter doesn't trigger reloads.
      const bansRes = await ApiService.getPrefillBans(true);
      if (request !== bansRequestRef.current) return;
      setBansError(null);
      setBans(bansRes);
      setHasLoadedBans(true);
    } catch (error) {
      if (request !== bansRequestRef.current) return;
      setBansError(getErrorMessage(error));
    } finally {
      if (request === bansRequestRef.current) setLoadingBans(false);
    }
  }, [mockMode, sessionType]);

  // Load persistent containers (system-owned; separate list from guest live sessions) together
  // with the schedules they run, so a row and its schedule count land in the same render.
  const loadPersistentContainers = useCallback(async () => {
    const request = ++persistentRequestRef.current;
    if (mockMode) {
      setPersistentContainers([]);
      setLoadingPersistent(false);
      return;
    }
    setLoadingPersistent(true);
    try {
      const [containers, config] = await Promise.all([
        ApiService.getPersistentPrefillContainers(),
        ApiService.getScheduledPrefillConfig()
      ]);
      if (request !== persistentRequestRef.current) return;
      setPersistentError(null);
      setPersistentContainers(containers);
      setScheduledPrefillConfig(config);
    } catch (error) {
      if (request !== persistentRequestRef.current) return;
      setPersistentError(getErrorMessage(error));
    } finally {
      if (request === persistentRequestRef.current) setLoadingPersistent(false);
    }
  }, [mockMode]);

  // Load prefill history for a session
  const loadHistory = useCallback(
    async (sessionId: string) => {
      setLoadingHistory((prev) => new Set(prev).add(sessionId));
      const read = (newestHistoryReadRef.current.get(sessionId) ?? 0) + 1;
      newestHistoryReadRef.current.set(sessionId, read);
      try {
        const history = await ApiService.getPrefillSessionHistory(sessionId);
        storeHistory(sessionId, read, history);
      } catch (error) {
        if (newestHistoryReadRef.current.get(sessionId) !== read) return;
        onError(t('management.prefillSessions.errors.loadHistory'), error);
        // The row closes rather than show an empty history, and the next expand fetches again.
        setExpandedHistory((prev) => {
          const next = new Set(prev);
          next.delete(sessionId);
          return next;
        });
      } finally {
        finishHistoryRead(sessionId, read);
      }
    },
    [onError, t, storeHistory, finishHistoryRead]
  );

  // Toggle history expansion
  const toggleHistory = useCallback(
    (sessionId: string) => {
      setExpandedHistory((prev) => {
        const next = new Set(prev);
        if (next.has(sessionId)) {
          next.delete(sessionId);
        } else {
          next.add(sessionId);
          if (!historyData[sessionId]) {
            loadHistory(sessionId);
          }
        }
        return next;
      });
    },
    [historyData, loadHistory]
  );

  // Initial load
  useEffect(() => {
    loadSessions();
  }, [loadSessions]);

  // Recover a stale snapshot after a reconnect: a session change/completion event can be
  // missed while the socket is down, so resync the sessions view whenever the connection returns.
  // The bans list reloads too, since a read that failed during the outage has no other retry.
  useReconnectRefetch(isConnected, () => {
    loadSessions();
    loadBans();
  });

  useEffect(() => {
    loadBans();
  }, [loadBans]);

  useEffect(() => {
    loadPersistentContainers();
  }, [loadPersistentContainers]);

  // Live-update the persistent containers list on relevant daemon/auth SignalR events
  // (purpose-built hook, shared with the Schedules persistent card — drops in cleanly here
  // since it only depends on the global SignalR + refresh-rate contexts, not page-specific state).
  usePersistentPrefillContainerSignalR({ enabled: true, onRefresh: loadPersistentContainers });

  // SignalR subscriptions
  useEffect(() => {
    const handleSessionCreated = (session: DaemonSessionCreatedEvent) => {
      // Started before the push is counted, so an answer that lacks the session keeps its live row.
      void loadSessions();
      recordSessionPush(sessionPushesRef.current, session.id);
      setActiveSessions((prev) => {
        if (prev.some((s) => s.id === session.id)) return prev;
        return [...prev, session as DaemonSessionDto];
      });
    };

    const handleSessionUpdated = (session: DaemonSessionUpdatedEvent) => {
      recordSessionPush(sessionPushesRef.current, session.id);
      setActiveSessions((prev) =>
        prev.map((s) => (s.id === session.id ? (session as DaemonSessionDto) : s))
      );
    };

    const handleSessionTerminated = (event: DaemonSessionTerminatedEvent) => {
      setActiveSessions((prev) => prev.filter((s) => s.id !== event.sessionId));
      void loadSessions();
    };

    const handlePrefillHistoryUpdated = (event: PrefillHistoryUpdatedEvent) => {
      // A running prefill sends this event on every progress pass; the reads follow the user's refresh
      // rate like every other live surface, and each session waiting at that moment is read once.
      pendingHistoryRef.current.add(event.sessionId);
      scheduleHistoryRefresh(() => {
        const sessionIds = [...pendingHistoryRef.current];
        pendingHistoryRef.current.clear();
        for (const sessionId of sessionIds) {
          const read = (newestHistoryReadRef.current.get(sessionId) ?? 0) + 1;
          newestHistoryReadRef.current.set(sessionId, read);
          ApiService.getPrefillSessionHistory(sessionId)
            .then(
              (history) => storeHistory(sessionId, read, history),
              (error: unknown) => {
                // One notice per run of failed reads of a session; the next read that answers clears it.
                if (
                  newestHistoryReadRef.current.get(sessionId) !== read ||
                  failingHistoryRef.current.has(sessionId)
                )
                  return;
                failingHistoryRef.current.add(sessionId);
                onError(t('management.prefillSessions.errors.loadHistory'), error);
              }
            )
            .finally(() => finishHistoryRead(sessionId, read));
        }
      });
    };

    // A reset sends no event of these tables' own, and a failed one can still have committed its
    // delete, so both endings read the lists again.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (event.status !== 'completed' && !failedResetIncludes(event, SHOWN_TABLES)) return;
      void loadSessions();
      void loadBans();
    };

    const handleBansChanged = () => {
      void loadBans();
    };

    on('PrefillBansChanged', handleBansChanged);
    on('DatabaseResetProgress', handleDatabaseResetProgress);
    on('DaemonSessionCreated', handleSessionCreated);
    on('DaemonSessionUpdated', handleSessionUpdated);
    on('DaemonSessionTerminated', handleSessionTerminated);
    on('PrefillHistoryUpdated', handlePrefillHistoryUpdated);
    on('EpicDaemonSessionCreated', handleSessionCreated);
    on('EpicDaemonSessionUpdated', handleSessionUpdated);
    on('EpicDaemonSessionTerminated', handleSessionTerminated);
    on('EpicPrefillHistoryUpdated', handlePrefillHistoryUpdated);
    on('BattleNetDaemonSessionCreated', handleSessionCreated);
    on('BattleNetDaemonSessionUpdated', handleSessionUpdated);
    on('BattleNetDaemonSessionTerminated', handleSessionTerminated);
    on('BattleNetPrefillHistoryUpdated', handlePrefillHistoryUpdated);
    on('RiotDaemonSessionCreated', handleSessionCreated);
    on('RiotDaemonSessionUpdated', handleSessionUpdated);
    on('RiotDaemonSessionTerminated', handleSessionTerminated);
    on('RiotPrefillHistoryUpdated', handlePrefillHistoryUpdated);
    on('XboxDaemonSessionCreated', handleSessionCreated);
    on('XboxDaemonSessionUpdated', handleSessionUpdated);
    on('XboxDaemonSessionTerminated', handleSessionTerminated);
    on('XboxPrefillHistoryUpdated', handlePrefillHistoryUpdated);

    return () => {
      off('PrefillBansChanged', handleBansChanged);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
      off('DaemonSessionCreated', handleSessionCreated);
      off('DaemonSessionUpdated', handleSessionUpdated);
      off('DaemonSessionTerminated', handleSessionTerminated);
      off('PrefillHistoryUpdated', handlePrefillHistoryUpdated);
      off('EpicDaemonSessionCreated', handleSessionCreated);
      off('EpicDaemonSessionUpdated', handleSessionUpdated);
      off('EpicDaemonSessionTerminated', handleSessionTerminated);
      off('EpicPrefillHistoryUpdated', handlePrefillHistoryUpdated);
      off('BattleNetDaemonSessionCreated', handleSessionCreated);
      off('BattleNetDaemonSessionUpdated', handleSessionUpdated);
      off('BattleNetDaemonSessionTerminated', handleSessionTerminated);
      off('BattleNetPrefillHistoryUpdated', handlePrefillHistoryUpdated);
      off('RiotDaemonSessionCreated', handleSessionCreated);
      off('RiotDaemonSessionUpdated', handleSessionUpdated);
      off('RiotDaemonSessionTerminated', handleSessionTerminated);
      off('RiotPrefillHistoryUpdated', handlePrefillHistoryUpdated);
      off('XboxDaemonSessionCreated', handleSessionCreated);
      off('XboxDaemonSessionUpdated', handleSessionUpdated);
      off('XboxDaemonSessionTerminated', handleSessionTerminated);
      off('XboxPrefillHistoryUpdated', handlePrefillHistoryUpdated);
    };
  }, [
    on,
    off,
    loadSessions,
    loadBans,
    scheduleHistoryRefresh,
    onError,
    t,
    storeHistory,
    finishHistoryRead
  ]);

  // Action handlers
  const handleTerminateSession = async (sessionId: string) => {
    setTerminatingSession(sessionId);
    try {
      await ApiService.terminatePrefillSession(sessionId, 'Terminated by admin');
      onSuccess(t('management.prefillSessions.actions.terminateSession'));
    } catch (error: unknown) {
      if (isUnansweredError(error))
        onError(
          t('management.prefillSessions.tooltips.terminateSession'),
          t('common.errors.changeNoAnswer')
        );
      else onError(t('management.prefillSessions.errors.terminateSession'), error);
    } finally {
      await loadSessions();
      setTerminatingSession(null);
    }
  };

  const handleTerminateAll = async () => {
    setTerminatingAll(true);
    try {
      const result = await ApiService.terminateAllPrefillSessions('Bulk termination by admin');
      onSuccess(t('management.prefillSessions.terminatedCount', { count: result.count }));
      setTerminateAllConfirm(false);
    } catch (error: unknown) {
      setTerminateAllError(
        failedWith(changeFailure(t('management.prefillSessions.errors.terminateAll'), error))
      );
    } finally {
      await loadSessions();
      setTerminatingAll(false);
    }
  };

  const handleBanBySession = async () => {
    if (!banConfirm) return;
    setBanningSession(banConfirm.sessionId);
    try {
      await ApiService.banPrefillUserBySession(
        banConfirm.sessionId,
        banConfirm.reason || undefined
      );
      onSuccess(t('management.prefillSessions.actions.banUser'));
      setBanConfirm(null);
    } catch (error: unknown) {
      const fail = failedWith(changeFailure(t('management.prefillSessions.errors.banUser'), error));
      setBanConfirm((open) => open && { ...open, error: fail(open.error ?? null) });
    } finally {
      await Promise.all([loadSessions(), loadBans()]);
      setBanningSession(null);
    }
  };

  const handleLiftBan = async (banId: number) => {
    setLiftingBan(banId);
    try {
      await ApiService.liftPrefillBan(banId);
      onSuccess(t('management.prefillSessions.actions.liftBan'));
      setLiftBanConfirm(null);
    } catch (error) {
      setLiftBanError(
        failedWith(changeFailure(t('management.prefillSessions.errors.liftBan'), error))
      );
    } finally {
      // The dialog does not stay locked on the ban-list read.
      void loadBans();
      setLiftingBan(null);
    }
  };

  // Persistent containers are system-owned and shown in their own section below; a running
  // persistent container must not also appear (unlabeled) among the guest Live Sessions.
  const guestActiveSessions = useMemo(
    () => activeSessions.filter((s) => !s.isPersistent),
    [activeSessions]
  );

  const totalPages = Math.ceil(totalCount / pageSize);
  const activeBansCount = bans.filter((b) => b.isActive).length;
  const visibleBans = useMemo(
    () => (includeLifted ? bans : bans.filter((b) => b.isActive)),
    [bans, includeLifted]
  );
  const hasVisibleBans = visibleBans.length > 0;

  const handleRefreshAll = () => {
    loadSessions();
    loadBans();
    loadPersistentContainers();
  };

  const isRefreshing = loadingSessions || loadingBans || loadingPersistent;

  const liveSessionsHelpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.prefillSessions.help.liveSessionsTitle')}>
        {t('management.prefillSessions.liveSessionsSummary')}
      </HelpSection>
    </HelpPopover>
  );

  const persistentSessionsHelpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.prefillSessions.persistentSessions.help.aboutTitle')}>
        {t('management.prefillSessions.persistentSessions.summary')}
      </HelpSection>
    </HelpPopover>
  );

  const historyHelpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.prefillSessions.help.historyTitle')}>
        {t('management.prefillSessions.historySummary')}
      </HelpSection>
    </HelpPopover>
  );

  const bannedUsersHelpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.prefillSessions.bannedUsers.help.aboutTitle')}>
        {t('management.prefillSessions.bannedUsers.summary')}
      </HelpSection>
    </HelpPopover>
  );

  const liveLoading = (
    <LoadingState message={t('management.prefillSessions.loadingSessions')} shape="rows" rows={4} />
  );
  const persistentLoading = (
    <LoadingState
      message={t('management.prefillSessions.persistentSessions.loading')}
      shape="rows"
      rows={3}
    />
  );
  const historyLoading = (
    <LoadingState message={t('management.prefillSessions.loading')} shape="rows" rows={5} />
  );
  const bansLoading = (
    <LoadingState
      message={t('management.prefillSessions.bannedUsers.loadingBans')}
      shape="rows"
      rows={3}
    />
  );

  const liveErrorBlock = sessionsError && (
    <ErrorBlock
      title={t('management.prefillSessions.errors.loadSessions')}
      message={sessionsError}
      retryLabel={t('common.retry')}
      onRetry={loadSessions}
      retrying={loadingSessions}
      className="mb-4 last:mb-0"
    />
  );
  const persistentErrorBlock = persistentError && (
    <ErrorBlock
      title={t('management.prefillSessions.persistentSessions.errors.load')}
      message={persistentError}
      retryLabel={t('common.retry')}
      onRetry={loadPersistentContainers}
      retrying={loadingPersistent}
      className="mb-4 last:mb-0"
    />
  );
  // Live Sessions and History come from one read, so while Live Sessions is open its box is the
  // one that reports the failure.
  const historyErrorBlock = sessionsError && !liveSessionsExpanded && (
    <ErrorBlock
      title={t('management.prefillSessions.errors.loadHistory')}
      message={sessionsError}
      retryLabel={t('common.retry')}
      onRetry={loadSessions}
      retrying={loadingSessions}
      className="mb-4 last:mb-0"
    />
  );
  const bansErrorBlock = bansError && (
    <ErrorBlock
      title={t('management.prefillSessions.errors.loadBans')}
      message={bansError}
      retryLabel={t('common.retry')}
      onRetry={loadBans}
      retrying={loadingBans}
      className="mb-4 last:mb-0"
    />
  );

  return (
    <TabPanel tabId="prefill-sessions" className="prefill-sessions-section">
      {/* ==================== SESSIONS ==================== */}
      <div className="mb-6 sm:mb-8">
        <GroupHeading
          label={t('management.sections.prefillSessions.groupSessions')}
          actions={<AccordionGroupToggle />}
        />

        {cacheRoute && (
          <p className="text-xs text-themed-muted mb-4">
            {cacheRoute.ip
              ? t('management.prefillSessions.cacheRoute.routesThrough', {
                  ip: cacheRoute.ip,
                  source: t(
                    `management.prefillSessions.cacheRoute.sources.${
                      CACHE_ROUTE_SOURCE_KEY[cacheRoute.source ?? ''] ?? 'unknown'
                    }`
                  )
                })
              : t('management.prefillSessions.cacheRoute.notDetermined')}
          </p>
        )}

        <div className="space-y-4">
          <AccordionSection
            title={t('management.prefillSessions.liveSessions')}
            titleAccessory={liveSessionsHelpAccessory}
            count={
              hasLoadedSessions && guestActiveSessions.length > 0
                ? guestActiveSessions.length
                : undefined
            }
            icon={Play}
            isExpanded={liveSessionsExpanded}
            onToggle={() => setLiveSessionsExpanded(!liveSessionsExpanded)}
            badge={
              <SectionHeaderActions>
                {sessionsError !== null && !liveSessionsExpanded && <SectionErrorChip />}
                <SectionActionsMenu label={t('management.actions.menuLabel')}>
                  {(close) => (
                    <>
                      <ActionMenuItem
                        icon={<RefreshCw className="w-3.5 h-3.5" />}
                        disabled={isRefreshing}
                        onClick={() => {
                          handleRefreshAll();
                          close();
                        }}
                      >
                        {t('common.refresh')}
                      </ActionMenuItem>
                      {isAdmin && guestActiveSessions.length > 0 && (
                        <>
                          <ActionMenuDivider />
                          <ActionMenuDangerItem
                            icon={<StopCircle className="w-3.5 h-3.5" />}
                            disabled={terminatingAll}
                            onClick={() => {
                              setTerminateAllError(null);
                              setTerminateAllConfirm(true);
                              close();
                            }}
                          >
                            {t('management.prefillSessions.endAll', {
                              count: guestActiveSessions.length
                            })}
                          </ActionMenuDangerItem>
                        </>
                      )}
                    </>
                  )}
                </SectionActionsMenu>
              </SectionHeaderActions>
            }
          >
            {loadingSessions && !hasLoadedSessions && !sessionsError ? (
              liveLoading
            ) : guestActiveSessions.length === 0 ? (
              <HeldHeight loading={liveLoading}>
                {liveErrorBlock || (
                  <EmptyState
                    icon={Container}
                    title={t('management.prefillSessions.noActiveSessions')}
                    subtitle={t('management.prefillSessions.noActiveSessionsDesc')}
                  />
                )}
              </HeldHeight>
            ) : (
              <>
                {liveErrorBlock}
                <div className="mgmt-list divided-list">
                  {guestActiveSessions.map((session) => (
                    <SessionCard
                      key={session.id}
                      session={session}
                      isLive={true}
                      isAdmin={isAdmin}
                      historyData={historyData[session.id] || []}
                      isHistoryExpanded={expandedHistory.has(session.id)}
                      isLoadingHistory={loadingHistory.has(session.id)}
                      onToggleHistory={() => toggleHistory(session.id)}
                      onTerminate={() => handleTerminateSession(session.id)}
                      onBan={
                        session.id
                          ? () => setBanConfirm({ sessionId: session.id, reason: '' })
                          : undefined
                      }
                      isTerminating={terminatingSession === session.id}
                      isBanning={banningSession === session.id}
                      historyPage={historyPage[session.id] || 1}
                      onHistoryPageChange={(p) =>
                        setHistoryPage((prev) => ({ ...prev, [session.id]: p }))
                      }
                    />
                  ))}
                </div>
              </>
            )}
          </AccordionSection>

          <AccordionSection
            title={t('management.prefillSessions.persistentSessions.title')}
            titleAccessory={persistentSessionsHelpAccessory}
            icon={Server}
            isExpanded={persistentExpanded}
            onToggle={() => setPersistentExpanded(!persistentExpanded)}
            badge={
              persistentError !== null && !persistentExpanded ? <SectionErrorChip /> : undefined
            }
          >
            {loadingPersistent && persistentContainers.length === 0 && !persistentError ? (
              persistentLoading
            ) : persistentContainers.length === 0 ? (
              <HeldHeight loading={persistentLoading}>
                {persistentErrorBlock || (
                  <EmptyState
                    icon={Server}
                    title={t('management.prefillSessions.persistentSessions.noContainers')}
                    subtitle={
                      isAdmin
                        ? t('management.prefillSessions.persistentSessions.noContainersDesc')
                        : undefined
                    }
                  />
                )}
              </HeldHeight>
            ) : (
              <>
                {persistentErrorBlock}
                <div className="mgmt-list divided-list">
                  {persistentContainers.map((container) => (
                    <PersistentContainerCard
                      key={container.sessionId}
                      container={container}
                      schedules={persistentContainerSchedules(
                        scheduledPrefillConfig,
                        container.service
                      )}
                    />
                  ))}
                </div>
              </>
            )}
          </AccordionSection>
        </div>
      </div>

      {/* ==================== HISTORY ==================== */}
      <div>
        <GroupHeading label={t('management.sections.prefillSessions.groupHistory')} />

        <div className="space-y-4">
          <AccordionSection
            title={t('management.prefillSessions.sessionHistory')}
            titleAccessory={historyHelpAccessory}
            icon={Clock}
            isExpanded={historyExpanded}
            onToggle={() => setHistoryExpanded(!historyExpanded)}
            badge={sessionsError !== null && !historyExpanded ? <SectionErrorChip /> : undefined}
          >
            <div className="prefill-history-filters">
              <EnhancedDropdown
                variant="button"
                options={
                  [
                    { value: '', label: t('management.prefillSessions.statusFilters.all') },
                    {
                      value: 'Active',
                      label: t('management.prefillSessions.statusFilters.active')
                    },
                    {
                      value: 'Canceled',
                      label: t('status.words.canceled')
                    },
                    {
                      value: 'Orphaned',
                      label: t('management.prefillSessions.statusFilters.orphaned')
                    },
                    {
                      value: 'Cleaned',
                      label: t('management.prefillSessions.statusFilters.cleaned')
                    }
                  ] as DropdownOption[]
                }
                value={statusFilter}
                onChange={(value: string) => {
                  // Dropdown values are fixed to '' | 'Active' | 'Canceled' | 'Orphaned' | 'Cleaned'
                  // (see options above) - narrow to PrefillSessionStatus for the typed state setter.
                  setStatusFilter(value as PrefillSessionStatus | '');
                  setPage(1);
                }}
                placeholder={t('management.prefillSessions.statusFilters.all')}
                className="prefill-filter-status"
                dropdownWidth="140px"
              />
              <EnhancedDropdown
                variant="button"
                options={
                  [
                    { value: 'all', label: t('management.prefillSessions.platformFilters.all') },
                    {
                      value: 'Steam',
                      label: t('management.prefillSessions.platformFilters.steam')
                    },
                    {
                      value: 'Epic',
                      label: t('management.prefillSessions.platformFilters.epic')
                    },
                    {
                      value: 'BattleNet',
                      label: t('management.prefillSessions.platformFilters.battlenet')
                    },
                    {
                      value: 'Riot',
                      label: t('management.prefillSessions.platformFilters.riot')
                    },
                    { value: 'Xbox', label: t('management.prefillSessions.platformFilters.xbox') }
                  ] as DropdownOption[]
                }
                value={platformFilter}
                onChange={(value: string) => {
                  setPlatformFilter(value);
                  setPage(1);
                }}
                placeholder={t('management.prefillSessions.platformFilters.all')}
                className="prefill-filter-platform"
                dropdownWidth="140px"
              />
            </div>
            {!sessionsError &&
            ((loadingSessions && !hasLoadedSessions) ||
              (sessions.length === 0 &&
                !mockMode &&
                (answeredFilters?.status !== statusFilter ||
                  answeredFilters.platform !== platformFilter))) ? (
              historyLoading
            ) : sessions.length === 0 ? (
              <HeldHeight loading={historyLoading}>
                {sessionsError ? (
                  historyErrorBlock ||
                  (!connectionLost && (
                    <EmptyState
                      variant="text"
                      title={t('management.prefillSessions.errors.loadHistory')}
                    />
                  ))
                ) : (
                  <EmptyState
                    icon={Clock}
                    title={t('management.prefillSessions.noSessionsFound')}
                    subtitle={t('management.prefillSessions.noSessionsFoundDesc')}
                  />
                )}
              </HeldHeight>
            ) : (
              <>
                {historyErrorBlock}
                <div className="mgmt-list divided-list">
                  {sessions.map((session) => (
                    <SessionCard
                      key={session.id}
                      session={session}
                      isLive={session.isLive}
                      isAdmin={isAdmin}
                      historyData={historyData[session.sessionId] || []}
                      isHistoryExpanded={expandedHistory.has(session.sessionId)}
                      isLoadingHistory={loadingHistory.has(session.sessionId)}
                      onToggleHistory={() => toggleHistory(session.sessionId)}
                      onTerminate={
                        session.isLive && !session.isPersistent
                          ? () => handleTerminateSession(session.sessionId)
                          : undefined
                      }
                      onBan={
                        session.isLive && !session.isPersistent && session.sessionId
                          ? () => setBanConfirm({ sessionId: session.sessionId, reason: '' })
                          : undefined
                      }
                      isTerminating={terminatingSession === session.sessionId}
                      isBanning={banningSession === session.sessionId}
                      historyPage={historyPage[session.sessionId] || 1}
                      onHistoryPageChange={(p) =>
                        setHistoryPage((prev) => ({ ...prev, [session.sessionId]: p }))
                      }
                    />
                  ))}
                </div>

                {totalPages > 1 && (
                  <div className="prefill-pagination">
                    <Pagination
                      currentPage={page}
                      totalPages={totalPages}
                      totalItems={totalCount}
                      itemsPerPage={pageSize}
                      onPageChange={setPage}
                      itemLabel={t('management.prefillSessions.labels.sessions')}
                    />
                  </div>
                )}
              </>
            )}
          </AccordionSection>

          {bansVisible && (
            <AccordionSection
              title={t('management.prefillSessions.bannedUsers.title')}
              titleAccessory={bannedUsersHelpAccessory}
              count={hasLoadedBans && activeBansCount > 0 ? activeBansCount : undefined}
              icon={Ban}
              isExpanded={bansExpanded}
              onToggle={() => setBansExpanded(!bansExpanded)}
              badge={
                <SectionHeaderActions>
                  {bansError !== null && !bansExpanded && <SectionErrorChip />}
                  {/* h-10 matches the accordion's own chevron/badge-slot height (see Session
                      History's EnhancedDropdown pair above) - Checkbox has no explicit height of
                      its own, so without this it renders far shorter than the 40px chevron next
                      to it in the same header row. */}
                  <div className="flex items-center h-10">
                    <Checkbox
                      label={t('management.prefillSessions.bannedUsers.showLifted')}
                      checked={includeLifted}
                      onChange={(e) => setIncludeLifted(e.target.checked)}
                    />
                  </div>
                </SectionHeaderActions>
              }
            >
              {loadingBans && !hasVisibleBans && !bansError ? (
                bansLoading
              ) : !hasVisibleBans ? (
                <HeldHeight loading={bansLoading}>
                  {bansErrorBlock || (
                    <EmptyState
                      icon={Shield}
                      title={t('management.prefillSessions.bannedUsers.noBannedUsers')}
                      subtitle={
                        isAdmin && !mockMode
                          ? t('management.prefillSessions.bannedUsers.noBannedUsersDesc')
                          : undefined
                      }
                    />
                  )}
                </HeldHeight>
              ) : (
                <>
                  {bansErrorBlock}
                  <div
                    className={`mgmt-list divided-list ${loadingBans ? 'opacity-60 pointer-events-none' : ''}`}
                  >
                    {visibleBans.map((ban) => (
                      <BannedUserCard
                        key={ban.id}
                        ban={ban}
                        isAdmin={isAdmin}
                        onLiftBan={() => {
                          setLiftBanError(null);
                          setLiftBanConfirm(ban);
                        }}
                        isLifting={liftingBan === ban.id}
                      />
                    ))}
                  </div>
                </>
              )}
            </AccordionSection>
          )}
        </div>
      </div>

      {/* Terminate All Confirmation Modal */}
      <ConfirmationModal
        opened={terminateAllConfirm}
        onClose={() => setTerminateAllConfirm(false)}
        onConfirm={handleTerminateAll}
        title={t('management.prefillSessions.modals.terminateAll.title')}
        confirmLabel={t('management.prefillSessions.modals.terminateAll.confirm')}
        loading={terminatingAll}
      >
        <p className="text-themed-secondary">
          {t('management.prefillSessions.modals.terminateAll.message', {
            count: guestActiveSessions.length
          })}
        </p>
        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('management.prefillSessions.modals.terminateAll.warning')}</p>
        </Alert>
        {terminateAllError !== null && (
          <Alert
            key={terminateAllError.attempt}
            color="error"
            icon={null}
            title={terminateAllError.title}
          >
            {terminateAllError.text}
          </Alert>
        )}
      </ConfirmationModal>

      {/* Ban Confirmation Modal */}
      <ConfirmationModal
        opened={banConfirm !== null}
        onClose={() => setBanConfirm(null)}
        onConfirm={handleBanBySession}
        title={t('management.prefillSessions.modals.ban.title')}
        icon={<Ban className="w-6 h-6 text-themed-error" />}
        confirmLabel={t('management.prefillSessions.modals.ban.confirm')}
        loading={banningSession !== null}
      >
        <p className="text-themed-secondary">
          {t('management.prefillSessions.modals.ban.message')}
        </p>
        <div>
          <label className="block text-sm font-medium text-themed-secondary mb-1">
            {t('management.prefillSessions.modals.ban.reasonLabel')}
          </label>
          <input
            {...noAutofill}
            type="text"
            value={banConfirm?.reason || ''}
            onChange={(e) => banConfirm && setBanConfirm({ ...banConfirm, reason: e.target.value })}
            readOnly={banningSession !== null}
            placeholder={t('management.prefillSessions.modals.ban.reasonPlaceholder')}
            className="focus-ring prefill-input"
          />
        </div>
        {banConfirm?.error && (
          <Alert
            key={banConfirm.error.attempt}
            color="error"
            icon={null}
            title={banConfirm.error.title}
          >
            {banConfirm.error.text}
          </Alert>
        )}
        <Alert color="error" icon={null}>
          <p className="text-sm">{t('management.prefillSessions.modals.ban.warning')}</p>
        </Alert>
      </ConfirmationModal>

      {/* Lift Ban Confirmation Modal - a shield rather than a warning, since restoring access is
          the one non-destructive confirmation on this card. */}
      <ConfirmationModal
        opened={liftBanConfirm !== null}
        onClose={() => setLiftBanConfirm(null)}
        onConfirm={() => {
          if (liftBanConfirm) {
            void handleLiftBan(liftBanConfirm.id);
          }
        }}
        title={t('management.prefillSessions.modals.liftBan.title')}
        icon={<Shield className="w-6 h-6 text-themed-primary" />}
        confirmLabel={t('management.prefillSessions.modals.liftBan.confirm')}
        confirmColor="blue"
        loading={liftingBan !== null}
      >
        <p className="text-themed-secondary">
          {t('management.prefillSessions.modals.liftBan.message')}
        </p>
        {shownLiftBan && (
          <div className="p-3 rounded-lg bg-themed-tertiary">
            <div className="text-sm">
              <span className="font-mono text-themed-primary">
                {shownLiftBan.username === undefined
                  ? t('management.prefillSessions.bannedUsers.unknown')
                  : shownLiftBan.username}
              </span>
              {shownLiftBan.banReason && (
                <div className="mt-2 text-themed-muted">
                  {t('management.prefillSessions.bannedUsers.reason', {
                    reason: shownLiftBan.banReason
                  })}
                </div>
              )}
            </div>
          </div>
        )}
        {liftBanError !== null && (
          <Alert key={liftBanError.attempt} color="error" icon={null} title={liftBanError.title}>
            {liftBanError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </TabPanel>
  );
};

export default PrefillSessionsSection;
