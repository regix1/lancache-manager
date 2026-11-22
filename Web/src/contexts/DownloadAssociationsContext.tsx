import React, { useState, useCallback, useRef, useEffect, type ReactNode } from 'react';
import ApiService from '@services/api.service';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId
} from '@contexts/SignalRContext/types';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import type { EventSummary } from '../types';
import {
  DownloadAssociationsContext,
  type DownloadAssociations,
  type AssociationsCache
} from './DownloadAssociationsContext.types';

/** The reset tables whose rows these labels hold; a failed reset of any of them reads them again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['Events'];

interface DownloadAssociationsProviderProps {
  children: ReactNode;
}

export const DownloadAssociationsProvider: React.FC<DownloadAssociationsProviderProps> = ({
  children
}) => {
  const { on, off, isConnected } = useSignalR();
  const { authMode } = useAuth();
  const { mockMode } = useMockMode();
  const { notifyError } = useErrorHandler();
  const isAdmin = authMode === 'authenticated';
  const [associations, setAssociations] = useState<AssociationsCache>({});
  const [loading, setLoading] = useState(false);
  const [refreshVersion, setRefreshVersion] = useState(0);
  const fetchedIds = useRef<Set<number>>(new Set());
  const associationsRequestRef = useRef(0);
  const refreshDebounceRef = useRef<NodeJS.Timeout | null>(null);
  const lastRefreshTimeRef = useRef<number>(0);

  const isAdminRef = useRef(isAdmin);
  isAdminRef.current = isAdmin;

  const fetchAssociations = useCallback(
    async (downloadIds: number[]) => {
      // Batch download events endpoint is admin-only
      if (!isAdminRef.current) return;
      // The generated download ids exist only in the browser, so asking the server which events
      // they belong to answers nothing and still costs a request.
      if (mockMode) return;

      // Filter out already fetched IDs
      const newIds = downloadIds.filter((id) => !fetchedIds.current.has(id));
      if (newIds.length === 0) return;

      const request = associationsRequestRef.current;
      setLoading(true);
      try {
        // Use batch endpoint - single API call for all IDs
        const results = await ApiService.getBatchDownloadEvents(newIds);
        // A refresh while this request ran makes its answer stale; the refetch that refresh started asks again.
        if (request !== associationsRequestRef.current) return;

        const newAssociations: AssociationsCache = {};
        for (const [idStr, data] of Object.entries(results)) {
          const id = Number(idStr);
          fetchedIds.current.add(id);
          newAssociations[id] = {
            events: data.events.map((e) => ({
              id: e.id,
              name: e.name,
              colorIndex: e.colorIndex
            }))
          };
        }

        setAssociations((prev) => ({ ...prev, ...newAssociations }));
      } catch (err) {
        // Best-effort enrichment fetch (event tags for the downloads list); can fire repeatedly as
        // new download IDs scroll into view, so a toast per failure would be noisy. Downloads still
        // render without their event tags. Deliberately silent.
        notifyError('Failed to load download event tags', err, {
          silent: true,
          logLabel: 'Failed to fetch download associations'
        });
      } finally {
        setLoading(false);
      }
    },
    [mockMode, notifyError]
  );

  const getAssociations = useCallback(
    (downloadId: number): DownloadAssociations => {
      return associations[downloadId] || { events: [] };
    },
    [associations]
  );

  const clearCache = useCallback(() => {
    setAssociations({});
    fetchedIds.current.clear();
  }, []);

  // Remove a specific event from all cached associations
  const removeEventFromCache = useCallback((eventId: number) => {
    setAssociations((prev) => {
      const updated: AssociationsCache = {};
      for (const [downloadId, assoc] of Object.entries(prev)) {
        updated[Number(downloadId)] = {
          ...assoc,
          events: assoc.events.filter((e: EventSummary) => e.id !== eventId)
        };
      }
      return updated;
    });
  }, []);

  // Listen for SignalR events to keep cache in sync
  useEffect(() => {
    // Clear cache when downloads are refreshed or an event's dates change, since either changes
    // which events each download falls inside.
    // Debounced to prevent rapid re-renders when multiple DownloadsRefresh events fire
    const handleDownloadsRefresh = () => {
      // Always clear fetchedIds immediately so new fetches will work
      fetchedIds.current.clear();
      associationsRequestRef.current += 1;

      // Debounce the refresh version increment to prevent flickering
      // Only trigger re-fetch if 500ms has passed since last refresh
      const now = Date.now();
      if (now - lastRefreshTimeRef.current < 500) {
        // Too soon - schedule a delayed refresh instead
        if (refreshDebounceRef.current) {
          clearTimeout(refreshDebounceRef.current);
        }
        refreshDebounceRef.current = setTimeout(() => {
          lastRefreshTimeRef.current = Date.now();
          setRefreshVersion((v) => v + 1);
          refreshDebounceRef.current = null;
        }, 500);
      } else {
        // Enough time has passed - refresh immediately
        lastRefreshTimeRef.current = now;
        setRefreshVersion((v) => v + 1);
      }
    };

    const handleEventDeleted = (eventId: number) => {
      removeEventFromCache(eventId);
      handleDownloadsRefresh();
    };

    // Clear all event associations when events table is cleared
    const handleEventsCleared = () => {
      setAssociations((prev) => {
        const updated: AssociationsCache = {};
        for (const [downloadId, assoc] of Object.entries(prev)) {
          updated[Number(downloadId)] = {
            ...assoc,
            events: [] // Clear all events
          };
        }
        return updated;
      });
      // The reset sends this after it commits; dropping in-flight answers keeps a reply read before the
      // delete from bringing the labels back.
      associationsRequestRef.current += 1;
    };

    // A reset can fail after its delete was committed, and then EventsCleared never goes out, so the
    // labels are read again.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      handleDownloadsRefresh();
    };

    on('EventCreated', handleDownloadsRefresh);
    on('EventUpdated', handleDownloadsRefresh);
    on('EventDeleted', handleEventDeleted);
    on('DownloadsRefresh', handleDownloadsRefresh);
    on('EventsCleared', handleEventsCleared);
    on('DatabaseResetProgress', handleDatabaseResetProgress);

    return () => {
      off('EventCreated', handleDownloadsRefresh);
      off('EventUpdated', handleDownloadsRefresh);
      off('EventDeleted', handleEventDeleted);
      off('DownloadsRefresh', handleDownloadsRefresh);
      off('EventsCleared', handleEventsCleared);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
      // Clear any pending debounce timeout
      if (refreshDebounceRef.current) {
        clearTimeout(refreshDebounceRef.current);
      }
    };
  }, [on, off, removeEventFromCache]);

  // An event change or a downloads refresh missed while the socket was down leaves labels cached
  // wrong with nothing to correct them. Same body as the DownloadsRefresh handler above, without its
  // debounce: a reconnect arrives once, not in a burst.
  useReconnectRefetch(isConnected, () => {
    fetchedIds.current.clear();
    associationsRequestRef.current += 1;
    setRefreshVersion((v) => v + 1);
  });

  return (
    <DownloadAssociationsContext.Provider
      value={{
        associations,
        loading,
        fetchAssociations,
        getAssociations,
        clearCache,
        refreshVersion
      }}
    >
      {children}
    </DownloadAssociationsContext.Provider>
  );
};
