import React, { useState, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import TimeFilter from '../common/TimeFilter';
import RefreshRateSelector from '../common/RefreshRateSelector';
import TimezoneSelector from '../common/TimezoneSelector';
import LanguageSelector from '../common/LanguageSelector';
import GitHubProjectsDropdown from '../common/GitHubProjectsDropdown';
import ThemePreviewBanner from '../ui/ThemePreviewBanner';
import { Tooltip } from '@components/ui/Tooltip';
import Badge from '@components/ui/Badge';
import LancacheIcon from '../ui/LancacheIcon';
import LoadingSpinner from '../common/LoadingSpinner';
import StatusDot from '../common/StatusDot';
import { useMockMode } from '@contexts/useMockMode';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type {
  DaemonSessionCreatedEvent,
  DaemonSessionTerminatedEvent,
  DaemonSessionUpdatedEvent
} from '@contexts/SignalRContext/types';
import { useAuth } from '@contexts/useAuth';
import { useStats } from '@contexts/DashboardDataContext/hooks';
import { useLoadLifecycle } from '@hooks/useLoadLifecycle';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import ApiService, { type DaemonSessionDto } from '@services/api.service';
import type { DaemonSessionHealth } from '@/types/operations';
import { PERSISTENT_PREFILL_SERVICES } from '@components/features/prefill/persistentPrefillConstants';
import { getEventName } from '@components/features/prefill/hooks/prefillConstants';
import {
  getPersistentPrefillSessionUpdatedEvent,
  persistentPrefillServiceToEventKey
} from '@components/features/management/schedules/scheduled-prefill/persistentPrefillSignalREvents';
import {
  overlayPushedSessions,
  pushedSessionsSince,
  recordSessionPush,
  snapshotSessionPushes
} from '@components/features/prefill/hooks/sessionPushOrder';
import { formatSessionTimeRemaining } from '@utils/timeFormatters';
import { CONNECTION_LEVEL, type StatusDotLevel } from '@utils/statusVariant';

type UnhealthyDaemonSession = DaemonSessionDto & {
  health: Exclude<DaemonSessionHealth, 'Running'>;
};

const PREFILL_CREATED_EVENTS = PERSISTENT_PREFILL_SERVICES.map(({ service }) =>
  getEventName('DaemonSessionCreated', persistentPrefillServiceToEventKey(service))
);
const PREFILL_UPDATED_EVENTS = PERSISTENT_PREFILL_SERVICES.map(({ service }) =>
  getPersistentPrefillSessionUpdatedEvent(service)
);
const PREFILL_TERMINATED_EVENTS = PERSISTENT_PREFILL_SERVICES.map(({ service }) =>
  getEventName('DaemonSessionTerminated', persistentPrefillServiceToEventKey(service))
);

const PREFILL_HEALTH_ORDER: Record<Exclude<DaemonSessionHealth, 'Running'>, number> = {
  Failed: 0,
  Stalled: 1,
  NeedsSignIn: 2
};

const PREFILL_HEALTH_KEYS: Record<Exclude<DaemonSessionHealth, 'Running'>, string> = {
  Failed: 'status.prefillHealth.failed',
  Stalled: 'status.prefillHealth.stalled',
  NeedsSignIn: 'status.prefillHealth.needsSignIn'
};

function useHeaderPrefillHealth(enabled: boolean): {
  sessions: DaemonSessionDto[];
  loadFailed: boolean;
} {
  const { on, off, isConnected } = useSignalR();
  const [sessions, setSessions] = useState<DaemonSessionDto[]>([]);
  const sessionsRef = useRef<DaemonSessionDto[]>([]);
  const heldSessionsRef = useRef<Map<string, DaemonSessionDto>>(new Map());
  const sessionPushesRef = useRef<Map<string, number>>(new Map());
  const pushesAtStartRef = useRef<Map<string, number>>(new Map());
  const inFlightRef = useRef(false);
  const hasErrorRef = useRef(false);
  const enabledRef = useRef(enabled);
  enabledRef.current = enabled;

  const { load, error, reset } = useLoadLifecycle<DaemonSessionDto[]>({
    request: (signal) => ApiService.getActivePrefillSessions(signal),
    canLoad: () => enabledRef.current,
    onStarted: () => {
      inFlightRef.current = true;
      pushesAtStartRef.current = snapshotSessionPushes(sessionPushesRef.current);
    },
    onLoaded: (activeRes) => {
      hasErrorRef.current = false;
      const held = heldSessionsRef.current;
      const candidates = [
        ...Array.from(held.values()),
        ...sessionsRef.current.filter((session) => !held.has(session.id))
      ];
      const pushed = pushedSessionsSince(
        candidates,
        sessionPushesRef.current,
        pushesAtStartRef.current
      );
      const next = overlayPushedSessions(activeRes, pushed);
      held.clear();
      sessionsRef.current = next;
      setSessions(next);
    },
    onFailed: (_err, owned) => {
      if (owned) {
        hasErrorRef.current = true;
      }
    },
    onSettled: () => {
      inFlightRef.current = false;
    }
  });

  useEffect(() => {
    if (!enabled) {
      reset();
      inFlightRef.current = false;
      hasErrorRef.current = false;
      heldSessionsRef.current.clear();
      sessionsRef.current = [];
      setSessions([]);
      return;
    }
    void load(true);
  }, [enabled, load, reset]);

  useReconnectRefetch(isConnected, () => {
    if (enabledRef.current) {
      void load(true);
    }
  });

  useEffect(() => {
    if (!enabled) return;

    const handleSessionCreated = (session: DaemonSessionCreatedEvent) => {
      heldSessionsRef.current.set(session.id, session as DaemonSessionDto);
      recordSessionPush(sessionPushesRef.current, session.id);
      void load(true);
    };

    const handleSessionUpdated = (session: DaemonSessionUpdatedEvent) => {
      const inDrawn = sessionsRef.current.some((entry) => entry.id === session.id);
      if (inDrawn) {
        recordSessionPush(sessionPushesRef.current, session.id);
        const next = sessionsRef.current.map((entry) =>
          entry.id === session.id ? (session as DaemonSessionDto) : entry
        );
        sessionsRef.current = next;
        setSessions(next);
        return;
      }
      if (heldSessionsRef.current.has(session.id) || inFlightRef.current) {
        recordSessionPush(sessionPushesRef.current, session.id);
        heldSessionsRef.current.set(session.id, session as DaemonSessionDto);
        return;
      }
      if (hasErrorRef.current) {
        recordSessionPush(sessionPushesRef.current, session.id);
        heldSessionsRef.current.set(session.id, session as DaemonSessionDto);
        void load(true);
      }
    };

    const handleSessionTerminated = (event: DaemonSessionTerminatedEvent) => {
      const inDrawn = sessionsRef.current.some((entry) => entry.id === event.sessionId);
      const inHeld = heldSessionsRef.current.has(event.sessionId);
      if (!inDrawn && !inHeld) return;
      heldSessionsRef.current.delete(event.sessionId);
      if (inDrawn) {
        const next = sessionsRef.current.filter((entry) => entry.id !== event.sessionId);
        sessionsRef.current = next;
        setSessions(next);
      }
      void load(true);
    };

    for (const eventName of PREFILL_CREATED_EVENTS) on(eventName, handleSessionCreated);
    for (const eventName of PREFILL_UPDATED_EVENTS) on(eventName, handleSessionUpdated);
    for (const eventName of PREFILL_TERMINATED_EVENTS) on(eventName, handleSessionTerminated);

    return () => {
      for (const eventName of PREFILL_CREATED_EVENTS) off(eventName, handleSessionCreated);
      for (const eventName of PREFILL_UPDATED_EVENTS) off(eventName, handleSessionUpdated);
      for (const eventName of PREFILL_TERMINATED_EVENTS) off(eventName, handleSessionTerminated);
    };
  }, [enabled, on, off, load]);

  return { sessions, loadFailed: error !== null };
}

interface HeaderProps {
  title?: string;
  subtitle?: string;
}

const Header: React.FC<HeaderProps> = ({ title, subtitle }) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const { authMode, isAdmin, sessionExpiresAt } = useAuth();
  const { isRefreshing, dataStale } = useStats();
  const { connectionState } = useSignalR();
  // The badge reports the live socket. It used to follow the dashboard fetch, so a heavy operation
  // that pushed one batch read past its timeout showed "Disconnected" while every push still
  // arrived. Mock mode opens no socket and reads as connected, as that fetch did.
  const connectionStatus = mockMode ? 'connected' : connectionState;
  const showStaleData = connectionStatus === 'connected' && dataStale;
  const isGuestMode = authMode === 'guest';
  const [timeRemaining, setTimeRemaining] = useState<string | null>(null);
  const { sessions: prefillSessions, loadFailed: prefillLoadFailed } = useHeaderPrefillHealth(
    isAdmin && !mockMode
  );

  // Update countdown every 30 seconds for guest sessions
  useEffect(() => {
    if (!isGuestMode || !sessionExpiresAt) {
      setTimeRemaining(null);
      return;
    }

    setTimeRemaining(formatSessionTimeRemaining(sessionExpiresAt));
    const interval = setInterval(() => {
      setTimeRemaining(formatSessionTimeRemaining(sessionExpiresAt));
    }, 30_000);

    return () => clearInterval(interval);
  }, [isGuestMode, sessionExpiresAt]);

  const resolvedTitle = title ?? t('app.title');
  const resolvedSubtitle = subtitle ?? t('app.subtitle');

  const unhealthyPrefillSessions = prefillSessions
    .filter(
      (session): session is UnhealthyDaemonSession =>
        session.health === 'Failed' ||
        session.health === 'Stalled' ||
        session.health === 'NeedsSignIn'
    )
    .sort((a, b) => PREFILL_HEALTH_ORDER[a.health] - PREFILL_HEALTH_ORDER[b.health]);

  const prefillHealthEntries = unhealthyPrefillSessions.flatMap((session) => {
    const platformKey = session.platform?.toLowerCase();
    const serviceEntry = PERSISTENT_PREFILL_SERVICES.find(
      (item) => item.service.toLowerCase() === platformKey
    );
    if (!serviceEntry) return [];
    return [
      {
        id: session.id,
        line: t(PREFILL_HEALTH_KEYS[session.health], { service: t(serviceEntry.labelKey) })
      }
    ];
  });
  const prefillHealthLines = prefillHealthEntries.map((entry) => entry.line);

  // The list is sorted worst first, so the first session's health sets the dot.
  const prefillHealthTone =
    unhealthyPrefillSessions.length === 0
      ? null
      : CONNECTION_LEVEL[unhealthyPrefillSessions[0].health];

  const prefillHealthTooltip =
    prefillHealthEntries.length === 1 ? (
      prefillHealthEntries[0].line
    ) : (
      <div className="flex flex-col gap-0.5">
        {prefillHealthEntries.map((entry) => (
          <span key={entry.id}>{entry.line}</span>
        ))}
      </div>
    );

  const mobileStatusLines: string[] = [];
  const mobileTones: StatusDotLevel[] = [];
  if (showStaleData) {
    mobileStatusLines.push(t('status.staleDataTooltip'));
    mobileTones.push(CONNECTION_LEVEL.dataStale);
  }
  if (connectionStatus === 'disconnected') {
    mobileStatusLines.push(t('status.disconnectedTooltip'));
    mobileTones.push(CONNECTION_LEVEL.disconnected);
  }
  if (connectionStatus === 'reconnecting') {
    mobileStatusLines.push(t('status.reconnectingTooltip'));
    mobileTones.push(CONNECTION_LEVEL.reconnecting);
  }
  mobileStatusLines.push(...prefillHealthLines);
  if (prefillHealthTone) mobileTones.push(prefillHealthTone);
  if (prefillLoadFailed) {
    mobileStatusLines.push(t('status.prefillHealth.unknown'));
    mobileTones.push(CONNECTION_LEVEL.prefillLoadFailed);
  }

  // The phone draws one dot for every trouble above, so a red one outranks the amber ones.
  const mobileWorstTone = mobileTones.find((tone) => tone === 'error') ?? mobileTones[0] ?? null;

  return (
    <>
      <header className="border-b bg-themed-nav border-themed-nav">
        <div className="container mx-auto px-4">
          {/* Desktop: Single row layout */}
          <div className="hidden md:flex items-center justify-between h-16 min-w-0">
            <div className="flex items-center space-x-2 sm:space-x-3 min-w-0 flex-1">
              <div className="p-1.5 sm:p-2 rounded-lg flex-shrink-0 bg-themed-tertiary relative">
                <div className="relative w-9 h-9 flex items-center justify-center">
                  <LancacheIcon
                    className="flex-shrink-0 relative z-[1] header-float-bounce"
                    size={36}
                  />
                  {/* Static shadow below the floating icon */}
                  <div className="absolute bottom-0 left-1 w-7 h-1.5 rounded-full pointer-events-none z-0 header-icon-shadow header-shadow-pulse" />
                </div>
              </div>
              <div className="min-w-0 flex-1">
                <div className="flex items-center gap-2">
                  <h1 className="text-lg sm:text-xl font-bold text-themed-primary truncate">
                    {resolvedTitle}
                  </h1>
                  {showStaleData && (
                    <Tooltip content={t('status.staleDataTooltip')}>
                      <span tabIndex={0} className="header-status-dot-trigger">
                        <StatusDot
                          tone={CONNECTION_LEVEL.dataStale}
                          label={t('status.staleDataTooltip')}
                        />
                      </span>
                    </Tooltip>
                  )}
                  {connectionStatus === 'disconnected' && (
                    <Tooltip content={t('status.disconnectedTooltip')}>
                      <span tabIndex={0} className="header-status-dot-trigger">
                        <StatusDot
                          tone={CONNECTION_LEVEL.disconnected}
                          label={t('status.disconnectedTooltip')}
                        />
                      </span>
                    </Tooltip>
                  )}
                  {connectionStatus === 'reconnecting' && (
                    <Tooltip content={t('status.reconnectingTooltip')}>
                      <span tabIndex={0} className="header-status-dot-trigger">
                        <StatusDot
                          tone={CONNECTION_LEVEL.reconnecting}
                          label={t('status.reconnectingTooltip')}
                        />
                      </span>
                    </Tooltip>
                  )}
                  {prefillHealthTone && (
                    <Tooltip content={prefillHealthTooltip}>
                      <span tabIndex={0} className="header-status-dot-trigger">
                        <StatusDot tone={prefillHealthTone} label={prefillHealthLines.join(', ')} />
                      </span>
                    </Tooltip>
                  )}
                  {prefillLoadFailed && (
                    <Tooltip content={t('status.prefillHealth.unknown')}>
                      <span tabIndex={0} className="header-status-dot-trigger">
                        <StatusDot
                          tone={CONNECTION_LEVEL.prefillLoadFailed}
                          label={t('status.prefillHealth.unknown')}
                        />
                      </span>
                    </Tooltip>
                  )}
                </div>
                <div className="flex items-center gap-2 text-xs sm:text-sm text-themed-muted">
                  <span className="truncate">{resolvedSubtitle}</span>
                  {isGuestMode && (
                    <Badge variant="warning">
                      {t('guest.guestMode')}
                      {timeRemaining ? ` \u00B7 ${timeRemaining}` : ''}
                    </Badge>
                  )}
                </div>
              </div>
            </div>

            <div className="header-controls flex items-center gap-2 flex-shrink-0">
              <ThemePreviewBanner />
              <GitHubProjectsDropdown />
              <LanguageSelector />
              <TimezoneSelector />
              <RefreshRateSelector disabled={mockMode} />
              <TimeFilter />
              {isRefreshing && <LoadingSpinner inline size="xs" />}
            </div>
          </div>

          {/* Mobile: Compact single row layout */}
          <div className="md:hidden py-2">
            <div className="flex items-center justify-between gap-2">
              {/* Left: Icon with status indicator */}
              <div className="relative flex-shrink-0">
                <div className="p-1.5 rounded-lg flex items-center justify-center bg-themed-tertiary">
                  <div className="relative w-9 h-9 flex items-center justify-center">
                    <LancacheIcon
                      className="flex-shrink-0 relative z-[1] header-float-bounce"
                      size={36}
                    />
                    <div className="absolute bottom-0 left-1 w-7 h-1.5 rounded-full pointer-events-none z-0 header-icon-shadow header-shadow-pulse" />
                  </div>
                </div>
                {/* Status indicator: worst of connection and prefill health */}
                {mobileWorstTone && (
                  <Tooltip
                    className="absolute -bottom-1 -right-1 z-10 inline-flex"
                    content={
                      mobileStatusLines.length === 1 ? (
                        mobileStatusLines[0]
                      ) : (
                        <div className="flex flex-col gap-0.5">
                          {mobileStatusLines.map((line, index) => (
                            <span key={`${index}-${line}`}>{line}</span>
                          ))}
                        </div>
                      )
                    }
                  >
                    <span tabIndex={0} className="header-status-dot-trigger">
                      <StatusDot
                        tone={mobileWorstTone}
                        label={mobileStatusLines.join(', ')}
                        className="connection-dot"
                      />
                    </span>
                  </Tooltip>
                )}
              </div>

              {/* Right: Controls in a row - constrained width to prevent overflow */}
              <div className="header-mobile-controls flex items-center gap-0.5 xs:gap-1 flex-1 justify-end min-w-0">
                <ThemePreviewBanner iconOnly={true} />
                <GitHubProjectsDropdown iconOnly={true} />
                <LanguageSelector iconOnly={true} />
                <TimezoneSelector iconOnly={true} />
                <RefreshRateSelector disabled={mockMode} iconOnly={true} />
                <TimeFilter iconOnly={true} />
                {isRefreshing && <LoadingSpinner inline size="xs" />}
              </div>
            </div>

            {/* Guest Mode Pill - Mobile (below controls if present) */}
            {isGuestMode && (
              <div className="flex justify-center mt-1.5">
                <Badge variant="warning">
                  {t('guest.guest')}
                  {timeRemaining ? ` \u00B7 ${timeRemaining}` : ''}
                </Badge>
              </div>
            )}
          </div>
        </div>
      </header>
    </>
  );
};

export default Header;
