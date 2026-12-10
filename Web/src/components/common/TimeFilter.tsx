import React, { useState, useMemo, useRef, useEffect, useCallback } from 'react';
import { useTranslation } from 'react-i18next';
import { createPortal } from 'react-dom';
import {
  Clock,
  Calendar,
  Radio,
  Info,
  ChevronDown,
  Check,
  ChevronLeft,
  ChevronRight,
  Filter
} from 'lucide-react';
import { useTimeFilter } from '@contexts/useTimeFilter';
import type { TimeRange } from '@contexts/TimeFilterContext.types';
import { useEvents } from '@contexts/useEvents';
import { useReaderClock } from '@hooks/useReaderClock';
import DateRangePicker from './DateRangePicker';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { Tooltip } from '@components/ui/Tooltip';
import Badge from '@components/ui/Badge';
import { getEventColorVar } from '@utils/eventColors';
import { formatTimestamp, type TimestampSettings } from '@utils/dateTimeFormat';
import { formatEventDateRange } from '@utils/formatters';
import { sortEventsByStatus, getEventStatus, nextFutureTimestamp } from '@utils/eventUtils';
import { useActiveExpiry } from '@hooks/useActiveExpiry';
import { useAnchoredPanel } from '@hooks/useAnchoredPanel';
import { MENU_GUTTER_PX } from '@utils/viewportClamp';

interface TimeFilterProps {
  iconOnly?: boolean;
}

const TimeFilter: React.FC<TimeFilterProps> = ({ iconOnly = false }) => {
  const { t } = useTranslation();
  const {
    timeRange,
    setTimeRange,
    customStartDate,
    customEndDate,
    setCustomStartDate,
    setCustomEndDate,
    selectedEventIds,
    toggleEventId,
    clearEventFilter
  } = useTimeFilter();

  const { events } = useEvents();

  // Subscribing here is what keeps the event rows and the custom-range label in step with the
  // header: nothing else in this component re-renders when that switch is thrown.
  const eventClock = useReaderClock();

  // The date picker builds a custom range as two moments on the reader's clock, so the label reads
  // them back on it. Forcing the browser's calendar here instead names the day before whenever the
  // reader is on the server or UTC clock and the browser sits behind it. The date-only shape
  // carries no time, so the 24-hour preference has nothing to act on.
  const customRangeFormat = useMemo<TimestampSettings>(
    () => ({ ...eventClock, forceYear: false, style: 'dateOnly' }),
    [eventClock]
  );

  const [isOpen, setIsOpen] = useState(false);
  const [showDatePicker, setShowDatePicker] = useState(false);
  // Local state for date picker - only committed to context on close/apply
  const [pendingStartDate, setPendingStartDate] = useState<Date | null>(customStartDate);
  const [pendingEndDate, setPendingEndDate] = useState<Date | null>(customEndDate);
  const [isMobile, setIsMobile] = useState(false);
  const [eventPage, setEventPage] = useState(0);
  const touchStartX = useRef<number | null>(null);

  const dropdownRef = useRef<HTMLDivElement>(null);
  const buttonRef = useRef<HTMLButtonElement>(null);

  const closeDropdown = useCallback((): void => setIsOpen(false), []);

  const { present, closing, position } = useAnchoredPanel({
    open: isOpen,
    anchorRef: buttonRef,
    panelRef: dropdownRef,
    onClose: closeDropdown,
    gutter: MENU_GUTTER_PX,
    align: 'right'
  });

  const nextEventBoundaryUtc = nextFutureTimestamp(
    events.flatMap((event) => [event.startTimeUtc, event.endTimeUtc])
  );
  useActiveExpiry(nextEventBoundaryUtc, events.length > 0);

  // Sort events: active first, then upcoming, then past
  const sortedEvents = sortEventsByStatus(events);

  // Time range options - matching old structure
  const timeOptions = useMemo(
    () => [
      {
        value: 'live',
        label: t('common.timeFilter.options.live.label'),
        shortLabel: t('common.timeFilter.options.live.shortLabel'),
        description: t('common.timeFilter.options.live.description'),
        icon: Radio,
        rightLabel: t('common.timeFilter.options.live.rightLabel')
      },
      {
        value: '1h',
        label: t('common.timeFilter.options.1h.label'),
        shortLabel: t('common.timeFilter.options.1h.shortLabel'),
        description: t('common.timeFilter.options.1h.description'),
        icon: Clock,
        rightLabel: t('common.timeFilter.options.1h.rightLabel')
      },
      {
        value: '6h',
        label: t('common.timeFilter.options.6h.label'),
        shortLabel: t('common.timeFilter.options.6h.shortLabel'),
        description: t('common.timeFilter.options.6h.description'),
        icon: Clock,
        rightLabel: t('common.timeFilter.options.6h.rightLabel')
      },
      {
        value: '12h',
        label: t('common.timeFilter.options.12h.label'),
        shortLabel: t('common.timeFilter.options.12h.shortLabel'),
        description: t('common.timeFilter.options.12h.description'),
        icon: Clock,
        rightLabel: t('common.timeFilter.options.12h.rightLabel')
      },
      {
        value: '24h',
        label: t('common.timeFilter.options.24h.label'),
        shortLabel: t('common.timeFilter.options.24h.shortLabel'),
        description: t('common.timeFilter.options.24h.description'),
        icon: Clock,
        rightLabel: t('common.timeFilter.options.24h.rightLabel')
      },
      {
        value: '7d',
        label: t('common.timeFilter.options.7d.label'),
        shortLabel: t('common.timeFilter.options.7d.shortLabel'),
        description: t('common.timeFilter.options.7d.description'),
        icon: Calendar,
        rightLabel: t('common.timeFilter.options.7d.rightLabel')
      },
      {
        value: '30d',
        label: t('common.timeFilter.options.30d.label'),
        shortLabel: t('common.timeFilter.options.30d.shortLabel'),
        description: t('common.timeFilter.options.30d.description'),
        icon: Calendar,
        rightLabel: t('common.timeFilter.options.30d.rightLabel')
      },
      {
        value: 'custom',
        label: t('common.timeFilter.options.custom.label'),
        shortLabel: t('common.timeFilter.options.custom.shortLabel'),
        description: t('common.timeFilter.options.custom.description'),
        icon: Calendar,
        rightLabel: t('common.timeFilter.options.custom.rightLabel')
      }
    ],
    [t]
  );

  useEffect(() => {
    const updateIsMobile = () => {
      setIsMobile(window.innerWidth < 640);
    };
    updateIsMobile();
    window.addEventListener('resize', updateIsMobile);
    return () => window.removeEventListener('resize', updateIsMobile);
  }, []);

  useEffect(() => {
    setEventPage(0);
  }, [sortedEvents.length, isMobile]);

  // Event listeners
  useEffect(() => {
    if (!isOpen) return;

    const handleClickOutside = (e: MouseEvent) => {
      const target = e.target as Node;
      if (!dropdownRef.current?.contains(target) && !buttonRef.current?.contains(target)) {
        setIsOpen(false);
      }
    };

    // No scroll handler and no Escape handler: the menu is positioned on the page and
    // carried by its trigger, so a scroll can no longer misposition it, and Escape is
    // the shared hook's job.
    document.addEventListener('mousedown', handleClickOutside);
    return () => document.removeEventListener('mousedown', handleClickOutside);
  }, [isOpen]);

  const handleTimeRangeChange = useCallback(
    (value: string) => {
      const timeValue = value as TimeRange;
      if (timeValue === 'custom') {
        // Sync local pending dates from context before opening picker. The range is committed once
        // dates exist; switching it here leaves a rolling window labeled "Custom".
        setPendingStartDate(customStartDate);
        setPendingEndDate(customEndDate);
        setShowDatePicker(true);
      } else {
        setShowDatePicker(false);
        setTimeRange(timeValue);
      }
      setIsOpen(false);
    },
    [setTimeRange, customStartDate, customEndDate]
  );

  const eventsPerPage = isMobile ? 2 : 5;
  const totalEventPages = Math.max(1, Math.ceil(sortedEvents.length / eventsPerPage));
  const pagedEvents = sortedEvents.slice(
    eventPage * eventsPerPage,
    eventPage * eventsPerPage + eventsPerPage
  );

  const handleEventToggle = useCallback(
    (e: React.MouseEvent, eventId: number) => {
      e.stopPropagation();
      toggleEventId(eventId);
    },
    [toggleEventId]
  );

  const goToPrevPage = useCallback(() => {
    setEventPage((prev) => (prev - 1 + totalEventPages) % totalEventPages);
  }, [totalEventPages]);

  const goToNextPage = useCallback(() => {
    setEventPage((prev) => (prev + 1) % totalEventPages);
  }, [totalEventPages]);

  const handleTouchStart = (e: React.TouchEvent) => {
    touchStartX.current = e.touches[0]?.clientX ?? null;
  };

  const handleTouchEnd = (e: React.TouchEvent) => {
    if (touchStartX.current === null) return;
    const endX = e.changedTouches[0]?.clientX ?? null;
    if (endX === null) return;
    const deltaX = endX - touchStartX.current;
    touchStartX.current = null;
    if (Math.abs(deltaX) < 40) return;
    if (deltaX > 0) {
      goToPrevPage();
    } else {
      goToNextPage();
    }
  };

  // Generate custom label for date ranges
  const getTimeRangeTriggerLabel = () => {
    if (timeRange === 'custom' && customStartDate && customEndDate) {
      const start = formatTimestamp(customStartDate, customRangeFormat);
      const end = formatTimestamp(customEndDate, customRangeFormat);
      return `${start} - ${end}`;
    }
    const option = timeOptions.find((o) => o.value === timeRange);
    return option?.shortLabel || t('common.timeFilter.options.live.shortLabel');
  };

  const selectedTimeOption = timeOptions.find((o) => o.value === timeRange);

  // While closing, swap the entrance keyframe for its exit mirror in the same
  // direction. Both directions are anchored by `top`, so the side the menu opened on
  // comes from the placement rather than being inferred from the coordinates.
  const menuAnimation = closing
    ? `${position.openUpward ? 'dropdownSlideOutUp' : 'dropdownSlideOutDown'} 0.14s ease-in forwards`
    : `${position.openUpward ? 'dropdownSlideUp' : 'dropdownSlideDown'} 0.15s cubic-bezier(0.16, 1, 0.3, 1)`;

  return (
    <>
      <div className="flex items-center gap-2">
        {/* Main Trigger Button - matching EnhancedDropdown style */}
        <div className="relative">
          <button
            ref={buttonRef}
            type="button"
            onClick={() => setIsOpen(!isOpen)}
            aria-label={t('common.timeFilter.title')}
            className={`ed-trigger w-full px-3 h-10 themed-border-radius-sm border text-left flex items-center justify-between text-sm cursor-pointer themed-card text-themed-primary ${isOpen ? 'border-[var(--theme-border-focus)]' : ''}`}
          >
            <div
              className={`flex items-center flex-1 truncate ${iconOnly ? 'justify-center' : 'gap-1.5'}`}
            >
              {iconOnly ? (
                <Filter className="flex-shrink-0 text-[var(--theme-primary)]" size={16} />
              ) : (
                <>
                  {selectedTimeOption?.icon && (
                    <selectedTimeOption.icon
                      className="flex-shrink-0 text-[var(--theme-primary)]"
                      size={16}
                    />
                  )}
                  <span className="font-medium">{getTimeRangeTriggerLabel()}</span>
                </>
              )}
            </div>
            {!iconOnly && (
              <ChevronDown
                size={16}
                className={`flex-shrink-0 transition-transform duration-200 text-[var(--theme-text-primary)] ${isOpen ? 'rotate-180' : ''}`}
              />
            )}

            {/* Event Filter Count Badge */}
            {selectedEventIds.length > 0 && (
              <span className="absolute -top-1 -right-1 themed-badge badge-count badge-count-on-color font-bold bg-[var(--theme-primary)] text-white shadow-sm">
                {selectedEventIds.length}
              </span>
            )}
          </button>

          {/* Dropdown - rendered via portal to escape stacking context.
              Rendered while `present` (not just `isOpen`) so the exit animation plays. */}
          {present &&
            createPortal(
              <div
                ref={dropdownRef}
                className="ed-dropdown absolute w-64 themed-border-radius-sm border overflow-hidden bg-[var(--theme-bg-secondary)] border-[var(--theme-border-primary)] max-w-[calc(100vw-32px)] z-[85]"
                style={{
                  top: position.top,
                  left: position.left,
                  animation: menuAnimation,
                  pointerEvents: closing ? 'none' : undefined
                }}
              >
                {/* Title */}
                <div className="px-3 py-2 text-sm font-medium text-[var(--theme-text-secondary)] bg-[var(--theme-bg-secondary)]">
                  {t('common.timeFilter.title')}
                </div>

                {/* While the hook cuts the menu to its room, the whole menu scrolls, so the list
                    drops its own cap and there is one scroll, not one inside another. */}
                <CustomScrollbar
                  maxHeight={position.availableHeight !== undefined ? 'none' : 'min(70vh, 32rem)'}
                  variant="float"
                  radius="none"
                >
                  {/* Time Range Options */}
                  <div>
                    {timeOptions.map((option) => {
                      const isSelected = option.value === timeRange;
                      const optionButton = (
                        <button
                          type="button"
                          onClick={() => handleTimeRangeChange(option.value)}
                          className={`ed-option w-full px-3 py-2.5 text-left text-sm cursor-pointer ${isSelected ? 'ed-option-selected' : ''}`}
                        >
                          <div className="flex items-start gap-3">
                            <div className="flex flex-col flex-1 min-w-0">
                              <span
                                className={`font-medium truncate ${isSelected ? 'text-[var(--theme-selected-text)]' : 'text-[var(--theme-text-primary)]'}`}
                              >
                                {option.label}
                              </span>
                              {option.description && (
                                <span className="text-xs mt-0.5 leading-relaxed text-[var(--theme-text-secondary)]">
                                  {option.description}
                                </span>
                              )}
                            </div>
                            {option.rightLabel && (
                              <span
                                className={`flex-shrink-0 text-xs font-medium ${isSelected ? 'text-[var(--theme-selected-text)]' : 'text-[var(--theme-text-secondary)]'}`}
                              >
                                {option.rightLabel}
                              </span>
                            )}
                          </div>
                        </button>
                      );
                      // Only wrap in a Tooltip when there is a description; a falsy
                      // content renders an empty hover box.
                      return option.description ? (
                        <Tooltip
                          key={option.value}
                          content={option.description}
                          position="top"
                          className="w-full"
                        >
                          {optionButton}
                        </Tooltip>
                      ) : (
                        <div key={option.value} className="w-full">
                          {optionButton}
                        </div>
                      );
                    })}
                  </div>

                  {/* Events Section - shown whenever there are events to pick from, or a
                      previously-selected event still needs to be cleared. The row list below
                      stays gated on there being actual events; the Clear button is gated only
                      on its own selection state so it never gets trapped behind an empty list. */}
                  {(sortedEvents.length > 0 || selectedEventIds.length > 0) && (
                    <>
                      <div className="px-3 py-2 text-xs font-medium mt-1 mb-1 flex items-center justify-between text-[var(--theme-text-muted)] bg-[var(--theme-bg-tertiary)]">
                        <div className="flex items-center gap-2">
                          <span>{t('common.timeFilter.filterByEvents')}</span>
                          {sortedEvents.length > eventsPerPage && (
                            <div className="flex items-center gap-1.5">
                              <button
                                type="button"
                                onClick={(e) => {
                                  e.stopPropagation();
                                  goToPrevPage();
                                }}
                                className="h-6 w-6 rounded flex items-center justify-center text-[var(--theme-text-secondary)] hover:text-[var(--theme-text-primary)] hover:bg-[var(--theme-bg-secondary)]"
                                aria-label={t('common.timeFilter.previousEventsPage')}
                              >
                                <ChevronLeft size={14} />
                              </button>
                              <span className="text-[10px] text-[var(--theme-text-secondary)]">
                                {eventPage + 1}/{totalEventPages}
                              </span>
                              <button
                                type="button"
                                onClick={(e) => {
                                  e.stopPropagation();
                                  goToNextPage();
                                }}
                                className="h-6 w-6 rounded flex items-center justify-center text-[var(--theme-text-secondary)] hover:text-[var(--theme-text-primary)] hover:bg-[var(--theme-bg-secondary)]"
                                aria-label={t('common.timeFilter.nextEventsPage')}
                              >
                                <ChevronRight size={14} />
                              </button>
                            </div>
                          )}
                        </div>
                        {selectedEventIds.length > 0 && (
                          <button
                            onClick={(e) => {
                              e.stopPropagation();
                              clearEventFilter();
                            }}
                            className="text-xs px-1.5 py-0.5 rounded hover:opacity-80 transition-opacity text-[var(--theme-primary)] bg-[var(--theme-primary-muted)]"
                          >
                            {t('common.clear')}
                          </button>
                        )}
                      </div>
                      {sortedEvents.length > 0 && (
                        <div
                          className="py-1"
                          onTouchStart={handleTouchStart}
                          onTouchEnd={handleTouchEnd}
                        >
                          {pagedEvents.map((event) => {
                            const isSelected = selectedEventIds.includes(event.id);
                            const status = getEventStatus(event.startTimeUtc, event.endTimeUtc);
                            const colorVar = event.colorIndex
                              ? getEventColorVar(event.colorIndex)
                              : 'var(--theme-primary)';

                            return (
                              <button
                                key={event.id}
                                type="button"
                                onClick={(e) => handleEventToggle(e, event.id)}
                                className={`ed-option w-full px-3 py-2.5 text-left text-sm cursor-pointer ${isSelected ? 'ed-option-selected' : ''}`}
                              >
                                <div className="flex items-center gap-3">
                                  {/* Checkbox */}
                                  <div
                                    className="flex-shrink-0 w-4 h-4 rounded flex items-center justify-center"
                                    style={{
                                      backgroundColor: isSelected ? colorVar : 'transparent',
                                      border: isSelected
                                        ? 'none'
                                        : '2px solid var(--theme-border-primary)'
                                    }}
                                  >
                                    {isSelected && (
                                      <Check size={12} className="text-white" strokeWidth={3} />
                                    )}
                                  </div>

                                  {/* Color dot */}
                                  <div
                                    className="w-2 h-2 rounded-full flex-shrink-0"
                                    style={{ backgroundColor: colorVar }}
                                  />

                                  {/* Content */}
                                  <div className="flex flex-col flex-1 min-w-0">
                                    <div className="flex items-center gap-1.5">
                                      <span
                                        className={`font-medium truncate ${isSelected ? 'text-[var(--theme-selected-text)]' : 'text-[var(--theme-text-primary)]'}`}
                                      >
                                        {event.name}
                                      </span>
                                      {status === 'active' && (
                                        <Badge variant="success" className="live-badge">
                                          {t('common.timeFilter.liveBadge')}
                                        </Badge>
                                      )}
                                    </div>
                                    <span className="text-xs mt-0.5 text-[var(--theme-text-secondary)]">
                                      {formatEventDateRange(
                                        event.startTimeUtc,
                                        event.endTimeUtc,
                                        eventClock
                                      )}
                                    </span>
                                  </div>
                                </div>
                              </button>
                            );
                          })}
                        </div>
                      )}
                    </>
                  )}
                </CustomScrollbar>

                {/* Footer Note */}
                <div className="px-3 py-2.5 text-xs flex items-start gap-2 text-[var(--theme-text-secondary)] bg-[var(--theme-bg-tertiary)]">
                  <Info className="flex-shrink-0 mt-0.5 text-[var(--theme-warning)]" size={14} />
                  <span className="leading-relaxed">
                    {sortedEvents.length > 0
                      ? t('common.timeFilter.footer.combinedFilters')
                      : t('common.timeFilter.footer.historicalNote')}
                  </span>
                </div>
              </div>,
              document.body
            )}
        </div>
      </div>

      {showDatePicker && (
        <DateRangePicker
          startDate={pendingStartDate}
          endDate={pendingEndDate}
          onStartDateChange={setPendingStartDate}
          onEndDateChange={setPendingEndDate}
          onClose={() => {
            setShowDatePicker(false);
            if (pendingStartDate && pendingEndDate) {
              // Commit to context only on close - triggers the fetch. A missing date commits nothing.
              setCustomStartDate(pendingStartDate);
              setCustomEndDate(pendingEndDate);
              setTimeRange('custom');
            }
          }}
        />
      )}
    </>
  );
};

export default TimeFilter;
