// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useMemo, useState, useCallback, useRef, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Calendar,
  Clock,
  ChevronRight,
  Zap,
  History,
  CalendarClock,
  Pencil,
  BarChart3
} from 'lucide-react';
import { useReaderClock } from '@hooks/useReaderClock';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { ActionMenuItem } from '@components/ui/ActionMenu';
import { RowActionsMenu } from '@components/ui/RowActionsMenu';
import { Tooltip } from '@components/ui/Tooltip';
import Badge from '@components/ui/Badge';
import type { BadgeVariant } from '@components/ui/Badge.types';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { formatTimestamp } from '@utils/dateTimeFormat';
import { formatBytes } from '@utils/formatters';
import {
  formatDownloadTitle,
  formatServiceLabel,
  getServiceFilterKey
} from '@utils/serviceDisplayName';
import { downloadGameKey } from '@utils/gameDetection';
import { getEventColorVar, themeColorVar, type ColorToken } from '@utils/eventColors';
import ApiService from '@services/api.service';
import MockDataService from '@/test/mockData.service';
import { useMockMode } from '@contexts/useMockMode';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useRefreshRate } from '@contexts/useRefreshRate';
import { useRefreshThrottle } from '@hooks/useRefreshThrottle';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useActiveExpiry } from '@hooks/useActiveExpiry';
import { nextFutureTimestamp } from '@utils/eventUtils';
import { parseUtcDate } from '@utils/timezone';
import type { SignalREventName } from '@contexts/SignalRContext/types';
import { rowToggleHandlers } from '@utils/rowToggle';
import type { Event, Download } from '../../../types';
import { APP_EVENTS } from '@utils/constants';
import { getGameDisplayName } from '../downloads/liveDownloadPreviews';

// A date edit changes which downloads the event covers, and a refresh brings new ones.
const DOWNLOAD_LIST_EVENTS: readonly SignalREventName[] = ['EventUpdated', 'DownloadsRefresh'];

type EventDownloadsCache = Record<
  number,
  {
    downloads: Download[];
    loading: boolean;
    loaded: boolean;
  }
>;

// Group downloads by game name - moved outside component
const groupDownloadsByGame = (downloads: Download[], unknownLabel: string) => {
  const grouped: Record<
    string,
    { name: string; service: string; totalBytes: number; count: number }
  > = {};

  downloads.forEach((d) => {
    const storeKey = String(d.steamAppId ?? downloadGameKey(d) ?? '');
    const key = `${getServiceFilterKey(d.service)}-${storeKey}`;
    if (!grouped[key]) {
      grouped[key] = {
        name: formatDownloadTitle(
          getGameDisplayName(storeKey === '' ? null : d.gameName, d.service, unknownLabel),
          d.service
        ),
        service: d.service,
        totalBytes: 0,
        count: 0
      };
    }
    grouped[key].totalBytes += d.totalBytes || 0;
    grouped[key].count += 1;
  });

  return Object.values(grouped).sort((a, b) => b.totalBytes - a.totalBytes);
};

// EventCard defined OUTSIDE of EventList to prevent recreation on each render
interface EventCardProps {
  event: Event;
  status: 'active' | 'upcoming' | 'past';
  isExpanded: boolean;
  cacheEntry: EventDownloadsCache[number] | undefined;
  onExpandClick: (eventId: number) => void;
  /** Unset for a caller who may not change events: the Edit item is then not drawn. */
  onEditClick?: (event: Event) => void;
  onViewStatsClick: (event: Event) => void;
  formatDateTime: (dateStr: string) => string;
  formatDurationBetweenDates: (startStr: string, endStr: string) => string;
}

const EventCard = React.memo(
  ({
    event,
    status,
    isExpanded,
    cacheEntry,
    onExpandClick,
    onEditClick,
    onViewStatsClick,
    formatDateTime,
    formatDurationBetweenDates
  }: EventCardProps) => {
    const { t } = useTranslation();
    const [menuOpen, setMenuOpen] = useState(false);
    const isLoading = isExpanded && (cacheEntry?.loading || false);
    const groupedDownloads = useMemo(() => {
      const downloads = cacheEntry?.downloads || [];
      if (!isExpanded || downloads.length === 0) {
        return [];
      }
      return groupDownloadsByGame(downloads, t('events.list.unknownGame'));
    }, [cacheEntry?.downloads, isExpanded, t]);
    const formattedStart = useMemo(
      () => formatDateTime(event.startTimeUtc),
      [formatDateTime, event.startTimeUtc]
    );
    const formattedDuration = useMemo(
      () => formatDurationBetweenDates(event.startTimeUtc, event.endTimeUtc),
      [formatDurationBetweenDates, event.startTimeUtc, event.endTimeUtc]
    );

    const colorVar = getEventColorVar(event.colorIndex);
    const colorStyle = { '--event-list-color': colorVar } as React.CSSProperties;
    const statusLabel =
      status === 'active'
        ? t('events.list.status.live')
        : status === 'upcoming'
          ? t('events.list.status.upcoming')
          : t('events.list.status.ended');
    const statusVariant: BadgeVariant =
      status === 'active' ? 'success' : status === 'upcoming' ? 'info' : 'neutral';

    return (
      <div
        className={`event-list-row focus-ring--inset${status === 'past' ? ' event-list-row--past' : ''}`}
        style={colorStyle}
        {...rowToggleHandlers(() => onExpandClick(event.id))}
      >
        {/* Event's own color, now that the status pill no longer carries it */}
        <div className="event-list-row-color" />

        <div className="p-4">
          <div className="flex items-start justify-between gap-4">
            <div className="flex-1 min-w-0">
              {/* Header row: expand arrow and name */}
              <div className="flex items-center gap-2.5 mb-2">
                {/* Expand arrow */}
                <ChevronRight
                  className={`w-4 h-4 flex-shrink-0 text-[var(--theme-text-secondary)] ${isExpanded ? 'rotate-90' : ''}`}
                />

                <Tooltip content={event.name} position="top" className="flex min-w-0">
                  <h3 className="font-semibold truncate text-[var(--theme-text-primary)]">
                    {event.name}
                  </h3>
                </Tooltip>
              </div>

              {/* Description */}
              {event.description && (
                <Tooltip content={event.description} position="top" className="block min-w-0 ml-6">
                  <p className="text-sm mb-3 line-clamp-2 text-[var(--theme-text-secondary)]">
                    {event.description}
                  </p>
                </Tooltip>
              )}

              {/* Meta info row - the status pill lives here so the name keeps the header line */}
              <div className="flex flex-wrap items-center gap-x-4 gap-y-1 ml-6">
                <Badge
                  variant={statusVariant}
                  className={status === 'active' ? 'live-badge' : undefined}
                >
                  {statusLabel}
                </Badge>
                <div className="flex items-center gap-1.5 text-xs text-[var(--theme-text-muted)]">
                  <Calendar className="w-3.5 h-3.5 flex-shrink-0" />
                  <span>{formattedStart}</span>
                </div>
                <div className="flex items-center gap-1.5 text-xs text-[var(--theme-text-muted)]">
                  <Clock className="w-3.5 h-3.5 flex-shrink-0" />
                  <span>{formattedDuration}</span>
                </div>
              </div>
            </div>

            {/* Row actions collapsed into a single kebab menu instead of two
                always-visible icon buttons, so the row reads calm. */}
            <div className="flex-shrink-0" onClick={(e) => e.stopPropagation()}>
              <RowActionsMenu open={menuOpen} onOpenChange={setMenuOpen}>
                {(close) => (
                  <>
                    <ActionMenuItem
                      onClick={() => {
                        close();
                        onViewStatsClick(event);
                      }}
                      icon={<BarChart3 className="w-4 h-4" />}
                    >
                      {t('events.list.tooltips.viewStats')}
                    </ActionMenuItem>
                    {onEditClick && (
                      <ActionMenuItem
                        onClick={() => {
                          close();
                          onEditClick(event);
                        }}
                        icon={<Pencil className="w-4 h-4" />}
                      >
                        {t('events.list.tooltips.edit')}
                      </ActionMenuItem>
                    )}
                  </>
                )}
              </RowActionsMenu>
            </div>
          </div>
        </div>

        {/* Expanded downloads section */}
        <CollapsibleRegion
          open={isExpanded}
          contentClassName="px-4 py-3 bg-[var(--theme-bg-primary-emphasis)]"
        >
          {isLoading ? (
            <div className="flex items-center justify-center py-4 gap-2">
              <LoadingSpinner inline size="sm" className="text-[var(--theme-primary)]" />
              <span className="text-sm text-[var(--theme-text-secondary)]">
                {t('events.list.loadingDownloads')}
              </span>
            </div>
          ) : groupedDownloads.length === 0 ? (
            <p className="text-sm text-center py-4 text-[var(--theme-text-muted)]">
              {t('events.list.emptyDownloads')}
            </p>
          ) : (
            <div className="space-y-2">
              <div className="flex items-center justify-between mb-2">
                <span className="text-xs font-medium text-[var(--theme-text-secondary)]">
                  {t('events.list.gamesDuringEvent')}
                </span>
              </div>
              {groupedDownloads.slice(0, 10).map((game, idx) => (
                <div
                  key={idx}
                  className="flex items-center justify-between py-2 px-3 rounded-lg bg-[var(--theme-bg-secondary)]"
                >
                  <div className="flex items-center gap-2 min-w-0">
                    <Badge variant="neutral">
                      {formatServiceLabel(game.service).toUpperCase()}
                    </Badge>
                    <Tooltip content={game.name} position="top" className="flex min-w-0">
                      <span className="text-sm font-medium truncate text-[var(--theme-text-primary)]">
                        {game.name}
                      </span>
                    </Tooltip>
                  </div>
                  <div className="flex items-center gap-3 flex-shrink-0">
                    <span className="text-xs text-[var(--theme-text-muted)]">{game.count}x</span>
                    <span className="text-sm font-semibold text-[var(--theme-text-primary)]">
                      {formatBytes(game.totalBytes)}
                    </span>
                  </div>
                </div>
              ))}
              {groupedDownloads.length > 10 && (
                <p className="text-xs text-center pt-2 text-[var(--theme-text-muted)]">
                  {t('events.list.moreGames', { count: groupedDownloads.length - 10 })}
                </p>
              )}
            </div>
          )}
        </CollapsibleRegion>
      </div>
    );
  }
);

EventCard.displayName = 'EventCard';

/** Section header component. Its one color feeds the icon box and the heading, so it rides
 *  in as custom properties and events.css does the painting. */
const SectionHeader: React.FC<{
  icon: React.ReactNode;
  title: string;
  color: ColorToken;
}> = ({ icon, title, color }) => (
  <div
    className="flex items-center gap-2 mb-3"
    style={
      {
        '--event-section-color': themeColorVar(color),
        '--event-section-subtle': themeColorVar(color, 'subtle')
      } as React.CSSProperties
    }
  >
    <div className="event-section-icon w-6 h-6 rounded-md flex items-center justify-center">
      {icon}
    </div>
    <h3 className="event-section-title text-sm font-semibold flex items-center gap-2">{title}</h3>
  </div>
);

interface EventListProps {
  events: Event[];
  /** Unset for a caller who may not change events. */
  onEventClick?: (event: Event) => void;
}

const EventList: React.FC<EventListProps> = ({ events, onEventClick }) => {
  const { t } = useTranslation();
  const clock = useReaderClock();
  const { setTimeRange, setSelectedEventIds } = useTimeFilter();
  const { mockMode } = useMockMode();
  const { notifyError } = useErrorHandler();
  const [expandedEventId, setExpandedEventId] = useState<number | null>(null);
  const [downloadsCache, setDownloadsCache] = useState<EventDownloadsCache>({});
  // Read when a fetch starts, so a refetch knows whether a list is already on screen without
  // making the fetch callback change on every answer.
  const downloadsCacheRef = useRef(downloadsCache);
  downloadsCacheRef.current = downloadsCache;
  // Each read takes the next number for its event, and only the newest read of an event stores or
  // reports, so a refetch fired while an older read is in flight is the one that wins.
  const eventRequestRef = useRef<Map<number, number>>(new Map());
  const { on, off, isConnected } = useSignalR();
  const { getRefreshInterval } = useRefreshRate();
  const scheduleRefetch = useRefreshThrottle(getRefreshInterval);

  const nextEventBoundaryUtc = nextFutureTimestamp(
    events.flatMap((event) => [event.startTimeUtc, event.endTimeUtc])
  );
  useActiveExpiry(nextEventBoundaryUtc, events.length > 0);

  // Group events by status: active, upcoming, past
  const groupedEvents = useMemo(() => {
    const boundaryMs = nextEventBoundaryUtc
      ? Date.parse(nextEventBoundaryUtc)
      : Number.POSITIVE_INFINITY;
    const active: Event[] = [];
    const upcoming: Event[] = [];
    const past: Event[] = [];

    events.forEach((event) => {
      const start = parseUtcDate(event.startTimeUtc).getTime();
      const end = parseUtcDate(event.endTimeUtc).getTime();

      if (start < boundaryMs && boundaryMs <= end) {
        active.push(event);
      } else if (boundaryMs <= start) {
        upcoming.push(event);
      } else {
        past.push(event);
      }
    });

    // Sort upcoming by start date (soonest first)
    upcoming.sort(
      (a, b) => parseUtcDate(a.startTimeUtc).getTime() - parseUtcDate(b.startTimeUtc).getTime()
    );
    // Sort past by end date (most recent first)
    past.sort(
      (a, b) => parseUtcDate(b.endTimeUtc).getTime() - parseUtcDate(a.endTimeUtc).getTime()
    );

    return { active, upcoming, past };
  }, [events, nextEventBoundaryUtc]);

  const formatDateTime = useCallback(
    (dateStr: string) => formatTimestamp(dateStr, { ...clock, forceYear: false }),
    [clock]
  );

  const formatDurationBetweenDates = useCallback(
    (startStr: string, endStr: string) => {
      const start = new Date(startStr);
      const end = new Date(endStr);
      const diffMs = end.getTime() - start.getTime();
      const hours = Math.floor(diffMs / (1000 * 60 * 60));
      const days = Math.floor(hours / 24);
      const remainingHours = hours % 24;

      if (days > 0) {
        if (remainingHours > 0) {
          return t('events.list.duration.daysHours', { days, hours: remainingHours });
        }
        return t('events.list.duration.days', { count: days });
      }
      return t('events.list.duration.hours', { count: hours });
    },
    [t]
  );

  const fetchEventDownloads = useCallback(
    async (eventId: number) => {
      const request = (eventRequestRef.current.get(eventId) ?? 0) + 1;
      eventRequestRef.current.set(eventId, request);
      // A refetch keeps the loaded list on screen until its answer replaces it.
      const hadList = downloadsCacheRef.current[eventId]?.loaded === true;
      if (!hadList) {
        setDownloadsCache((prev) => ({
          ...prev,
          [eventId]: { downloads: [], loading: true, loaded: false }
        }));
      }

      try {
        // A mock event exists only in the browser, so the server has no downloads for it and the
        // generated downloads inside its window are the answer.
        const downloads = mockMode
          ? MockDataService.generateMockEventDownloads(eventId)
          : await ApiService.getEventDownloads<Download[]>(eventId);
        if (eventRequestRef.current.get(eventId) !== request) return;
        setDownloadsCache((prev) => ({
          ...prev,
          [eventId]: {
            downloads: Array.isArray(downloads) ? downloads : [],
            loading: false,
            loaded: true
          }
        }));
      } catch (error) {
        if (eventRequestRef.current.get(eventId) !== request) return;
        notifyError(t('events.list.errors.loadDownloadsFailed'), error, {
          logLabel: 'Failed to fetch event downloads'
        });
        // A failed refetch leaves the last list it had in place.
        if (hadList) return;
        // A failed first read has no list to show, so the row closes rather than claiming the
        // event has no downloads; the next expand fetches again.
        setDownloadsCache((prev) => {
          const next = { ...prev };
          delete next[eventId];
          return next;
        });
        setExpandedEventId((current) => (current === eventId ? null : current));
      }
    },
    [mockMode, t, notifyError]
  );

  const handleExpandClick = useCallback(
    (eventId: number) => {
      if (expandedEventId === eventId) {
        setExpandedEventId(null);
      } else {
        setExpandedEventId(eventId);
        fetchEventDownloads(eventId);
      }
    },
    [expandedEventId, fetchEventDownloads]
  );

  // Only the open event shows its downloads, so only it is read again.
  const refetchExpanded = useCallback(() => {
    if (expandedEventId !== null) {
      fetchEventDownloads(expandedEventId);
    }
  }, [expandedEventId, fetchEventDownloads]);

  // Tags raised while the socket was down are never delivered.
  useReconnectRefetch(isConnected, refetchExpanded);

  useEffect(() => {
    const handleDownloadsChanged = () => {
      scheduleRefetch(refetchExpanded);
    };
    DOWNLOAD_LIST_EVENTS.forEach((eventName) => on(eventName, handleDownloadsChanged));
    return () => {
      DOWNLOAD_LIST_EVENTS.forEach((eventName) => off(eventName, handleDownloadsChanged));
    };
  }, [on, off, scheduleRefetch, refetchExpanded]);

  const handleViewStats = useCallback(
    (event: Event) => {
      // Set the event filter to show only downloads inside this event's dates
      setSelectedEventIds([event.id]);
      setTimeRange('live');

      // Navigate to dashboard via custom event
      window.dispatchEvent(
        new CustomEvent(APP_EVENTS.NAVIGATE_TO_TAB, { detail: { tab: 'dashboard' } })
      );
    },
    [setSelectedEventIds, setTimeRange]
  );

  if (events.length === 0) {
    return (
      <div className="text-center py-16">
        <div className="w-16 h-16 mx-auto mb-4 rounded-2xl flex items-center justify-center bg-[var(--theme-bg-tertiary)]">
          <CalendarClock className="w-8 h-8 text-[var(--theme-text-muted)]" />
        </div>
        <h3 className="text-lg font-semibold text-[var(--theme-text-primary)]">
          {t('events.list.empty.title')}
        </h3>
        {onEventClick && (
          <p className="text-sm max-w-sm mt-2 mx-auto text-[var(--theme-text-secondary)]">
            {t('events.list.empty.description')}
          </p>
        )}
      </div>
    );
  }

  return (
    <div className="space-y-8">
      {/* Active Events */}
      {groupedEvents.active.length > 0 && (
        <div>
          <SectionHeader
            icon={<Zap className="w-3.5 h-3.5" />}
            title={t('events.list.sections.active')}
            color="--theme-success"
          />
          <div className="well-surface">
            {groupedEvents.active.map((event) => (
              <EventCard
                key={event.id}
                event={event}
                status="active"
                isExpanded={expandedEventId === event.id}
                cacheEntry={downloadsCache[event.id]}
                onExpandClick={handleExpandClick}
                onEditClick={onEventClick}
                onViewStatsClick={handleViewStats}
                formatDateTime={formatDateTime}
                formatDurationBetweenDates={formatDurationBetweenDates}
              />
            ))}
          </div>
        </div>
      )}

      {/* Upcoming Events */}
      {groupedEvents.upcoming.length > 0 && (
        <div>
          <SectionHeader
            icon={<CalendarClock className="w-3.5 h-3.5" />}
            title={t('events.list.sections.upcoming')}
            color="--theme-primary"
          />
          <div className="well-surface">
            {groupedEvents.upcoming.map((event) => (
              <EventCard
                key={event.id}
                event={event}
                status="upcoming"
                isExpanded={expandedEventId === event.id}
                cacheEntry={downloadsCache[event.id]}
                onExpandClick={handleExpandClick}
                onEditClick={onEventClick}
                onViewStatsClick={handleViewStats}
                formatDateTime={formatDateTime}
                formatDurationBetweenDates={formatDurationBetweenDates}
              />
            ))}
          </div>
        </div>
      )}

      {/* Past Events */}
      {groupedEvents.past.length > 0 && (
        <div>
          <SectionHeader
            icon={<History className="w-3.5 h-3.5" />}
            title={t('events.list.sections.past')}
            color="--theme-text-muted"
          />
          <div className="well-surface">
            {groupedEvents.past.map((event) => (
              <EventCard
                key={event.id}
                event={event}
                status="past"
                isExpanded={expandedEventId === event.id}
                cacheEntry={downloadsCache[event.id]}
                onExpandClick={handleExpandClick}
                onEditClick={onEventClick}
                onViewStatsClick={handleViewStats}
                formatDateTime={formatDateTime}
                formatDurationBetweenDates={formatDurationBetweenDates}
              />
            ))}
          </div>
        </div>
      )}
    </div>
  );
};

export default EventList;
