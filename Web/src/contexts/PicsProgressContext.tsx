// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useEffect, useState, useCallback, useRef, type ReactNode } from 'react';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useAuth } from '@contexts/useAuth';
import ApiService from '@services/api.service';
import type {
  DepotMappingStartedEvent,
  DepotMappingProgressEvent,
  DepotMappingCompleteEvent
} from '@contexts/SignalRContext/types';
import { PicsProgressContext, type PicsProgress } from './PicsProgressContext.types';
import { sessionStore } from '@utils/storage';

interface PicsProgressProviderProps {
  children: ReactNode;
  mockMode?: boolean;
}

type ProgressWrite = (prev: PicsProgress | null) => PicsProgress | null;

export const PicsProgressProvider: React.FC<PicsProgressProviderProps> = ({
  children,
  mockMode = false
}: PicsProgressProviderProps) => {
  const signalR = useSignalR();
  const { authMode, isLoading: authLoading } = useAuth();
  // PICS rebuild progress is admin-only; guests shouldn't poll it
  const hasAccess = authMode === 'authenticated';

  // Initialize progress from sessionStorage cache if available
  const [progress, setProgress] = useState<PicsProgress | null>(() =>
    sessionStore.getJSON<PicsProgress>('pics_progress_cache')
  );

  // The cache above keeps the last numbers on screen across a reload, so a non-null progress says
  // nothing about what this page load knows - the blob can predate an API key being added or a data
  // reset. This flag is the one signal that separates "not read yet" from "read, and the answer is
  // no", so it starts set on every page load whether or not a cache was restored.
  const [isLoading, setIsLoading] = useState(true);
  // Set only after a good answer arrives from /api/depots/rebuild/progress on this page load, so
  // a failed read cannot turn a restored sessionStorage blob into an authoritative zero count.
  const [isProgressKnown, setIsProgressKnown] = useState(false);
  // The mount, a reconnect and a scan-mode change can overlap; only the newest read writes.
  const progressRequestRef = useRef(0);
  // Pushes that landed while the newest read is out, laid onto its answer; null while no read is out.
  const writesSinceReadRef = useRef<ProgressWrite[] | null>(null);
  // The pushes below subscribe once, so they read what the page holds through this ref.
  const progressRef = useRef(progress);
  progressRef.current = progress;

  const fetchProgress = async (skipAuthCheck = false) => {
    if (mockMode) {
      setIsLoading(false);
      return;
    }

    // Skip fetch if auth is loading or user doesn't have access (unless explicitly skipped for SignalR recovery)
    if (!skipAuthCheck && (authLoading || !hasAccess)) {
      return;
    }

    const request = ++progressRequestRef.current;
    const writes: ProgressWrite[] = [];
    writesSinceReadRef.current = writes;
    try {
      const response = await fetch('/api/depots/rebuild/progress', ApiService.getFetchOptions());
      if (response.ok) {
        const data: PicsProgress = await response.json();
        if (request !== progressRequestRef.current) return;
        // The server holds its busy flag while it disconnects from Steam after the crawl has
        // ended, so any terminal phase is a finished crawl whatever that flag says.
        const settled: PicsProgress =
          data.status === 'completed' || data.status === 'canceled' || data.status === 'failed'
            ? { ...data, isProcessing: false }
            : data;
        const next = writes.reduce<PicsProgress | null>((shown, write) => write(shown), settled);
        setProgress(next);
        setIsProgressKnown(true);
        if (next) {
          sessionStore.setItem('pics_progress_cache', JSON.stringify(next));
        }
      }
    } catch (error) {
      // Background poll (mount + SignalR reconnect recovery). The sessionStorage cache and
      // SignalR push events keep the UI reasonably fresh even if one poll fails. Deliberately
      // silent - a toast on every transient poll failure would be noise, not signal.
      console.error('[PicsProgress] Failed to fetch progress:', error);
    } finally {
      if (request === progressRequestRef.current) {
        writesSinceReadRef.current = null;
        setIsLoading(false);
      }
    }
  };

  const refreshProgress = async () => {
    await fetchProgress();
  };

  // Drops every read still out, for a caller that reads again; that read ends the wait.
  const dropProgressReads = useCallback(() => {
    progressRequestRef.current += 1;
    writesSinceReadRef.current = null;
  }, []);

  // A change made here while a read is out is newer than that read's answer, so it is laid onto
  // that answer the same way a push is.
  const updateProgress = useCallback(
    (updater: (prev: PicsProgress | null) => PicsProgress | null) => {
      writesSinceReadRef.current?.push(updater);
      setProgress(updater);
    },
    []
  );

  const createDefaultProgress = useCallback(
    (): PicsProgress => ({
      isProcessing: false,
      status: 'idle',
      totalApps: 0,
      processedApps: 0,
      totalBatches: 0,
      processedBatches: 0,
      progressPercent: 0,
      depotMappingsFound: 0,
      crawlIntervalHours: 0,
      crawlIncrementalMode: true
    }),
    []
  );

  // The cached blob above was written by a live session and holds real depot numbers, so it is
  // dropped the moment the reader switches to mock mode rather than staying on screen.
  useEffect(() => {
    if (mockMode) {
      dropProgressReads();
      writesSinceReadRef.current = null;
      setProgress(null);
      setIsProgressKnown(false);
    }
  }, [mockMode, dropProgressReads]);

  // Initial fetch - only when auth is ready and user has access
  useEffect(() => {
    if (authLoading) {
      return;
    }
    if (!mockMode && hasAccess) {
      fetchProgress();
      return;
    }
    // Nothing is going to answer on this page load: mock mode serves no progress and the route is
    // admin-only. Leaving the flag set would hold every consumer in a wait that never ends.
    setIsProgressKnown(false);
    setIsLoading(false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mockMode, authLoading, hasAccess]);

  // Re-fetch state on reconnection to recover from messages missed during connection loss.
  // Access changes while connected are already handled by the fetch effect above.
  useReconnectRefetch(signalR.isConnected, () => {
    if (mockMode || authLoading || !hasAccess) return;
    fetchProgress();
  });

  // Listen for real-time depot mapping updates via SignalR
  useEffect(() => {
    if (mockMode) return;

    const handleDepotMappingStarted = (event: DepotMappingStartedEvent): ProgressWrite => {
      const startTime = event.startTime || new Date().toISOString();
      return (prev) => ({
        ...(prev ?? createDefaultProgress()),
        isProcessing: true,
        status: event.status,
        stageKey: event.stageKey,
        context: event.context,
        totalApps: event.totalApps || prev?.totalApps || 0,
        processedApps: event.processedApps || 0,
        // Backend sends 'percentComplete', map it to 'progressPercent'
        progressPercent: event.percentComplete ?? event.progressPercent ?? 0,
        startTime
      });
    };

    const handleDepotMappingProgress = (event: DepotMappingProgressEvent): ProgressWrite => {
      return (prev) =>
        prev
          ? {
              ...prev,
              isProcessing: true,
              stageKey: event.stageKey,
              context: event.context,
              totalApps: event.totalApps || prev.totalApps,
              processedApps: event.processedApps || prev.processedApps,
              totalBatches: event.totalBatches || prev.totalBatches,
              processedBatches: event.processedBatches || prev.processedBatches,
              // Backend sends 'percentComplete', map it to 'progressPercent'
              progressPercent: event.percentComplete,
              depotMappingsFound: event.depotMappingsFound || prev.depotMappingsFound,
              failedBatches: event.failedBatches,
              remainingApps: event.remainingApps
            }
          : null;
    };

    const handleDepotMappingComplete = (event: DepotMappingCompleteEvent): ProgressWrite => {
      const now = new Date().toISOString();

      // Handle both success and failure cases
      const isSuccess = event.success && !event.canceled;

      return (prev) =>
        prev
          ? {
              ...prev,
              isProcessing: false,
              status: event.status,
              stageKey: event.stageKey,
              context: event.context,
              progressPercent: isSuccess ? 100 : prev.progressPercent,
              processedApps: event.totalApps || prev.totalApps,
              processedBatches: event.totalBatches || prev.totalBatches,
              depotMappingsFound: event.depotMappingsFound || prev.depotMappingsFound,
              // Only update lastCrawlTime and nextCrawlIn on success
              lastCrawlTime: isSuccess ? now : prev.lastCrawlTime,
              nextCrawlIn:
                isSuccess && prev.crawlIntervalHours
                  ? prev.crawlIntervalHours * 3600
                  : prev.nextCrawlIn,
              // Store error message if present
              errorMessage: event.error || null
            }
          : null;
    };

    // A push while a read is out is laid onto that read's answer, so a phase-only GET keeps
    // stageKey and context. With nothing shown and no read out, the read starts first and this
    // push joins its queue.
    const pushed =
      <T,>(handle: (event: T) => ProgressWrite) =>
      (event: T) => {
        const write = handle(event);
        if (progressRef.current === null && writesSinceReadRef.current === null) {
          void fetchProgress();
        }
        writesSinceReadRef.current?.push(write);
        setProgress(write);
      };
    const onStarted = pushed(handleDepotMappingStarted);
    const onProgress = pushed(handleDepotMappingProgress);
    const onComplete = pushed(handleDepotMappingComplete);
    const onCrawlModeChanged = () => {
      void fetchProgress();
    };

    signalR.on('DepotMappingStarted', onStarted);
    signalR.on('DepotMappingProgress', onProgress);
    signalR.on('DepotMappingComplete', onComplete);
    signalR.on('DepotCrawlModeChanged', onCrawlModeChanged);

    return () => {
      signalR.off('DepotMappingStarted', onStarted);
      signalR.off('DepotMappingProgress', onProgress);
      signalR.off('DepotMappingComplete', onComplete);
      signalR.off('DepotCrawlModeChanged', onCrawlModeChanged);
    };
    // fetchProgress reads only mockMode and the auth state from its render, all listed here.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [signalR, mockMode, authLoading, hasAccess, createDefaultProgress]);

  return (
    <PicsProgressContext.Provider
      value={{
        progress,
        isLoading,
        isProgressKnown,
        refreshProgress,
        updateProgress,
        dropProgressReads
      }}
    >
      {children}
    </PicsProgressContext.Provider>
  );
};
