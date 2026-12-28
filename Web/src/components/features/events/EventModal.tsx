// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useState, useCallback, useRef, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { CalendarDays, Trash2, Calendar, Check } from 'lucide-react';
import { Modal } from '@components/ui/Modal';
import { ModalScrollLayout } from '@components/ui/ModalScrollLayout';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { ChangedElsewhereAlert } from '@components/common/ChangedElsewhereAlert';
import { Button } from '@components/ui/Button';
import { Alert } from '@components/ui/Alert';
import FormField from '@components/ui/FormField';
import { useEvents } from '@contexts/useEvents';
import { useReaderClock } from '@hooks/useReaderClock';
import { useRefusedSave } from '@hooks/useRefusedSave';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { formatTimestamp, type TimestampSettings } from '@utils/dateTimeFormat';
import { getEventColorVar } from '@utils/eventColors';
import DateTimePicker from '@components/common/DateTimePicker';
import ApiService from '@services/api.service';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import {
  failedAttempt,
  failedWith,
  type ChangeFailure,
  type FailureAttempt
} from '@utils/failureAttempt';
import { ownCreateIn, type UnansweredCreate } from '@utils/ownCreate';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import type { Event, CreateEventRequest, UpdateEventRequest } from '../../../types';
import { APP_EVENTS } from '@utils/constants';

interface EventModalProps {
  opened: boolean;
  event: Event | null; // null for create, Event for edit
  /** The calendar day a new event starts on; unset for the create button. */
  initialStart?: Date;
  /** Shows the event with every field disabled and no Save or Delete. */
  readOnly: boolean;
  onClose: () => void;
  onSave: () => void;
}

// Color indexes 1-8 for event colors
const COLOR_INDEXES = [1, 2, 3, 4, 5, 6, 7, 8];

const EventModal: React.FC<EventModalProps> = ({
  opened,
  event,
  initialStart,
  readOnly,
  onClose,
  onSave
}) => {
  const { t } = useTranslation();
  const { events, createEvent, updateEvent, deleteEvent } = useEvents();
  const clock = useReaderClock();
  const { setTimeRange, setSelectedEventIds } = useTimeFilter();
  const [saving, setSaving] = useState(false);
  const [deleting, setDeleting] = useState(false);
  // Read by every handler before it starts: a save and a delete never overlap, and no close runs
  // under either, since the request's own onSave would otherwise close the next dialog opened.
  const savingRef = useRef(false);
  const deletingRef = useRef(false);
  const [showDeleteConfirm, setShowDeleteConfirm] = useState(false);
  const [deleteError, setDeleteError] = useState<ChangeFailure | null>(null);
  const [shownEvent, setShownEvent] = useState<Event | null>(event);
  const [error, setError] = useState<FailureAttempt | null>(null);
  // Set only for a failed save; a validation message has no title.
  const [errorTitle, setErrorTitle] = useState<string>();
  const errorRef = useRef<HTMLDivElement>(null);
  const nameInputRef = useRef<HTMLInputElement>(null);
  const [showStartPicker, setShowStartPicker] = useState(false);
  const [showEndPicker, setShowEndPicker] = useState(false);
  // Each open gets a fresh picker, because a picker reads its value only when it mounts.
  const [pickerKey, setPickerKey] = useState(0);
  // The floor the two DateTimePickers below are given. They compare it against cells they build
  // in the browser's own calendar, so it is midnight of the browser's today. Taking the day from
  // a display timezone instead lands the floor on the neighboring day, which either lets an
  // event be created that has already started or makes today unselectable.
  const todayMinDate = new Date();
  todayMinDate.setHours(0, 0, 0, 0);

  // Form state - using Date objects now
  const [name, setName] = useState(event?.name || '');
  const [description, setDescription] = useState(event?.description || '');
  const [startDateTime, setStartDateTime] = useState<Date>(() => {
    if (event) {
      return new Date(event.startTimeUtc);
    }
    const now = new Date();
    now.setMinutes(0);
    now.setSeconds(0, 0);
    // A clicked day keeps the current hour, so a click on today never starts in the past.
    if (initialStart) {
      now.setFullYear(initialStart.getFullYear(), initialStart.getMonth(), initialStart.getDate());
    }
    return now;
  });
  const [endDateTime, setEndDateTime] = useState<Date>(() => {
    if (event) {
      return new Date(event.endTimeUtc);
    }
    const later = new Date(startDateTime);
    later.setHours(later.getHours() + 4);
    return later;
  });

  // Use existing event colorIndex, or default to 1
  const [colorIndex, setColorIndex] = useState(event?.colorIndex ?? 1);
  // The start of every stored version this form has shown. An event that already began keeps its
  // past start, so only a start picked here is held to today.
  const storedStartsRef = useRef<number[]>(
    event ? [Math.floor(new Date(event.startTimeUtc).getTime() / 1000)] : []
  );
  // Creates that got no answer. Each may have been stored, so the next Save looks for it
  // before it sends another.
  const unansweredCreatesRef = useRef<UnansweredCreate<CreateEventRequest, number>[]>([]);

  const formValues: UpdateEventRequest = {
    name,
    description: description || undefined,
    startTime: Math.floor(startDateTime.getTime() / 1000),
    endTime: Math.floor(endDateTime.getTime() / 1000),
    colorIndex
  };

  const holdsEventValues = useCallback(
    (current: Event, sent: CreateEventRequest): boolean =>
      current.name === sent.name.trim() &&
      (current.description || undefined) === (sent.description?.trim() || undefined) &&
      Math.floor(new Date(current.startTimeUtc).getTime() / 1000) === sent.startTime &&
      Math.floor(new Date(current.endTimeUtc).getTime() / 1000) === sent.endTime &&
      current.colorIndex === sent.colorIndex,
    []
  );

  /** The form as a save sends it. */
  const requestFrom = useCallback(
    (values: UpdateEventRequest): CreateEventRequest => ({
      name: values.name.trim(),
      description: values.description?.trim() || undefined,
      startTime: values.startTime,
      endTime: values.endTime,
      colorIndex: values.colorIndex
    }),
    []
  );

  const {
    save: saveRefused,
    latest,
    refusal,
    putBack
  } = useRefusedSave<UpdateEventRequest, Event, Event>({
    values: formValues,
    send: (values, from) =>
      updateEvent(from.id, {
        ...requestFrom(values),
        expectedUpdatedAtUtc: from.updatedAtUtc ?? from.createdAtUtc
      }),
    landed: holdsEventValues,
    show: (current) => {
      setShownEvent(current);
      storedStartsRef.current.push(Math.floor(new Date(current.startTimeUtc).getTime() / 1000));
      setName(current.name);
      setDescription(current.description ?? '');
      setStartDateTime(new Date(current.startTimeUtc));
      setEndDateTime(new Date(current.endTimeUtc));
      setColorIndex(current.colorIndex);
      setErrorTitle(undefined);
      setError(null);
    },
    giveBack: (typed) => {
      setName(typed.name);
      setDescription(typed.description ?? '');
      setStartDateTime(new Date(typed.startTime * 1000));
      setEndDateTime(new Date(typed.endTime * 1000));
      setColorIndex(typed.colorIndex ?? 1);
    }
  });

  const handlePutBack = useCallback(() => {
    putBack();
    nameInputRef.current?.focus();
  }, [putBack]);

  useEffect(() => {
    if (error || refusal) {
      errorRef.current?.scrollIntoView({ block: 'nearest' });
    }
  }, [error, refusal]);

  // Format date/time for display
  const formatDateTime = (date: Date): string => {
    const settings: TimestampSettings = { ...clock, forceYear: false };
    const dateStr = formatTimestamp(date, { ...settings, style: 'dateOnly' });
    const timeStr = formatTimestamp(date, { ...settings, style: 'timeOnly' });
    return t('events.modal.dateAt', { date: dateStr, time: timeStr });
  };

  // Same floor the pickers enforce, so the form cannot reject a date the calendar offered.
  // Read at call time rather than closed over, which keeps this callback stable and keeps a
  // modal left open across midnight from checking against yesterday.
  const isBeforeToday = useCallback((date: Date): boolean => {
    const startOfToday = new Date();
    startOfToday.setHours(0, 0, 0, 0);
    return date < startOfToday;
  }, []);

  const handleSubmit = useCallback(
    async (e: React.FormEvent) => {
      e.preventDefault();
      if (savingRef.current || deletingRef.current) return;

      // The previous error stays on screen until this attempt's result replaces it.
      if (!name.trim()) {
        setErrorTitle(undefined);
        setError(failedAttempt(t('events.modal.errors.nameRequired')));
        return;
      }

      const startTime = Math.floor(startDateTime.getTime() / 1000);
      const endTime = Math.floor(endDateTime.getTime() / 1000);

      if (isBeforeToday(startDateTime) && !storedStartsRef.current.includes(startTime)) {
        setErrorTitle(undefined);
        setError(failedAttempt(t('events.modal.errors.startInPast')));
        return;
      }

      if (endTime <= startTime) {
        setErrorTitle(undefined);
        setError(failedAttempt(t('events.modal.errors.endAfterStart')));
        return;
      }

      savingRef.current = true;
      setSaving(true);
      const request = requestFrom({ name, description, startTime, endTime, colorIndex });
      let sentCreate: UnansweredCreate<CreateEventRequest, number> | null = null;
      try {
        let stored = shownEvent;
        if (!stored && unansweredCreatesRef.current.length > 0) {
          const listed = await ApiService.getEvents(AbortSignal.timeout(SAVE_TIMEOUT_MS));
          const landed = ownCreateIn(listed, unansweredCreatesRef.current, holdsEventValues);
          if (landed) {
            setShownEvent(landed);
            stored = landed;
          }
        }
        let saved: Event;
        if (stored) {
          const result = await saveRefused(stored);
          if (result.status === 'stale') return;
          saved = result.saved;
        } else {
          sentCreate = { sent: request, knownIds: new Set(events.map((one) => one.id)) };
          saved = await createEvent(request);
        }
        if (holdsEventValues(saved, requestFrom(latest.current))) {
          onSave();
          return;
        }
        // The fields stay editable while the save runs; an edit made meanwhile stays on screen,
        // unsaved, and the next Save changes the event stored just now.
        setShownEvent(saved);
        storedStartsRef.current.push(Math.floor(new Date(saved.startTimeUtc).getTime() / 1000));
        setErrorTitle(undefined);
        setError(null);
      } catch (err) {
        if (sentCreate && isUnansweredError(err)) unansweredCreatesRef.current.push(sentCreate);
        if (isUnansweredError(err)) {
          setErrorTitle(undefined);
          setError(failedAttempt(t('common.errors.changeNoAnswer')));
        } else {
          setErrorTitle(t('events.modal.errors.saveFailed'));
          setError(failedAttempt(getErrorMessage(err)));
        }
      } finally {
        savingRef.current = false;
        setSaving(false);
      }
    },
    [
      name,
      description,
      startDateTime,
      endDateTime,
      colorIndex,
      shownEvent,
      events,
      holdsEventValues,
      requestFrom,
      createEvent,
      saveRefused,
      latest,
      onSave,
      t,
      isBeforeToday
    ]
  );

  const handleDeleteClick = useCallback(() => {
    if (savingRef.current) return;
    // The confirm is closed here, so clearing the last attempt's error hides nothing on screen.
    setDeleteError(null);
    setShowDeleteConfirm(true);
  }, []);

  const handleDeleteConfirm = useCallback(async () => {
    if (!shownEvent || savingRef.current || deletingRef.current) return;

    deletingRef.current = true;
    setDeleting(true);
    try {
      await deleteEvent(shownEvent.id);
      setShowDeleteConfirm(false);
      onSave();
    } catch (err) {
      // The confirm stays open with the reason, and Confirm is the retry.
      setDeleteError(failedWith(changeFailure(t('events.modal.errors.deleteFailed'), err)));
    } finally {
      deletingRef.current = false;
      setDeleting(false);
    }
  }, [shownEvent, deleteEvent, onSave, t]);

  const handleClose = useCallback(() => {
    if (savingRef.current || deletingRef.current) return;
    onClose();
  }, [onClose]);

  const handleViewOnDashboard = useCallback(() => {
    if (!shownEvent || savingRef.current || deletingRef.current) return;

    // Set the event filter to show only downloads inside this event's dates
    // Use 'live' time range to show all stats for the event
    setSelectedEventIds([shownEvent.id]);
    setTimeRange('live');

    // Close modal and navigate to dashboard via custom event
    onClose();
    window.dispatchEvent(
      new CustomEvent(APP_EVENTS.NAVIGATE_TO_TAB, { detail: { tab: 'dashboard' } })
    );
  }, [shownEvent, setSelectedEventIds, setTimeRange, onClose]);

  return (
    <>
      <Modal
        opened={opened}
        onClose={handleClose}
        bodyFlexLayout
        title={
          <div className="flex items-center gap-2">
            <CalendarDays className="w-5 h-5 flex-shrink-0 text-[var(--theme-primary)]" />
            <span>
              {readOnly && shownEvent
                ? shownEvent.name
                : shownEvent
                  ? t('events.modal.editTitle')
                  : t('events.modal.createTitle')}
            </span>
            {shownEvent && (
              <Button
                type="button"
                variant="transparent"
                size="sm"
                onClick={handleViewOnDashboard}
                className="text-sm font-normal text-[var(--theme-text-accent)] hover:underline"
              >
                {t('events.modal.actions.viewStats')}
              </Button>
            )}
          </div>
        }
        size="lg"
      >
        <form onSubmit={handleSubmit} className="flex min-h-0 flex-1 flex-col">
          <ModalScrollLayout
            contentClassName="space-y-4"
            actions={
              /* Actions */
              <div className="event-modal-actions flex flex-row flex-wrap items-center justify-between gap-3 pt-4 border-t border-[var(--theme-border-primary)]">
                {shownEvent && !readOnly ? (
                  <Button
                    type="button"
                    color="destructive"
                    variant="filled"
                    onClick={handleDeleteClick}
                  >
                    {t('events.modal.actions.delete')}
                  </Button>
                ) : (
                  <div />
                )}
                <div className="ml-auto flex items-center gap-2">
                  <Button
                    type="button"
                    variant="default"
                    className="event-modal-cancel"
                    onClick={handleClose}
                  >
                    {t('actions.cancel')}
                  </Button>
                  {!readOnly && (
                    <Button type="submit" variant="filled" color="primary" loading={saving}>
                      {shownEvent
                        ? t('events.modal.actions.saveChanges')
                        : t('events.modal.actions.create')}
                    </Button>
                  )}
                </div>
              </div>
            }
          >
            {/* Name */}
            <div>
              <FormField label={t('events.modal.labels.name')} required>
                {(field) => (
                  <input
                    ref={nameInputRef}
                    {...noAutofill}
                    {...field}
                    type="text"
                    value={name}
                    onChange={(e) => setName(e.target.value)}
                    placeholder={t('events.modal.placeholders.name')}
                    className="themed-input w-full px-3 py-2"
                    disabled={readOnly}
                    autoFocus
                  />
                )}
              </FormField>
            </div>

            {/* Description */}
            <div>
              <FormField label={t('events.modal.labels.description')}>
                {(field) => (
                  <textarea
                    {...noAutofill}
                    {...field}
                    value={description}
                    onChange={(e) => setDescription(e.target.value)}
                    placeholder={t('events.modal.placeholders.description')}
                    disabled={readOnly}
                    rows={3}
                    className="themed-input w-full px-3 py-2 resize-none"
                  />
                )}
              </FormField>
            </div>

            {/* Date/Time */}
            <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
              <div>
                <FormField label={t('events.modal.labels.startDateTime')} required>
                  {(field) => (
                    <Button
                      {...field}
                      type="button"
                      variant="transparent"
                      disabled={readOnly}
                      onClick={() => {
                        setPickerKey((key) => key + 1);
                        setShowStartPicker(true);
                      }}
                      className="w-full min-w-0 px-3 py-2 rounded-lg bg-[var(--theme-bg-tertiary)] border border-[var(--theme-border-primary)] text-[var(--theme-text-primary)] text-left hover:border-[var(--theme-primary)] focus:outline-none focus:border-[var(--theme-primary)] transition-colors justify-start gap-2 font-normal"
                    >
                      <Calendar className="w-4 h-4 text-[var(--theme-text-secondary)] flex-shrink-0" />
                      <span className="truncate text-sm min-w-0 flex-1">
                        {formatDateTime(startDateTime)}
                      </span>
                    </Button>
                  )}
                </FormField>
              </div>
              <div>
                <FormField label={t('events.modal.labels.endDateTime')} required>
                  {(field) => (
                    <Button
                      {...field}
                      type="button"
                      variant="transparent"
                      disabled={readOnly}
                      onClick={() => {
                        setPickerKey((key) => key + 1);
                        setShowEndPicker(true);
                      }}
                      className="w-full min-w-0 px-3 py-2 rounded-lg bg-[var(--theme-bg-tertiary)] border border-[var(--theme-border-primary)] text-[var(--theme-text-primary)] text-left hover:border-[var(--theme-primary)] focus:outline-none focus:border-[var(--theme-primary)] transition-colors justify-start gap-2 font-normal"
                    >
                      <Calendar className="w-4 h-4 text-[var(--theme-text-secondary)] flex-shrink-0" />
                      <span className="truncate text-sm min-w-0 flex-1">
                        {formatDateTime(endDateTime)}
                      </span>
                    </Button>
                  )}
                </FormField>
              </div>
            </div>

            {/* Color */}
            <div>
              <label className="form-field-label">{t('events.modal.labels.color')}</label>
              <div className="flex flex-wrap gap-2">
                {COLOR_INDEXES.map((idx) => {
                  const isSelected = colorIndex === idx;
                  return (
                    <button
                      key={idx}
                      type="button"
                      disabled={readOnly}
                      onClick={() => setColorIndex(idx)}
                      aria-pressed={isSelected}
                      className={`event-color-swatch w-7 h-7 themed-border-radius-sm transition flex items-center justify-center ${
                        isSelected ? 'scale-110' : 'hover:scale-105'
                      }`}
                      style={
                        { '--event-swatch-color': getEventColorVar(idx) } as React.CSSProperties
                      }
                    >
                      {isSelected && (
                        <Check className="w-4 h-4 text-white drop-shadow-[0_1px_1px_rgba(0,0,0,0.5)]" />
                      )}
                    </button>
                  );
                })}
              </div>
            </div>

            {(error || refusal) && (
              <div ref={errorRef} className="space-y-2">
                {refusal && (
                  <ChangedElsewhereAlert key={refusal.attempt} onPutBack={handlePutBack} />
                )}
                {error && (
                  <Alert key={error.attempt} color="error" title={errorTitle}>
                    {error.text}
                  </Alert>
                )}
              </div>
            )}
          </ModalScrollLayout>
        </form>

        {/* Start DateTime Picker */}
        <DateTimePicker
          key={pickerKey}
          opened={showStartPicker}
          value={startDateTime}
          onChange={(date) => {
            setStartDateTime(date);
            // If end time is before new start time, auto-adjust it
            if (date >= endDateTime) {
              const newEnd = new Date(date);
              newEnd.setHours(newEnd.getHours() + 4);
              setEndDateTime(newEnd);
            }
          }}
          onClose={() => setShowStartPicker(false)}
          title={t('events.modal.selectStartDateTime')}
          minDate={todayMinDate}
        />

        {/* End DateTime Picker */}
        <DateTimePicker
          key={pickerKey}
          opened={showEndPicker}
          value={endDateTime}
          onChange={setEndDateTime}
          onClose={() => setShowEndPicker(false)}
          title={t('events.modal.selectEndDateTime')}
          minDate={startDateTime > todayMinDate ? startDateTime : todayMinDate}
        />
      </Modal>

      {/* Delete Confirmation Modal - rendered as sibling, not nested */}
      <ConfirmationModal
        opened={showDeleteConfirm}
        onClose={() => setShowDeleteConfirm(false)}
        onConfirm={handleDeleteConfirm}
        title={t('events.modal.deleteTitle')}
        confirmLabel={t('events.modal.actions.delete')}
        confirmColor="red"
        loading={deleting}
        icon={<Trash2 className="w-6 h-6 text-[var(--theme-status-error)]" />}
      >
        <p className="text-[var(--theme-text-secondary)]">
          {t('events.modal.deleteConfirm', { name: shownEvent?.name })}
        </p>
        <p className="text-sm text-[var(--theme-text-muted)]">{t('events.modal.deleteWarning')}</p>
        {deleteError && (
          <Alert key={deleteError.attempt} color="error" icon={null} title={deleteError.title}>
            {deleteError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </>
  );
};

export default EventModal;
