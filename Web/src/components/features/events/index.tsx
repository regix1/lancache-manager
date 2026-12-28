// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useCallback } from 'react';
import { useTranslation } from 'react-i18next';
import { Plus, List, LayoutGrid } from 'lucide-react';
import { useEvents } from '@contexts/useEvents';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { Button } from '@components/ui/Button';
import { Card } from '@components/ui/Card';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { LoadingState } from '@components/ui/ManagerCard';
import { eventColorToken, themeColorVar } from '@utils/eventColors';
import EventCalendar from './EventCalendar';
import EventModal from './EventModal';
import EventList from './EventList';
import type { Event } from '../../../types';

type ViewMode = 'calendar' | 'list';

const EventsTab: React.FC = () => {
  const { t } = useTranslation();
  const { events, activeEvents, loading, error, refreshEvents } = useEvents();
  const { sessionType } = useAuth();
  // Events are shared by every account, so a user-role account reads them and changes none.
  const mayChange = sessionType !== 'user';
  const { mockMode } = useMockMode();
  const canEdit = mayChange && !mockMode;
  const [viewMode, setViewMode] = useState<ViewMode>('calendar');
  const [showCreateModal, setShowCreateModal] = useState(false);
  const [editingEvent, setEditingEvent] = useState<Event | null>(null);
  // The editor stays mounted so it can fade out; each open gets a fresh instance, because the
  // editor reads its form values from `event` only when it mounts.
  const [editorKey, setEditorKey] = useState(0);
  const [initialStart, setInitialStart] = useState<Date>();

  const handleCreateEvent = useCallback((date?: Date) => {
    setEditingEvent(null);
    setInitialStart(date);
    setEditorKey((key) => key + 1);
    setShowCreateModal(true);
  }, []);

  const handleEditEvent = useCallback((event: Event) => {
    setEditingEvent(event);
    setEditorKey((key) => key + 1);
    setShowCreateModal(true);
  }, []);

  // The event stays set while the editor fades out, so its title does not switch to "create".
  const handleCloseModal = useCallback(() => {
    setShowCreateModal(false);
  }, []);

  if (loading && events.length === 0) {
    return (
      <div className="space-y-6">
        <LoadingState shape="calendar" />
      </div>
    );
  }

  return (
    <div className="space-y-6">
      {/* Header Section */}
      <div className="flex flex-col sm:flex-row sm:items-center sm:justify-end gap-4">
        <div className="flex items-center gap-3">
          {/* View Toggle */}
          <SegmentedControl
            options={[
              {
                value: 'calendar',
                label: t('events.view.calendar'),
                icon: <LayoutGrid className="w-4 h-4" />
              },
              {
                value: 'list',
                label: t('events.view.list'),
                icon: <List className="w-4 h-4" />
              }
            ]}
            value={viewMode}
            onChange={(value) => setViewMode(value as ViewMode)}
            activeColor="neutral"
            size="md"
            showLabels="responsive"
          />

          {/* Create Event Button */}
          {mayChange && (
            <DisabledActionGate
              disabled={mockMode}
              reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
              label={t('events.newEvent')}
            >
              <Button
                onClick={() => handleCreateEvent()}
                disabled={mockMode}
                color="primary"
                variant="filled"
                leftSection={<Plus className="w-4 h-4" />}
              >
                <span className="hidden sm:inline">{t('events.newEvent')}</span>
                <span className="sm:hidden">{t('events.newEventShort')}</span>
              </Button>
            </DisabledActionGate>
          )}
        </div>
      </div>

      {error && (
        <ErrorBlock
          title={t('events.errors.fetchFailed')}
          message={error}
          retryLabel={t('common.retry')}
          onRetry={() => refreshEvents()}
        />
      )}

      {/* Active Events. The count and its chips sit on the shared quiet well rather than on the
          page background - one line of text and a chip with no container of their own read as
          stray copy. The well carries no color of its own, so the chips stay the only
          saturated thing on the row. */}
      {activeEvents.length > 0 && (
        <div className="well-surface flex flex-wrap items-center gap-2 px-3 py-2">
          <span className="text-sm text-themed-secondary">
            {t('events.activeCount', { count: activeEvents.length })}
          </span>
          {activeEvents.map((event) => {
            const colorToken = eventColorToken(event.colorIndex);
            return (
              <button
                key={event.id}
                onClick={() => handleEditEvent(event)}
                className="event-active-chip inline-flex items-center gap-1.5 px-2.5 py-1 text-sm themed-border-radius-sm font-medium transition"
                style={
                  {
                    '--event-chip-bg': themeColorVar(colorToken, 'muted')
                  } as React.CSSProperties
                }
              >
                {event.name}
              </button>
            );
          })}
        </div>
      )}

      {/* Main Content. A failed load with nothing loaded shows only the box above, so an empty
          calendar or "No events" never reads as the answer. */}
      {!(error && events.length === 0) && (
        <Card padding="lg">
          {viewMode === 'calendar' ? (
            <EventCalendar
              events={events}
              onEventClick={handleEditEvent}
              onDayClick={canEdit ? handleCreateEvent : undefined}
            />
          ) : (
            <EventList events={events} onEventClick={canEdit ? handleEditEvent : undefined} />
          )}
        </Card>
      )}

      {/* Create/Edit Modal */}
      <EventModal
        key={editorKey}
        opened={showCreateModal}
        event={editingEvent}
        initialStart={initialStart}
        readOnly={!canEdit}
        onClose={handleCloseModal}
        // The context's create, update and delete change the event list before they resolve.
        onSave={handleCloseModal}
      />
    </div>
  );
};

export default EventsTab;
