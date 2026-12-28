// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useEffect, useRef, useState, useCallback, useMemo } from 'react';
import * as signalR from '@microsoft/signalr';
import { SIGNALR_BASE, APP_EVENTS } from '@utils/constants';
import type { SignalRContextType, SignalRProviderProps, EventHandler } from './types';
// eslint-disable-next-line no-duplicate-imports
import { SIGNALR_EVENTS, SIGNALR_SEED_EVENTS } from './types';
import authService from '@services/auth.service';
import { hubConnectionOptions } from '@services/hubConnection';
import { useMockMode } from '@contexts/useMockMode';
import { SignalRContext } from './SignalRContext.types';
import { InfiniteBackoffRetryPolicy } from './retryPolicy';

export const SignalRProvider: React.FC<SignalRProviderProps> = ({ children }) => {
  const { mockMode } = useMockMode();
  const [isConnected, setIsConnected] = useState(false);
  const [connectionState, setConnectionState] = useState<
    'disconnected' | 'connecting' | 'connected' | 'reconnecting'
  >('connecting');
  const [connectionId, setConnectionId] = useState<string | null>(null);

  const connectionRef = useRef<signalR.HubConnection | null>(null);
  const reconnectTimeoutRef = useRef<NodeJS.Timeout | null>(null);
  const isMountedRef = useRef(true);
  const mockModeRef = useRef(mockMode);
  const isSettingUpRef = useRef(false);
  // Track page visibility state
  const isPageVisibleRef = useRef(!document.hidden);

  // Store event handlers - using Map for better performance
  const eventHandlersRef = useRef<Map<string, Set<EventHandler>>>(new Map());

  // Latest snapshot per SIGNALR_SEED_EVENTS name. Keyed by name because a snapshot replaces the one
  // before it, and emptied the moment a connection is lost or replaced so nothing a dead connection
  // sent can be handed to a subscriber on the next one.
  const seedMessagesRef = useRef<Map<string, unknown[]>>(new Map());

  // Update mock mode ref when it changes
  useEffect(() => {
    mockModeRef.current = mockMode;
  }, [mockMode]);

  // Subscribe to an event
  const on = useCallback((eventName: string, handler: EventHandler) => {
    if (!eventHandlersRef.current.has(eventName)) {
      eventHandlersRef.current.set(eventName, new Set());
    }
    eventHandlersRef.current.get(eventName)!.add(handler);

    const seed = seedMessagesRef.current.get(eventName);
    if (seed) {
      handler(...seed);
    }
  }, []);

  // Unsubscribe from an event
  const off = useCallback((eventName: string, handler: EventHandler) => {
    const handlers = eventHandlersRef.current.get(eventName);
    if (handlers) {
      handlers.delete(handler);
      if (handlers.size === 0) {
        eventHandlersRef.current.delete(eventName);
      }
    }
  }, []);

  // Invoke a hub method
  const invoke = useCallback(async (methodName: string, ...args: unknown[]) => {
    if (
      connectionRef.current &&
      connectionRef.current.state === signalR.HubConnectionState.Connected
    ) {
      try {
        await connectionRef.current.invoke(methodName, ...args);
      } catch (error) {
        console.error(`[SignalR] Error invoking ${methodName}:`, error);
        throw error;
      }
    } else {
      console.warn(`[SignalR] Cannot invoke ${methodName}: not connected`);
    }
  }, []);

  // Setup SignalR connection
  const setupConnection = useCallback(async () => {
    // Don't connect in mock mode
    if (mockModeRef.current) {
      return;
    }

    // Don't connect if page is hidden - wait until visible
    if (!isPageVisibleRef.current) {
      return;
    }

    // Don't connect without a session. The hub authenticates from the session cookie, which is
    // HttpOnly and so unreadable here, and this avoids repeated unauthenticated negotiate/handshake
    // churn. checkAuth, login, logout and the session-revocation handlers in AuthContext keep
    // isAuthenticated in step with whether that cookie names a live session. Access setup
    // must also finish before the server accepts hub negotiations.
    if (!authService.isAuthenticated || authService.authenticationSetupRequired) {
      if (reconnectTimeoutRef.current) {
        clearTimeout(reconnectTimeoutRef.current);
        reconnectTimeoutRef.current = null;
      }
      if (isMountedRef.current) {
        setConnectionState('disconnected');
        setIsConnected(false);
        setConnectionId(null);
      }
      return;
    }

    // Refuse a second setup while one is still under way: a sign-in update or the page coming back
    // into view can call this during the first handshake.
    if (isSettingUpRef.current) {
      return;
    }

    // Check if we already have a valid connection
    if (
      connectionRef.current &&
      (connectionRef.current.state === signalR.HubConnectionState.Connected ||
        connectionRef.current.state === signalR.HubConnectionState.Connecting)
    ) {
      return;
    }

    isSettingUpRef.current = true;

    // Stop any existing connection first
    if (connectionRef.current) {
      try {
        await connectionRef.current.stop();
      } catch (err) {
        // Best-effort cleanup before establishing a fresh connection below. Deliberately silent -
        // not user-actionable and the new connection attempt proceeds regardless.
        console.warn('[SignalR] Error stopping existing connection:', err);
      }
      connectionRef.current = null;
    }

    try {
      // A start after a known failure keeps the outage state until the server answers.
      setConnectionState((prev) => (prev === 'reconnecting' ? prev : 'connecting'));

      const connection = new signalR.HubConnectionBuilder()
        .withUrl(`${SIGNALR_BASE}/downloads`, hubConnectionOptions)
        .withAutomaticReconnect(new InfiniteBackoffRetryPolicy(() => isPageVisibleRef.current))
        // Increase timeout to prevent disconnections during heavy processing
        // Must match server settings: KeepAliveInterval=10s, ClientTimeoutInterval=60s
        .withServerTimeout(60000) // 60 seconds (default: 30 seconds)
        .withKeepAliveInterval(10000) // 10 seconds (default: 15 seconds)
        .configureLogging(signalR.LogLevel.Warning)
        .build();

      // Set up connection lifecycle handlers
      connection.onreconnecting((_error) => {
        seedMessagesRef.current.clear();
        if (isMountedRef.current) {
          setConnectionState('reconnecting');
          setIsConnected(false);
        }
      });

      connection.onreconnected((connectionId: string | undefined) => {
        if (isMountedRef.current) {
          setConnectionState('connected');
          setIsConnected(true);
          setConnectionId(connectionId || null);
        }
      });

      connection.onclose((_error) => {
        // Every stop the app asks for clears or replaces connectionRef first, so a close of the
        // current connection is an outage that began while the tab was hidden (the retry policy
        // pauses then, and the tab-return start picks it up) or the server ending this socket's
        // session. That close forbids the client's own reconnect, so a visible tab starts again on
        // the failed-start timer: a sign-in in another tab of this browser has usually not landed
        // its new cookie yet, and AuthContext starts the socket sooner once that tab says it has.
        if (isMountedRef.current && connectionRef.current === connection) {
          setConnectionState('reconnecting');
          setIsConnected(false);
          setConnectionId(null);
          if (isPageVisibleRef.current) {
            if (reconnectTimeoutRef.current) {
              clearTimeout(reconnectTimeoutRef.current);
            }
            reconnectTimeoutRef.current = setTimeout(() => void setupConnection(), 10000);
          }
        }
      });

      // Set up event dispatchers - these dispatch to our handlers map
      const setupEventDispatchers = () => {
        SIGNALR_EVENTS.forEach((eventName) => {
          // eslint-disable-next-line @typescript-eslint/no-explicit-any
          connection.on(eventName, (...args: any[]) => {
            // Mock mode promises the server reaches nothing. Closing the socket is a round trip, so
            // a message already on the wire can still be delivered after the toggle flips - a
            // DownloadSpeedUpdate arrives every second while a download runs.
            if (mockModeRef.current) {
              return;
            }

            // Dispatch to all registered handlers for this event
            const handlers = eventHandlersRef.current.get(eventName);

            if (SIGNALR_SEED_EVENTS.has(eventName)) {
              seedMessagesRef.current.set(eventName, args);
            }

            if (handlers && handlers.size > 0) {
              handlers.forEach((handler) => {
                try {
                  handler(...args);
                } catch (error) {
                  // Defensive catch-all so one broken consumer handler can't kill the shared
                  // SignalR message loop for every other subscriber. The bug is in the consumer
                  // handler, not this transport - it is that handler's own responsibility to
                  // surface its own failures. Deliberately silent here.
                  console.error(`[SignalR] Error in handler for ${eventName}:`, error);
                }
              });
            }
          });
        });
      };

      seedMessagesRef.current.clear();
      setupEventDispatchers();

      // Start the connection
      await connection.start();

      if (
        isMountedRef.current &&
        !mockModeRef.current &&
        authService.isAuthenticated &&
        !authService.authenticationSetupRequired &&
        connectionRef.current === null
      ) {
        connectionRef.current = connection;
        setConnectionState('connected');
        setIsConnected(true);
        setConnectionId(connection.connectionId || null);
        isSettingUpRef.current = false;
      } else {
        // The provider unmounted, mock mode was switched on while this was still connecting, or a
        // socket started by a later toggle finished opening first and is already in connectionRef.
        // Mock mode and the occupied ref both get their own check because the effect below stops
        // whatever is in connectionRef, and a connection still inside start() is not there yet, so
        // whichever of two racing sockets finishes second closes itself here.
        await connection.stop();
        isSettingUpRef.current = false;
      }
    } catch (error) {
      // Connection failures are already surfaced structurally via connectionState/isConnected,
      // which the connection banner renders from; retry is automatic (InfiniteBackoffRetryPolicy
      // once started, the timer below after a failed start, and the visibility/auth-change
      // listeners). A toast on every transient connect failure would be very noisy (fires on tab
      // switches, brief network blips, etc). Deliberately silent.
      console.error('[SignalR] Connection failed:', error);
      isSettingUpRef.current = false;
      if (isMountedRef.current && !mockModeRef.current && connectionRef.current === null) {
        setConnectionState('reconnecting');
        setIsConnected(false);
        setConnectionId(null);
        // A failed start is outside withAutomaticReconnect, so its retry lives here; 10 s is the
        // retry policy's fourth step (retryPolicy.ts). An attempt that lost to a newer connection
        // fails the check above and stays quiet. An auth-change start can fail while a retry is
        // still pending, so that one is replaced rather than left running as a second chain.
        if (reconnectTimeoutRef.current) {
          clearTimeout(reconnectTimeoutRef.current);
        }
        reconnectTimeoutRef.current = setTimeout(() => void setupConnection(), 10000);
      }
    }
  }, []);

  // Respond to auth session changes by connecting only when authenticated
  // and disconnecting immediately when auth/session is cleared.
  useEffect(() => {
    if (mockMode) {
      return;
    }

    const handleAuthSessionUpdated = () => {
      if (!authService.isAuthenticated || authService.authenticationSetupRequired) {
        if (reconnectTimeoutRef.current) {
          clearTimeout(reconnectTimeoutRef.current);
          reconnectTimeoutRef.current = null;
        }

        const activeConnection = connectionRef.current;
        connectionRef.current = null;
        if (activeConnection) {
          // Best-effort cleanup after auth/session was cleared - connectionRef is already nulled
          // and state reset below regardless of whether stop() succeeds. Deliberately silent.
          activeConnection.stop().catch((err) => {
            console.error('[SignalR] Error stopping connection after auth clear:', err);
          });
        }

        if (isMountedRef.current) {
          setConnectionState('disconnected');
          setIsConnected(false);
          setConnectionId(null);
        }
        return;
      }

      if (isPageVisibleRef.current) {
        setupConnection();
      }
    };

    window.addEventListener(APP_EVENTS.AUTH_SESSION_UPDATED, handleAuthSessionUpdated);
    return () => {
      window.removeEventListener(APP_EVENTS.AUTH_SESSION_UPDATED, handleAuthSessionUpdated);
    };
  }, [mockMode, setupConnection]);

  // Handle page visibility changes
  useEffect(() => {
    if (mockMode) return;

    const handleVisibilityChange = () => {
      const wasVisible = isPageVisibleRef.current;
      isPageVisibleRef.current = !document.hidden;

      if (!wasVisible && isPageVisibleRef.current) {
        // Page became visible
        // Check if we need to reconnect
        if (
          !connectionRef.current ||
          connectionRef.current.state === signalR.HubConnectionState.Disconnected
        ) {
          // Clear any pending reconnection and connect immediately
          if (reconnectTimeoutRef.current) {
            clearTimeout(reconnectTimeoutRef.current);
            reconnectTimeoutRef.current = null;
          }
          setupConnection();
        }
      }
      // When page becomes hidden, we let the connection stay open
      // The server timeout and browser's WebSocket handling will manage it
      // We just won't try to reconnect while hidden
    };

    document.addEventListener('visibilitychange', handleVisibilityChange);

    return () => {
      document.removeEventListener('visibilitychange', handleVisibilityChange);
    };
  }, [mockMode, setupConnection]);

  // Open the connection, and re-open it whenever mock mode is switched back off. The handler
  // registry is owned by the consumers that filled it through `on` and is deliberately left alone
  // here: `on` is a stable callback, so a consumer's own effect never re-runs and would never
  // re-subscribe. setupConnection registers one dispatcher per event name that reads the registry
  // at dispatch time, so a fresh connection serves every handler still in it.
  useEffect(() => {
    isMountedRef.current = true;
    let connectionStartTimeout: NodeJS.Timeout | null = null;

    // Don't connect in mock mode. The cleanup below has already stopped the live connection, and
    // the held snapshots go with it - `on` hands the newest one to whoever subscribes next, and
    // that message is real server state.
    if (mockMode) {
      seedMessagesRef.current.clear();
      setConnectionState('disconnected');
      setIsConnected(false);
      return;
    }

    // React Strict Mode double-invokes this: the cleanup between the two runs clears the timer the
    // first run scheduled, so only the second one reaches setupConnection, which then refuses a
    // second connection while one is being set up or is already open.
    connectionStartTimeout = setTimeout(() => {
      setupConnection();
    }, 0);

    // Cleanup function
    return () => {
      if (connectionStartTimeout) {
        clearTimeout(connectionStartTimeout);
        connectionStartTimeout = null;
      }

      isMountedRef.current = false;

      // Clear any pending reconnection attempts
      if (reconnectTimeoutRef.current) {
        clearTimeout(reconnectTimeoutRef.current);
        reconnectTimeoutRef.current = null;
      }

      // Stop the connection if it exists
      if (connectionRef.current) {
        const connToStop = connectionRef.current;
        connectionRef.current = null;
        // Best-effort cleanup on unmount or on mock mode being switched on - the socket is going
        // either way and nothing is left to notify. Deliberately silent.
        connToStop.stop().catch((err) => {
          console.error('[SignalR] Error stopping connection:', err);
        });
      }

      isSettingUpRef.current = false;
    };
  }, [mockMode, setupConnection]);

  // Memoize the context value to prevent unnecessary re-renders
  const value: SignalRContextType = useMemo(
    () => ({
      isConnected,
      connectionState,
      on,
      off,
      invoke,
      connectionId
    }),
    [isConnected, connectionState, on, off, invoke, connectionId]
  );

  return <SignalRContext.Provider value={value}>{children}</SignalRContext.Provider>;
};
