import React, { useState, useEffect, useCallback, useRef, type ReactNode } from 'react';
import { storage } from '@utils/storage';
import { getErrorMessage } from '@utils/error';
import ApiService from '@services/api.service';
import { useAuth } from '@contexts/useAuth';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId
} from '@contexts/SignalRContext/types';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useActiveExpiry } from '@hooks/useActiveExpiry';
import { filterActiveEvents, nextFutureTimestamp } from '@utils/eventUtils';
import { parseUtcDate } from '@utils/timezone';
import type {
  Event,
  CreateEventRequest,
  UpdateEventRequest,
  SaveResult,
  EventDataStackMode
} from '../types';
import { EventContext } from './EventContext.types';
import { pruneMissingEventIds } from './TimeFilterContext.utils';
import MockDataService from '../test/mockData.service';

/** The reset tables whose rows this list holds; a failed reset of any of them reads it again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['Events'];

interface EventProviderProps {
  children: ReactNode;
  mockMode?: boolean;
}

export const EventProvider: React.FC<EventProviderProps> = ({ children, mockMode = false }) => {
  const { hasSession, authMode, sessionId, isLoading: authLoading } = useAuth();
  const { on, off, isConnected } = useSignalR();
  const { selectedEventIds, setSelectedEventIds, timeRange, setTimeRange } = useTimeFilter();
  const [events, setEvents] = useState<Event[]>([]);
  const [activeEvents, setActiveEvents] = useState<Event[]>([]);
  const [listReadFailed, setListReadFailed] = useState(false);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const refreshEventsRef = useRef<(() => Promise<void>) | undefined>(undefined);
  // Monotonic id claimed by each refreshEvents call. Only the call still holding the latest id
  // when its response lands may write any of this context's state - see the guard in refreshEvents.
  const refreshRequestIdRef = useRef(0);
  // Claimed by each start or end read. That read answers only the active list, so it never claims
  // the refresh id above: doing so would drop the newer event list an event change read brings.
  const boundaryRequestIdRef = useRef(0);
  // The id of the last start or end read whose answer was stored. A refresh sent before that read
  // carries an older active list, so it must not write it over the newer one.
  const storedBoundaryIdRef = useRef(0);
  const hasLoadedRef = useRef(false);

  // Restore selected event ID from localStorage
  const [selectedEventId, setSelectedEventIdState] = useState<number | null>(() => {
    const saved = storage.getItem('lancache_selected_event_id');
    return saved ? parseInt(saved, 10) : null;
  });

  // Data stack mode: 'eventOnly' or 'eventAndCurrent'
  const [dataStackMode, setDataStackModeState] = useState<EventDataStackMode>(() => {
    const saved = storage.getItem('lancache_event_data_stack_mode');
    return (saved as EventDataStackMode) || 'eventOnly';
  });

  // Computed: get selected event object
  const selectedEvent = selectedEventId
    ? events.find((e) => e.id === selectedEventId) || null
    : null;

  // Persist selected event ID
  const setSelectedEventId = useCallback((id: number | null) => {
    setSelectedEventIdState(id);
    if (id !== null) {
      storage.setItem('lancache_selected_event_id', id.toString());
    } else {
      storage.removeItem('lancache_selected_event_id');
    }
  }, []);

  // Persist data stack mode
  const setDataStackMode = useCallback((mode: EventDataStackMode) => {
    setDataStackModeState(mode);
    storage.setItem('lancache_event_data_stack_mode', mode);
  }, []);

  // Fetch all events
  const refreshEvents = useCallback(async () => {
    // Claim the latest request id up front. Several call sites can overlap (SignalR handlers
    // fire refreshEvents without awaiting, the mount effect re-runs whenever this callback's
    // identity changes), so an older call can resolve after a newer one already updated the
    // list. Without this guard that stale write used to delete a selection the newer list
    // still supports (the prune effect below then also removes that id from
    // `selectedEventIds` once it re-checks against the newer `events`).
    const requestId = ++refreshRequestIdRef.current;
    const boundaryIdAtSend = boundaryRequestIdRef.current;
    if (!hasLoadedRef.current) {
      setLoading(true);
    }

    if (mockMode) {
      setError(null);
      const mockEvents = MockDataService.generateMockEvents();
      const now = Date.now();
      setEvents(mockEvents);
      setActiveEvents(filterActiveEvents(mockEvents, now));
      if (selectedEventId && !mockEvents.some((event) => event.id === selectedEventId)) {
        setSelectedEventId(null);
      }
      hasLoadedRef.current = true;
      setLoading(false);
      return;
    }

    try {
      // Fetch both endpoints independently so active events can still show for guests
      // even if the full event list is unavailable.
      const [allEventsResult, activeResult] = await Promise.allSettled([
        ApiService.getEvents(),
        ApiService.getActiveEvents()
      ]);

      // A newer call claimed the id while this one was in flight. Both lists come from the same
      // settled pair, so writing any single field now would splice a stale snapshot into the fresh
      // one: the newer call's `events` beside this call's `activeEvents`, or this call's failure
      // message on top of the newer call's success, with nothing scheduled to correct it. Skip
      // every write and let the newer call own the whole result.
      if (requestId !== refreshRequestIdRef.current) {
        return;
      }

      setListReadFailed(allEventsResult.status === 'rejected');

      // The error on screen stays until this pair answers, so a Retry keeps its box; the pair's
      // own result is written once below.
      let failure: string | null = null;
      if (activeResult.status === 'fulfilled') {
        // A start or end read sent after this pair may already have stored a newer active list.
        if (storedBoundaryIdRef.current <= boundaryIdAtSend) setActiveEvents(activeResult.value);
      } else {
        failure = getErrorMessage(activeResult.reason);
        console.error('Failed to fetch active events:', activeResult.reason);
      }

      if (allEventsResult.status === 'fulfilled') {
        const allEvents = allEventsResult.value;
        setEvents(allEvents);

        // Clear selected event if it no longer exists
        if (selectedEventId && !allEvents.find((e) => e.id === selectedEventId)) {
          setSelectedEventId(null);
        }
      } else {
        // The full list is the privileged half of the pair. The identity reset below is what keeps
        // an administrator's events from reaching the guest who replaces them, so a failed read
        // empties the list only for a guest, whose rejection is the normal answer and not worth an
        // error banner. An administrator keeps the events on screen and is told the read failed.
        if (authMode === 'authenticated') {
          if (failure === null) failure = getErrorMessage(allEventsResult.reason);
          console.error('Failed to fetch events:', allEventsResult.reason);
        } else {
          setEvents([]);
        }
      }
      setError(failure);
    } finally {
      // Only the call still holding the latest id clears the flag. A superseded call finishing
      // first would hide the initial loading state while the newer refresh is still running.
      if (requestId === refreshRequestIdRef.current) {
        hasLoadedRef.current = true;
        setLoading(false);
      }
    }
  }, [authMode, mockMode, selectedEventId, setSelectedEventId]);

  // Initial load - fetch when authenticated or in guest mode
  const hasAccess = hasSession;

  // Which session the state above belongs to. Two guest sessions are as different as a guest and an
  // administrator here, so the id is part of it: a swap between sessions of the same kind moves
  // neither authMode nor hasAccess, and refreshEvents keeps its identity, so nothing else would
  // notice the handoff.
  const sessionIdentity = `${authMode}:${sessionId ?? ''}:${mockMode ? 'mock' : 'live'}`;
  const loadedIdentityRef = useRef(sessionIdentity);

  useEffect(() => {
    if (loadedIdentityRef.current !== sessionIdentity) {
      loadedIdentityRef.current = sessionIdentity;
      // Claiming a fresh id first is what retires the previous session's in-flight calls: they
      // fail the guard in refreshEvents when they land and write nothing. Without the reset the
      // provider keeps serving whatever the last session loaded, and hasLoadedRef keeps the loader
      // suppressed for a session that has fetched nothing yet.
      refreshRequestIdRef.current++;
      hasLoadedRef.current = false;
      setEvents([]);
      setListReadFailed(false);
      setActiveEvents([]);
      setError(null);
      // A session that can still fetch goes back to the state the first load had; one that cannot,
      // which is what a logout leaves behind, settles as empty instead of spinning forever.
      setLoading(mockMode || authLoading || hasAccess);
    }

    if (mockMode || (!authLoading && hasAccess)) {
      refreshEvents();
    }
  }, [authLoading, hasAccess, mockMode, sessionIdentity, refreshEvents]);

  // The four Event* broadcasts are the only thing that moves this list, and none of them is
  // delivered while the socket is down, so the picker keeps offering a deleted event until
  // something else refreshes. Mock data has no server behind it, and the list endpoints need a
  // session, so both are left out the way the load effect above leaves them out.
  useReconnectRefetch(isConnected, () => {
    if (mockMode || !hasAccess) return;
    void refreshEvents();
  });

  useEffect(
    () => () => {
      refreshRequestIdRef.current += 1;
    },
    []
  );

  // Wake at the next event start or end so activeEvents updates without waiting for a broadcast.
  const activeEventBoundary = useActiveExpiry(
    nextFutureTimestamp(
      [...events, ...activeEvents].flatMap((event) => [event.startTimeUtc, event.endTimeUtc])
    ),
    (mockMode || hasAccess) && (events.length > 0 || activeEvents.length > 0)
  );
  const previousEventBoundaryRef = useRef<string | null>(activeEventBoundary);

  useEffect(() => {
    const previous = previousEventBoundaryRef.current;
    previousEventBoundaryRef.current = activeEventBoundary;
    if (!previous || previous === activeEventBoundary) return;
    if (parseUtcDate(previous).getTime() > Date.now()) return;

    // Demo Mode has no server to ask; the render at the boundary already re-reads the clock below.
    if (mockMode) return;

    if (hasAccess) {
      // Any refreshEvents call sent after this read, a session change or an unmount moves the
      // refresh id and retires it, since that call's pair is newer; a later start or end read
      // retires it too.
      const refreshId = refreshRequestIdRef.current;
      const boundaryId = ++boundaryRequestIdRef.current;
      void ApiService.getActiveEvents()
        .then((active) => {
          if (refreshId !== refreshRequestIdRef.current) return;
          if (boundaryId !== boundaryRequestIdRef.current) return;
          storedBoundaryIdRef.current = boundaryId;
          setActiveEvents(active);
        })
        .catch((err) => {
          console.error('Failed to refresh active events:', err);
        });
    }
  }, [activeEventBoundary, hasAccess, mockMode]);

  // The server judges "active" on its own clock, and its answer can be late, missing after a failed
  // read, or taken on a clock behind this browser's. What is shown follows this browser's clock:
  // the stored answer's events that are still running, plus listed events that have started here.
  // The start and end timer above re-renders this provider at each boundary, so an event leaves at
  // its end and joins at its start whichever read answers first, or if none does.
  // When the latest list read answered, the list names every event that exists, so a stored active
  // event it no longer holds was deleted. When that read failed, the kept list may still hold an
  // event deleted since, so it adds nothing; a guest's list read is always refused and lands here.
  const nowMs = Date.now();
  const listedIds = new Set(events.map((event) => event.id));
  const answeredActive = filterActiveEvents(activeEvents, nowMs).filter(
    (event) => listReadFailed || listedIds.has(event.id)
  );
  const answeredIds = new Set(answeredActive.map((event) => event.id));
  const shownActiveEvents = listReadFailed
    ? answeredActive
    : [
        ...answeredActive,
        ...filterActiveEvents(events, nowMs).filter((event) => !answeredIds.has(event.id))
      ];

  // Drop dashboard-filter event ids whose event no longer exists - covers deleteEvent, the
  // EventDeleted/EventsCleared SignalR handlers, any other path that shrinks `events`, and a
  // user ticking an id that a failed refresh left stale in the picker, since all of them go
  // through this same state. Only when the prune leaves nothing selected does the dashboard
  // return to the normal live view; if other selected events survive, the chosen time range
  // still applies to them and must be left alone. Watches `selectedEventIds` as well as `events`
  // so a newly-ticked stale id is re-checked immediately rather than waiting on the next events
  // refresh; this cannot loop because pruneMissingEventIds returns the same array reference when
  // nothing is removed, so a no-op prune never reaches setSelectedEventIds.
  useEffect(() => {
    const pruned = pruneMissingEventIds(selectedEventIds, events);
    if (pruned !== selectedEventIds) {
      setSelectedEventIds(pruned);
      if (pruned.length === 0 && timeRange !== 'live') {
        setTimeRange('live');
      }
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [events, selectedEventIds]);

  // CRUD operations
  const createEvent = useCallback(
    async (data: CreateEventRequest): Promise<Event> => {
      const created = await ApiService.createEvent(data);
      setEvents((current) => [...current.filter((item) => item.id !== created.id), created]);
      // The dialog stays locked until this resolves, so it does not wait for the list read.
      void refreshEvents();
      return created;
    },
    [refreshEvents]
  );

  const updateEvent = useCallback(
    async (id: number, data: UpdateEventRequest): Promise<SaveResult<Event, Event>> => {
      const result = await ApiService.updateEvent(id, data);
      if (result.status === 'saved') {
        setEvents((current) =>
          current.map((item) => (item.id === result.saved.id ? result.saved : item))
        );
        setActiveEvents((current) =>
          current.map((item) => (item.id === result.saved.id ? result.saved : item))
        );
        void refreshEvents();
      }
      return result;
    },
    [refreshEvents]
  );

  const deleteEvent = useCallback(
    async (id: number): Promise<void> => {
      await ApiService.deleteEvent(id);
      if (selectedEventId === id) {
        setSelectedEventId(null);
      }
      setEvents((current) => current.filter((item) => item.id !== id));
      setActiveEvents((current) => current.filter((item) => item.id !== id));
      // The dialog stays locked until this resolves, so it does not wait for the list read.
      void refreshEvents();
    },
    [selectedEventId, setSelectedEventId, refreshEvents]
  );

  // Keep ref updated for SignalR handlers
  useEffect(() => {
    refreshEventsRef.current = refreshEvents;
  }, [refreshEvents]);

  // Listen for SignalR events
  useEffect(() => {
    const handleEventCreated = () => {
      refreshEventsRef.current?.();
    };

    const handleEventUpdated = () => {
      refreshEventsRef.current?.();
    };

    const handleEventDeleted = () => {
      refreshEventsRef.current?.();
    };

    const handleEventsCleared = () => {
      // All events were cleared via Database Management - refresh to clear the list
      refreshEventsRef.current?.();
    };

    // A reset can fail after its delete was committed, and then EventsCleared never goes out.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      refreshEventsRef.current?.();
    };

    on('EventCreated', handleEventCreated);
    on('EventUpdated', handleEventUpdated);
    on('EventDeleted', handleEventDeleted);
    on('EventsCleared', handleEventsCleared);
    on('DatabaseResetProgress', handleDatabaseResetProgress);

    return () => {
      off('EventCreated', handleEventCreated);
      off('EventUpdated', handleEventUpdated);
      off('EventDeleted', handleEventDeleted);
      off('EventsCleared', handleEventsCleared);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
  }, [on, off]);

  return (
    <EventContext.Provider
      value={{
        events,
        activeEvents: shownActiveEvents,
        selectedEventId,
        selectedEvent,
        dataStackMode,
        loading,
        error,
        setSelectedEventId,
        setDataStackMode,
        createEvent,
        updateEvent,
        deleteEvent,
        refreshEvents
      }}
    >
      {children}
    </EventContext.Provider>
  );
};
