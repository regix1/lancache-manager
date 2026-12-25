import i18n from '@/i18n';
import { antiforgeryHeaders } from '../utils/antiforgery';
import { API_BASE } from '../utils/constants';
import { isAbortError } from '../utils/error';
import { getEffectiveTimezone } from '../utils/timezone';
import { hasRecentUserInteraction } from '../utils/userInteractionTracker';
import { LONG_CHANGE_TIMEOUT_MS, SAVE_TIMEOUT_MS } from '../utils/saveQueue';
import { ApiError, assertOk, assertOkOrGone, buildApiError } from './apiError';
import type {
  DataImportStatusResponse,
  OperationStatusResponse
} from '@contexts/notifications/recoveryStatusResponses';
import type {
  OperationStatus,
  PrefillSessionStatus,
  DaemonSessionStatus,
  DaemonSessionHealth,
  DaemonAuthState
} from '../types/operations';
import {
  isIntegrationReason,
  type IntegrationAccess,
  type CacheInfo,
  type CacheSizeInfo,
  type CacheSizeScanningInfo,
  type CacheSizeUnavailableInfo,
  type CacheSizeScanStartInfo,
  type OperationStartResponse,
  type TriggerAllResponse,
  type ClientStat,
  type ServiceStat,
  type ProcessingStatus,
  type ClearCacheResponse,
  type LogFileDeleteResponse,
  type DashboardStats,
  type CachedCorruptionDetectionResponse,
  type CorruptionDetectionMethod,
  type CorruptionScanHistoryResponse,
  type CorruptedChunkDetail,
  type GameCacheInfo,
  type ServiceCacheInfo,
  type UnmappedService,
  type DatasourceLogPosition,
  type DatasourceServiceCounts,
  type Event,
  type EventCompareResponse,
  type CreateEventRequest,
  type UpdateEventRequest,
  type SaveResult,
  type CacheScanBlockedResponse,
  type Download,
  type DownloadSpeedSnapshot,
  type SpeedHistorySnapshot,
  type ClientGroup,
  type ClientGroupConflict,
  type CreateClientGroupRequest,
  type CreateClientGroupResponse,
  type CreateClientGroupResult,
  type UpdateClientGroupRequest,
  type UpdateClientGroupResult,
  type SetMembersResponse,
  type SetMembersResult,
  type StatsExclusionsResponse,
  type ClientExclusionRule,
  type EpicGameMappingDto,
  type EpicMappingStats,
  type DaemonStatusDto,
  type EpicMappingAuthStatus,
  type EpicScheduleStatus,
  type XboxGameMappingDto,
  type XboxMappingStats,
  type XboxMappingAuthStatus,
  type IntegrationLoginRequest,
  type PicsStatus,
  type OrphanedDownloadsResponse,
  type CredentialChallenge,
  type PrefillLoginEnding,
  type VersionResponse
} from '../types';
import type { StructuralScanMode } from '../types/corruptionScan';
import type { ImportResult, ValidationResult } from '../types/migration';
import type { DashboardBatchResponse } from '../contexts/DashboardDataContext/types';
import type {
  NotificationMode,
  NotificationDisplayMode,
  GameDetectionScanMode,
  ServiceScheduleInfo,
  ScheduleExecutionResponse,
  ScheduleHistoryQuery
} from '../components/features/management/schedules/types';
import type { CustomSchedule } from '../components/features/management/schedules/custom-schedule/types';
import type {
  ScheduledPrefillConfigDto,
  ScheduledPrefillServiceConfigDto,
  ScheduledPrefillServiceId,
  ScheduledPrefillSchedule,
  ScheduledPrefillPersistenceMode,
  ScheduledPrefillServiceScheduleDto,
  StoredTiming
} from '../components/features/management/schedules/scheduled-prefill/types';
import type { PersistentLoginWaitKey } from '../components/features/management/schedules/scheduled-prefill/persistentLoginStore';
import type {
  PrefillRun,
  PrefillRunFailedGame
} from '../components/features/prefill/hooks/prefillTypes';
import type { CacheAppResponse } from '../components/features/prefill/cacheStatus';
import type { PrefillDefaults } from '../components/features/prefill/types';
import { splitLoginKey } from '../components/features/prefill/persistentPrefillConstants';
import { persistentPrefillServiceToEventKey } from '../components/features/management/schedules/scheduled-prefill/persistentPrefillSignalREvents';
import { prefillServiceConfig } from '../components/features/prefill/hooks/prefillServiceConfig';
import type {
  LoginKey,
  PersistentIntegrationLoginAvailability,
  PersistentPrefillContainerDto,
  PersistentPrefillServiceId,
  PersistentPrefillValiditySettings,
  PersistentSessionNotFoundState
} from '../components/features/prefill/persistentPrefillTypes';
import type { MetricsSecurityResponse } from '../components/features/management/grafana/GrafanaEndpoints.types';
import type { GuestDurationResponse } from '../components/features/user/types';

// The backend error body shape (`ApiErrorData`) and the structured 409 `OperationConflictBody`
// now live in ./apiError alongside the typed `ApiError` they feed, so the sibling services can
// share them without importing this module. handleResponse routes every failure through
// buildApiError there.

interface CachedGameDetectionResponse {
  hasCachedResults: boolean;
  games?: GameCacheInfo[];
  services?: ServiceCacheInfo[];
  // Omitted when the last scan was incremental, which has no cache index to measure against.
  unmapped_services?: UnmappedService[];
  totalGamesDetected?: number;
  totalServicesDetected?: number;
  lastDetectionTime?: string;
}

// RC3 fix: every persistent-login response variant now
// carries the DaemonSession.Id the login started/resolved on, so the frontend can pin it and
// reject/detect a later cross-session mismatch instead of trusting whichever session the backend
// happens to resolve as "active" on each call. The bare `'authenticated'` string literal cannot
// carry a field - it is kept only for backward compatibility with `isPersistentLoginAuthenticatedResponse`
// and is not expected to be emitted once the backend contract change lands.
type PersistentChallengeResponse =
  | (CredentialChallenge & { sessionId: string })
  | 'authenticated'
  | { authenticated: true; sessionId?: string }
  | { status: 'authenticated' | 'logged-in'; message?: string; sessionId?: string }
  | { status: 'ended'; sessionId: string; loginEnding: PrefillLoginEnding };

type PersistentLoginCancelIdentity =
  | { loginId: string; loginAttempt?: number | null }
  | { loginId?: null; loginAttempt: number };

/**
 * Structural info attached as `.cause` on the Error thrown by `getPersistentChallenge` for a 404
 * (matches the existing pattern below of attaching a typed body to `.cause` for 409s). Exists
 * because the generic `handleResponse` throws `errorData.error` verbatim with no "HTTP 404" prefix
 * whenever the body has an `error` field - which ResolveRunningPersistentSession's typed NotFound
 * body now always does - so a caller can no longer rely on message-sniffing alone to detect this.
 */
export interface PersistentSessionNotFoundInfo {
  status: 404;
  state: PersistentSessionNotFoundState;
}

/**
 * Structural info attached as `.cause` on the Error thrown by `getPersistentChallenge`/
 * `providePersistentCredential` for a 409 (RC3 fix):
 * `PersistentPrefillController` now rejects a supplied `sessionId` that no longer matches the
 * live session instead of silently substituting the current one. `session_replaced` is the
 * mismatch itself; `credential_rejected` is the RC4 manager-leg signal (the daemon reported
 * `Success: false` on `provide-credential`, e.g. a challenge that was already consumed). Read
 * structurally via `.cause`, never by sniffing the thrown message.
 */
export interface PersistentSessionConflictInfo {
  status: 409;
  error: 'session_replaced' | 'credential_rejected';
  state: string;
}

/** Result of POST persistent/logout after the daemon handles the requested running session. */
interface PersistentLogoutResponse {
  forgotten: boolean;
}

interface OperationResponse {
  message?: string;
  success?: boolean;
  /**
   * Canonical operation lifecycle or enqueue-start status from the backend (`OperationStatus` or
   * `OperationStartResponse['status']`).
   */
  status?: OperationStatus | OperationStartResponse['status'];
  operationId?: string;
  // Wait-queue model (OperationStartResponse): `status` is 'queued' when the request was
  // parked behind a conflicting op or joined a queued identical one, and 'alreadyRunning'
  // when it joined a running identical one. Callers must NOT seed a running card in either case.
  // Log processing specific
  logSizeMB?: number;
  remainingMB?: number;
  resume?: boolean;
  estimatedTimeMinutes?: number;
  // Depot rebuild specific
  rebuildInProgress?: boolean;
  started?: boolean;
  requiresFullScan?: boolean;
  changeGap?: number;
  estimatedApps?: number;
}

/** What GET /depots/rebuild/check-incremental answers with. Every field is always sent. */
export interface IncrementalViabilityCheck {
  isViable: boolean;
  lastChangeNumber: number;
  currentChangeNumber: number;
  changeGap: number;
  isLargeGap: boolean;
  willTriggerFullScan: boolean;
  estimatedAppsToScan: number;
  error: string | null;
  /** i18n key for the frame around {@link error}; the exception text it wraps stays English. */
  stageKey?: string | null;
  /** Substitution values for {@link stageKey}. */
  context?: Record<string, string | number | boolean | null> | null;
}

export interface RetroDownloadDto {
  /** Composite key: depotId_clientIp or nodepot_service_clientIp_downloadId */
  id: string;
  /** Earliest download start time in the group (UTC, ISO 8601 string) */
  startTimeUtc: string;
  /** Latest download end time in the group (UTC, ISO 8601 string) */
  endTimeUtc: string;
  /** Latest download start time in the group (UTC, ISO 8601 string). Grouped Downloads use the
   *  later of this value and endTimeUtc for displayed activity and chronological ordering. */
  lastStartTimeUtc: string;
  /** Steam depot ID, null if non-Steam */
  depotId: number | null;
  /** Resolved game/app name from depot mapping or download record */
  appName: string;
  /** Steam app ID for game image lookup */
  steamAppId: number | null;
  /** Epic Games app ID for game image lookup */
  epicAppId: string | null;
  /** The Battle.net product code of a Blizzard game; null for other stores */
  battleNetAppId: string | null;
  /** The Riot patchline of a Riot game; null for other stores */
  riotAppId: string | null;
  /** The Xbox Store product id of an Xbox game; null for other stores */
  xboxAppId: string | null;
  /** Service name (steam, epic, wsus, etc.) */
  service: string;
  /** Datasource name for multi-datasource support */
  datasource: string;
  /** Client IP address */
  clientIp: string;
  /** Weighted average download speed in bytes per second */
  averageBytesPerSecond: number;
  /** Total cache hit bytes across all downloads in group */
  cacheHitBytes: number;
  /** Total cache miss bytes across all downloads in group */
  cacheMissBytes: number;
  /** Cache hit percentage (0-100) */
  cacheHitPercent: number;
  /** Total bytes (hit + miss) across all downloads in group */
  totalBytes: number;
  /** Number of individual download sessions in this group */
  requestCount: number;
  /** List of original download IDs for event association lookups */
  downloadIds: number[];
  /** All distinct client IPs that contributed to this row (single-element for non-merged, multi for merged) */
  clientIps: string[];
  /** All distinct depot IDs that contributed to this row (single-element for non-merged, multi for merged) */
  depotIds: number[];
  /** True when every download in the group has been evicted from the cache */
  isEvicted: boolean;
  /** True when some, but not all, downloads in the group have been evicted from the cache */
  isPartiallyEvicted: boolean;
  /** The group's newest download by start time, which is the row a collapsed group renders from.
   *  Sent only when mergeAcrossServices is set; null when the row was deleted between the two
   *  server queries that fetch it. */
  primaryDownload: Download | null;
  /** True when any member carries a resolved game name, or when this is the Unknown/Other bucket.
   *  The newest member alone cannot answer it, so it is computed over the whole membership. */
  hasRealGameName: boolean;
  /** 'game' or 'content' for a row produced with mergeAcrossServices; empty otherwise. */
  groupType: string;
}

export interface RetroDownloadResponse {
  items: RetroDownloadDto[];
  totalItems: number;
  /** Individual downloads behind every group in the filtered set, across all pages. `totalItems`
   *  counts groups; this counts the downloads those groups stand for. */
  totalDownloads: number;
  totalPages: number;
  currentPage: number;
  pageSize: number;
}

export interface RetroDownloadQueryParams {
  page: number;
  pageSize: number;
  sort?: string;
  service?: string;
  /** Comma-separated client addresses. A dropdown entry can name a client group, which is several
   *  addresses; a single address is that list with one member. */
  client?: string;
  search?: string;
  hideLocalhost?: boolean;
  showZeroBytes?: boolean;
  /** Drops downloads under 1 MB. */
  hideSmallFiles?: boolean;
  /** Drops evicted downloads for this reader, on top of the server's stored evicted-data mode. */
  hideEvicted?: boolean;
  hideUnknown?: boolean;
  /** Keeps downloads that are still running in the list. Omitted leaves them out, which is what
   *  the retro history table wants; the grouped Downloads views ask for them. */
  includeActive?: boolean;
  /** Hit/miss bucket filter - 'all' (or omitted) is no filter, 'hit', or 'miss'. */
  hitMiss?: string;
  groupByGame?: boolean;
  /** When true, merges all rows for the same service into one row, overriding groupByGame. */
  groupByService?: boolean;
  /** Read only with groupByGame. Keys each bucket on the game identity alone, so one title seen
   *  under two services is a single row. This is what the grouped Downloads views show. */
  mergeAcrossServices?: boolean;
  /** Read only with mergeAcrossServices. Collapses unmapped Steam rows into one Unknown/Other
   *  bucket instead of leaving them in the per-service one. */
  groupUnknownGames?: boolean;
  /** Sorts groups with more than one download ahead of single-download groups. */
  groupByFrequency?: boolean;
  startTime?: number;
  endTime?: number;
  eventId?: number;
}

interface ApiFetchOptions extends RequestInit {
  /**
   * Sends the request in Demo Mode too. For a POST that only reads, the session's own reports and a
   * person's own display settings; every other change is refused there.
   */
  allowedInMockMode?: boolean;
  /** A GET that starts work on the server, which Demo Mode refuses like a change. */
  startsWork?: boolean;
}

/**
 * Request options accepted alongside a JSON body. `body` is excluded because getJsonFetchOptions
 * serializes it from its first argument - passing a second, raw one would silently win or lose
 * depending on spread order.
 */
type JsonFetchOptions = Omit<ApiFetchOptions, 'body'>;

/**
 * Declared removal scope the backend requires on every route that unlinks cache files. Sending it
 * is what separates a full cache wipe from an evicted-records removal, which uses the
 * /cache/evicted routes and never touches a file on disk.
 */
const CACHE_FILE_REMOVAL_SCOPE = 'scope=cacheFiles';

/** What starting a cache-file count returns. The id is what the caller polls and can cancel. */
interface CacheFileCountStart {
  operationId: string;
  status?: OperationStartResponse['status'];
  background?: boolean;
}

/**
 * One count's progress, and its answer once it has one. `cacheFilesFound` arrives only when the
 * count has walked every datasource, because a partial walk reports fewer files than the removal
 * will delete.
 */
interface CacheFileCountStatus {
  isProcessing: boolean;
  operationId?: string;
  percentComplete: number;
  stageKey?: string;
  context?: Record<string, string | number | boolean | null>;
  cacheFilesFound?: number;
  bytesFound?: number;
  unmappedServices?: UnmappedService[];
  expiresAt?: string;
  removalPath?: 'logged' | 'noLog';
}

function normalizeScheduledPrefillConfig(
  config: ScheduledPrefillConfigDto
): ScheduledPrefillConfigDto {
  const normalizeService = (
    service: ScheduledPrefillServiceConfigDto
  ): ScheduledPrefillServiceConfigDto => ({
    ...service,
    schedules: service.schedules.map((schedule) => ({
      ...schedule,
      selectedAppIds: schedule.selectedAppIds ?? []
    }))
  });
  return {
    ...config,
    steam: normalizeService(config.steam),
    epic: normalizeService(config.epic),
    xbox: normalizeService(config.xbox),
    battleNet: normalizeService(config.battleNet),
    riot: normalizeService(config.riot)
  };
}

/**
 * Runs `send` with a signal that ends when `signal` ends or at the save limit, and throws the reason
 * of whichever came first. `AbortSignal.any` is missing in some browsers the app is built for, and
 * `fetch` in Chrome before 124 ends every abort as an `AbortError`, so a time-out would read as a
 * closed dialog.
 */
async function withSaveLimit<T>(
  signal: AbortSignal,
  send: (limited: AbortSignal) => Promise<T>
): Promise<T> {
  const controller = new AbortController();
  for (const source of [signal, AbortSignal.timeout(SAVE_TIMEOUT_MS)]) {
    if (source.aborted) controller.abort(source.reason);
    source.addEventListener('abort', () => controller.abort(source.reason), { once: true });
  }
  try {
    return await send(controller.signal);
  } catch (error: unknown) {
    throw controller.signal.aborted ? controller.signal.reason : error;
  }
}

/** A read that several parts of a page share while it is out. */
interface SharedRead<T> {
  answer: Promise<T>;
  startedAt: number;
  /** True until the code that sent it returns: the other listeners of the same event still join it. */
  sameTurn: boolean;
}

class ApiService {
  /** True while Demo Mode is on. MockModeProvider writes it. */
  static mockMode = false;

  static async handleResponse<T>(response: Response): Promise<T> {
    // Cancellation (499 / client-closed request) is a distinct terminal outcome, NOT a failure:
    // it stays the AbortError path so isAbortError() catches it. Never fold this into ApiError.
    if (response.status === 499) {
      const error = new Error('Request canceled');
      error.name = 'AbortError';
      throw error;
    }

    // The single throw site for failures. All status classification (401 auth-event dispatch,
    // 403 warn, 409 conflict cause) and the one message precedence live in buildApiError, so every
    // failing response - here and via assertOk - throws the identical typed ApiError.
    if (!response.ok) {
      throw await buildApiError(response);
    }

    // Success. An empty 2xx body is an explicit, documented "no content" result (void / 204-style
    // endpoints) - it is NOT a masked error, since any failure already threw above. Callers that
    // require a shape must not rely on this branch.
    const text = await response.text();
    if (!text || text.trim() === '') {
      return undefined as unknown as T;
    }

    try {
      return JSON.parse(text) as T;
    } catch {
      // Success status but a non-JSON body: surface as a typed parse error, never silently.
      throw new ApiError({
        status: response.status,
        kind: 'parse',
        body: null,
        message: i18n.t('common.errors.invalidJsonResponse')
      });
    }
  }

  // Helper to add headers to all requests
  private static getHeaders(additionalHeaders: Record<string, string> = {}): HeadersInit {
    return {
      ...additionalHeaders
    };
  }

  // Helper to get fetch options with credentials for session cookies. A request that changes something
  // ends by itself after the save limit, so a page never waits for it without end. A caller whose
  // request takes longer brings its own signal, or `null` for no limit.
  static getFetchOptions({
    allowedInMockMode = false,
    startsWork = false,
    ...options
  }: ApiFetchOptions = {}): RequestInit {
    const changes = options.method !== undefined && options.method !== 'GET';
    if (this.mockMode && (changes || startsWork) && !allowedInMockMode) {
      throw new Error(i18n.t('management.sections.settings.mockModeActive'));
    }
    const needsLimit = changes && options.signal === undefined;
    return {
      ...options,
      ...(needsLimit ? { signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) } : {}),
      credentials: 'include', // Important: include HttpOnly session cookies
      headers: {
        ...this.getHeaders(),
        // Genuine recent interaction (mouse/keyboard/touch/scroll), NOT mere tab visibility - a tab can
        // sit open and visible on an unattended screen while its own SignalR-triggered background
        // refetches keep firing, and Page Visibility alone can't tell those two cases apart.
        'X-User-Active': hasRecentUserInteraction(120_000) ? 'true' : 'false',
        // Sent on reads as well as writes: the server only checks it on the verbs that change
        // something, and this is the one place every request through the service is built, so
        // splitting it by method here would only add a branch that decides nothing.
        ...antiforgeryHeaders(),
        ...(options.headers || {})
      }
    };
  }

  /**
   * JSON-body counterpart to getFetchOptions: identical credentials, headers and activity signal,
   * plus the `application/json` content type and the serialized body. The body is the first
   * argument because every caller has one; `options` carries the rest of the request (method,
   * signal, cache).
   *
   * Static and free of React state, so non-component callers (services, contexts, the presence
   * header path) can use it exactly where they use getFetchOptions.
   */
  static getJsonFetchOptions(body: unknown, options: JsonFetchOptions = {}): RequestInit {
    return this.getFetchOptions({
      ...options,
      headers: {
        'Content-Type': 'application/json',
        ...(options.headers || {})
      },
      body: JSON.stringify(body)
    });
  }

  // Dashboard batch endpoint - fetches all 6 dashboard data sources in a single request
  static async getDashboardBatch(
    signal?: AbortSignal,
    startTime?: number,
    endTime?: number,
    eventId?: number,
    cacheBust?: number,
    service?: string,
    client?: string
  ): Promise<DashboardBatchResponse> {
    let url = `${API_BASE}/dashboard/batch`;
    const params = new URLSearchParams();
    if (startTime && !isNaN(startTime)) params.append('startTime', startTime.toString());
    if (endTime && !isNaN(endTime)) params.append('endTime', endTime.toString());
    if (eventId) params.append('eventId', eventId.toString());
    if (cacheBust) params.append('cacheBust', cacheBust.toString());
    // Sent only when they narrow something. The unfiltered request keeps the URL, and so the
    // server-side cache key, that every other page asks for.
    if (service && service !== 'all') params.append('service', service);
    if (client && client !== 'all') params.append('client', client);
    // The zone is sent by name, not as one offset: an offset read now is wrong for every row on
    // the far side of a daylight-saving change. Read per call, since the reader can switch clocks.
    params.append('timeZoneId', getEffectiveTimezone());
    if (params.toString()) url += `?${params}`;

    // No client-side cache. Backend IMemoryCache (60s non-live, 15s live)
    // handles dedup at the server level. Avoids OOM from holding multiple
    // batch responses in browser memory.
    try {
      const res = await fetch(url, this.getFetchOptions({ signal }));
      return await this.handleResponse<DashboardBatchResponse>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) {
        console.error('getDashboardBatch error:', error);
      }
      throw error;
    }
  }

  static async getEventCompare(
    eventIds: number[],
    signal?: AbortSignal
  ): Promise<EventCompareResponse> {
    const params = new URLSearchParams();
    for (const id of eventIds) {
      params.append('eventIds', id.toString());
    }
    const query = params.toString();
    const url = `${API_BASE}/dashboard/event-compare${query ? `?${query}` : ''}`;
    const res = await fetch(url, this.getFetchOptions({ signal }));
    return this.handleResponse<EventCompareResponse>(res);
  }

  static async getCacheInfo(signal?: AbortSignal): Promise<CacheInfo> {
    try {
      const res = await fetch(`${API_BASE}/cache`, this.getFetchOptions({ signal }));
      return await this.handleResponse<CacheInfo>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getCacheInfo error:', error);
      }
      throw error;
    }
  }

  static async getRetroDownloads(
    params: RetroDownloadQueryParams,
    signal?: AbortSignal
  ): Promise<RetroDownloadResponse> {
    try {
      const qs = new URLSearchParams();
      qs.append('page', String(params.page));
      qs.append('pageSize', String(params.pageSize));
      if (params.sort) qs.append('sort', params.sort);
      if (params.service) qs.append('service', params.service);
      if (params.client) qs.append('client', params.client);
      if (params.search) qs.append('search', params.search);
      if (params.hideLocalhost !== undefined)
        qs.append('hideLocalhost', String(params.hideLocalhost));
      if (params.showZeroBytes !== undefined)
        qs.append('showZeroBytes', String(params.showZeroBytes));
      if (params.hideSmallFiles !== undefined)
        qs.append('hideSmallFiles', String(params.hideSmallFiles));
      if (params.hideEvicted !== undefined) qs.append('hideEvicted', String(params.hideEvicted));
      if (params.hideUnknown !== undefined) qs.append('hideUnknown', String(params.hideUnknown));
      if (params.includeActive !== undefined)
        qs.append('includeActive', String(params.includeActive));
      if (params.hitMiss) qs.append('hitMiss', params.hitMiss);
      if (params.groupByGame !== undefined) qs.append('groupByGame', String(params.groupByGame));
      if (params.groupByService !== undefined)
        qs.append('groupByService', String(params.groupByService));
      if (params.mergeAcrossServices !== undefined)
        qs.append('mergeAcrossServices', String(params.mergeAcrossServices));
      if (params.groupUnknownGames !== undefined)
        qs.append('groupUnknownGames', String(params.groupUnknownGames));
      if (params.groupByFrequency !== undefined)
        qs.append('groupByFrequency', String(params.groupByFrequency));
      if (params.startTime !== undefined) qs.append('startTime', String(params.startTime));
      if (params.endTime !== undefined) qs.append('endTime', String(params.endTime));
      if (params.eventId !== undefined) qs.append('eventId', String(params.eventId));

      const url = `${API_BASE}/downloads/retro?${qs.toString()}`;
      const res = await fetch(url, this.getFetchOptions({ signal }));
      return await this.handleResponse<RetroDownloadResponse>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getRetroDownloads error:', error);
      }
      throw error;
    }
  }

  /**
   * The download rows behind a set of ids, newest first. Serves the member list of a group the
   * reader has expanded: the grouped page carries the ids on the row and sends back one download
   * per group, so the rest are fetched only for the one group that was opened.
   *
   * The route answers at most 500 rows per request, so a group with more members than that is
   * asked for in slices and the answers are joined. Each request sorts only the slice it was
   * given, which leaves the joined rows ordered within a slice but not across them, so they are
   * sorted once here on the same keys the route uses.
   */
  static async getDownloadsByIds(downloadIds: number[], signal?: AbortSignal): Promise<Download[]> {
    const idsPerRequest = 500;
    try {
      const rows: Download[] = [];
      for (let start = 0; start < downloadIds.length; start += idsPerRequest) {
        const res = await fetch(
          `${API_BASE}/downloads/by-ids`,
          this.getJsonFetchOptions(
            { downloadIds: downloadIds.slice(start, start + idsPerRequest) },
            { signal, method: 'POST', allowedInMockMode: true }
          )
        );
        rows.push(...(await this.handleResponse<Download[]>(res)));
      }
      rows.sort(
        (left, right) =>
          Date.parse(right.startTimeUtc) - Date.parse(left.startTimeUtc) || right.id - left.id
      );
      return rows;
    } catch (error: unknown) {
      if (!isAbortError(error)) {
        console.error('getDownloadsByIds error:', error);
      }
      throw error;
    }
  }

  /**
   * Every download row the range and event selection contain. Read on demand by the Downloads
   * page's export, which writes individual rows rather than the grouped rows on screen. The views
   * themselves page against the grouped endpoint, so nothing fetches this to render.
   *
   * The route answers one page at a time and takes the id of the last row back as the place to
   * continue from, so the pages are walked here rather than by the caller: a caller that read the
   * first response alone would write a file holding only the newest rows and looking complete. An
   * empty page ends the walk, and a request that fails part way through rejects rather than
   * returning the rows gathered so far.
   */
  static async getDownloadRows(
    startTime?: number,
    endTime?: number,
    eventId?: number,
    signal?: AbortSignal
  ): Promise<Download[]> {
    try {
      const qs = new URLSearchParams();
      if (startTime !== undefined) qs.append('startTime', String(startTime));
      if (endTime !== undefined) qs.append('endTime', String(endTime));
      if (eventId !== undefined) qs.append('eventId', String(eventId));

      const rows: Download[] = [];
      for (;;) {
        const query = qs.toString();
        const url = `${API_BASE}/downloads/all${query ? `?${query}` : ''}`;
        const res = await fetch(url, this.getFetchOptions({ signal }));
        const page = await this.handleResponse<Download[]>(res);
        if (page.length === 0) return rows;
        rows.push(...page);
        qs.set('afterId', String(page[page.length - 1].id));
      }
    } catch (error: unknown) {
      if (!isAbortError(error)) {
        console.error('getDownloadRows error:', error);
      }
      throw error;
    }
  }

  static async getClientStats(
    signal?: AbortSignal,
    startTime?: number,
    endTime?: number,
    eventIds?: number[],
    includeExcluded?: boolean,
    cacheBust?: number,
    limit?: number
  ): Promise<ClientStat[]> {
    try {
      let url = `${API_BASE}/stats/clients`;
      const params = new URLSearchParams();
      if (startTime && !isNaN(startTime)) params.append('startTime', startTime.toString());
      if (endTime && !isNaN(endTime)) params.append('endTime', endTime.toString());
      if (eventIds && eventIds.length > 0) params.append('eventId', eventIds[0].toString());
      if (includeExcluded) params.append('includeExcluded', 'true');
      if (cacheBust) params.append('cacheBust', cacheBust.toString());
      // Omitted by default so the server applies its own row count; the endpoint returns the
      // busiest clients first, so a caller that needs more than a leaderboard has to ask.
      if (limit) params.append('limit', limit.toString());
      if (params.toString()) url += `?${params}`;
      const res = await fetch(url, this.getFetchOptions({ signal }));
      return await this.handleResponse<ClientStat[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getClientStats error:', error);
      }
      throw error;
    }
  }

  static async getStatsExclusions(signal?: AbortSignal): Promise<StatsExclusionsResponse> {
    try {
      const res = await fetch(`${API_BASE}/stats/exclusions`, this.getFetchOptions({ signal }));
      return await this.handleResponse<StatsExclusionsResponse>(res);
    } catch (error: unknown) {
      {
        console.error('getStatsExclusions error:', error);
      }
      throw error;
    }
  }

  static async updateStatsExclusionRules(
    rules: ClientExclusionRule[],
    version: string
  ): Promise<StatsExclusionsResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/stats/exclusions`,
        this.getJsonFetchOptions({ rules, version }, { method: 'PUT' })
      );
      return await this.handleResponse<StatsExclusionsResponse>(res);
    } catch (error: unknown) {
      {
        console.error('updateStatsExclusionRules error:', error);
      }
      throw error;
    }
  }

  static async getEvictionSettings(signal?: AbortSignal): Promise<{
    evictedDataMode: string;
  }> {
    try {
      const res = await fetch(`${API_BASE}/stats/eviction`, this.getFetchOptions({ signal }));
      return await this.handleResponse<{
        evictedDataMode: string;
      }>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getEvictionSettings error:', error);
      }
      throw error;
    }
  }

  static async updateEvictionSettings(evictedDataMode?: string): Promise<{
    evictedDataMode: string;
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/stats/eviction`,
        this.getJsonFetchOptions(
          {
            evictedDataMode
          },
          { method: 'PUT', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<{
        evictedDataMode: string;
      }>(res);
    } catch (error: unknown) {
      {
        console.error('updateEvictionSettings error:', error);
      }
      throw error;
    }
  }

  /**
   * Download records no log entry backs any more, grouped by game or service. The eviction scan
   * cannot verify them, so the user chooses which groups to remove.
   */
  static async getOrphanedDownloads(signal?: AbortSignal): Promise<OrphanedDownloadsResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/stats/eviction/orphans`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<OrphanedDownloadsResponse>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) {
        console.error('getOrphanedDownloads error:', error);
      }
      throw error;
    }
  }

  /** Deletes the chosen download records; rows that regained log history are left alone. */
  static async removeOrphanedDownloads(downloadIds: number[]): Promise<{ removed: number }> {
    try {
      const res = await fetch(
        `${API_BASE}/stats/eviction/orphans/remove`,
        this.getJsonFetchOptions(
          { downloadIds },
          { method: 'POST', signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<{ removed: number }>(res);
    } catch (error: unknown) {
      console.error('removeOrphanedDownloads error:', error);
      throw error;
    }
  }

  static async getTrackedOperation(operationId: string): Promise<OperationStatusResponse> {
    const res = await fetch(
      `${API_BASE}/operations/${encodeURIComponent(operationId)}`,
      this.getFetchOptions()
    );
    return this.handleResponse<OperationStatusResponse>(res);
  }

  static async startEvictionScan(): Promise<{
    operationId: string;
    status?: OperationStartResponse['status'];
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/stats/eviction/reconcile`,
        this.getFetchOptions({ method: 'POST' })
      );
      return await this.handleResponse<{
        operationId: string;
        status?: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('startEvictionScan error:', error);
      throw error;
    }
  }

  static async resetEvictions(): Promise<{ reset: number }> {
    try {
      const res = await fetch(
        `${API_BASE}/stats/eviction/reset`,
        this.getFetchOptions({
          method: 'POST',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<{ reset: number }>(res);
    } catch (error: unknown) {
      console.error('resetEvictions error:', error);
      throw error;
    }
  }

  static async getServiceStats(
    signal?: AbortSignal,
    startTime?: number,
    endTime?: number,
    eventIds?: number[],
    cacheBust?: number
  ): Promise<ServiceStat[]> {
    try {
      let url = `${API_BASE}/stats/services`;
      const params = new URLSearchParams();
      if (startTime && !isNaN(startTime)) params.append('startTime', startTime.toString());
      if (endTime && !isNaN(endTime)) params.append('endTime', endTime.toString());
      if (eventIds && eventIds.length > 0) params.append('eventId', eventIds[0].toString());
      if (cacheBust) params.append('cacheBust', cacheBust.toString());
      if (params.toString()) url += `?${params}`;
      const res = await fetch(url, this.getFetchOptions({ signal }));
      return await this.handleResponse<ServiceStat[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getServiceStats error:', error);
      }
      throw error;
    }
  }

  // Dashboard aggregated stats
  static async getDashboardStats(
    signal?: AbortSignal,
    startTime?: number,
    endTime?: number,
    eventIds?: number[],
    cacheBust?: number
  ): Promise<DashboardStats> {
    try {
      let url = `${API_BASE}/stats/dashboard`;
      const params = new URLSearchParams();
      if (startTime && !isNaN(startTime)) params.append('startTime', startTime.toString());
      if (endTime && !isNaN(endTime)) params.append('endTime', endTime.toString());
      if (eventIds && eventIds.length > 0) params.append('eventId', eventIds[0].toString());
      if (cacheBust) params.append('cacheBust', cacheBust.toString());
      if (params.toString()) url += `?${params}`;
      const res = await fetch(url, this.getFetchOptions({ signal }));
      return await this.handleResponse<DashboardStats>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getDashboardStats error:', error);
      }
      throw error;
    }
  }

  // Start async cache clearing operation for all datasources (requires auth)
  static async clearAllCache(): Promise<ClearCacheResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/cache`,
        this.getFetchOptions({
          method: 'DELETE',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<ClearCacheResponse>(res);
    } catch (error: unknown) {
      console.error('clearAllCache error:', error);
      throw error;
    }
  }

  // Every image the server can serve, grouped by service and keyed within it by the id the rows look
  // up, with the version its bytes were stored at. Surfaces failures (throws ApiError) rather than
  // masking them as an empty list - a network/500 error is not the same as "no images available".
  // The caller decides how to react.
  static async getAvailableGameImages(): Promise<Record<string, Record<string, number>>> {
    const res = await fetch(`${API_BASE}/game-images/available`, this.getFetchOptions({}));
    const result = await this.handleResponse<{ images: Record<string, Record<string, number>> }>(
      res
    );
    return result.images;
  }

  // Get the backend's image cache generation (used as cache-bust param on image URLs). Surfaces
  // failures instead of returning a bogus 0 that would masquerade as a real cache version.
  static async getImageCacheVersion(): Promise<number> {
    const res = await fetch(`${API_BASE}/game-images/cache-version`, this.getFetchOptions({}));
    const result = await this.handleResponse<{ version: number }>(res);
    return result.version;
  }

  // Clear the game image cache (disk + in-memory failed-fetch cache). The server answers 202 as
  // soon as the re-fetch has started, and GameImagesUpdated tells the UI when banners are ready,
  // so there is nothing in the body left for a caller to act on.
  static async clearImageCache(): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/game-images/cache`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
        })
      );
      await assertOk(res);
    } catch (error: unknown) {
      console.error('clearImageCache error:', error);
      throw error;
    }
  }

  // Start async cache clearing operation for a specific datasource (requires auth)
  static async clearDatasourceCache(datasourceName: string): Promise<ClearCacheResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/datasources/${encodeURIComponent(datasourceName)}`,
        this.getFetchOptions({
          method: 'DELETE',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<ClearCacheResponse>(res);
    } catch (error: unknown) {
      console.error('clearDatasourceCache error:', error);
      throw error;
    }
  }

  // Get status of cache clearing operation

  // Reset selected database tables (requires auth)
  static async resetSelectedTables(tableNames: string[]): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/database/tables`,
        this.getJsonFetchOptions(
          { tables: tableNames },
          { method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('resetSelectedTables error:', error);
      throw error;
    }
  }

  // Reset log position (requires auth) - all datasources
  static async resetLogPosition(position: 'top' | 'bottom' = 'bottom'): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/position`,
        // No limit: the server counts whole log files and may wait for a running log pass.
        this.getJsonFetchOptions(
          { reset: true, position: position === 'top' ? 0 : null },
          { method: 'PATCH', signal: null }
        )
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('resetLogPosition error:', error);
      throw error;
    }
  }

  // Reset log position for a specific datasource (requires auth)
  static async resetDatasourceLogPosition(
    datasourceName: string,
    position: 'top' | 'bottom' = 'bottom'
  ): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/position/${encodeURIComponent(datasourceName)}`,
        // No limit, as in resetLogPosition.
        this.getJsonFetchOptions(
          { position: position === 'top' ? 0 : null },
          { method: 'PATCH', signal: null }
        )
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('resetDatasourceLogPosition error:', error);
      throw error;
    }
  }

  // Get log positions for all datasources
  static async getLogPositions(): Promise<DatasourceLogPosition[]> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/positions`,
        this.getFetchOptions({
          // The server answers a stalled log mount after its own 10 s limit; waiting longer lets that answer through.
          signal: AbortSignal.timeout(15000)
        })
      );
      return await this.handleResponse<DatasourceLogPosition[]>(res);
    } catch (error: unknown) {
      console.error('getLogPositions error:', error);
      throw error;
    }
  }

  // Process all logs (requires auth) - all datasources
  static async processAllLogs(): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/process`,
        this.getFetchOptions({
          method: 'POST',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS),
          headers: { 'Content-Type': 'application/json' }
        })
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('processAllLogs error:', error);
      throw error;
    }
  }

  // Process logs for a specific datasource (requires auth)
  static async processDatasourceLogs(datasourceName: string): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/process/${encodeURIComponent(datasourceName)}`,
        this.getFetchOptions({
          method: 'POST',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS),
          headers: { 'Content-Type': 'application/json' }
        })
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('processDatasourceLogs error:', error);
      throw error;
    }
  }

  static async getProcessingStatus(): Promise<ProcessingStatus> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/process/status`,
        this.getFetchOptions({
          signal: AbortSignal.timeout(5000)
        })
      );
      return await this.handleResponse<ProcessingStatus>(res);
    } catch (error: unknown) {
      console.error('getProcessingStatus error:', error);
      throw error;
    }
  }

  // Get log removal status

  // Get counts of log entries per service, grouped by datasource
  static async getServiceLogCountsByDatasource(): Promise<DatasourceServiceCounts[]> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/service-counts/by-datasource`,
        this.getFetchOptions({
          // No timeout - can take time for large log files
        })
      );
      return await this.handleResponse<DatasourceServiceCounts[]>(res);
    } catch (error: unknown) {
      console.error('getServiceLogCountsByDatasource error:', error);
      throw error;
    }
  }

  // Remove specific service entries from a specific datasource's logs (requires auth)
  static async removeServiceFromDatasourceLogs(
    datasourceName: string,
    service: string
  ): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/datasources/${encodeURIComponent(datasourceName)}/services/${encodeURIComponent(service)}`,
        this.getFetchOptions({
          method: 'DELETE',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('removeServiceFromDatasourceLogs error:', error);
      throw error;
    }
  }

  // Delete entire log file for a datasource (requires auth)
  static async deleteLogFile(datasourceName: string): Promise<LogFileDeleteResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/logs/datasources/${encodeURIComponent(datasourceName)}/file`,
        this.getFetchOptions({
          method: 'DELETE',
          // No limit: the server may hold the delete for a whole log pass, and the dialog closes freely.
          signal: null,
          headers: { 'Content-Type': 'application/json' }
        })
      );
      return await this.handleResponse<LogFileDeleteResponse>(res);
    } catch (error: unknown) {
      console.error('deleteLogFile error:', error);
      throw error;
    }
  }

  // Get count of LogEntries in database (not log files)
  static async getDatabaseLogEntriesCount(): Promise<number> {
    try {
      const res = await fetch(`${API_BASE}/database/log-entries-count`, this.getFetchOptions());
      const data = await this.handleResponse<{ count: number }>(res);
      // handleResponse returns undefined on an empty 2xx body; default to 0 rather than deref.
      return data?.count ?? 0;
    } catch (error: unknown) {
      console.error('getDatabaseLogEntriesCount error:', error);
      throw error;
    }
  }

  // Set or clear a datasource's manual cache-size limit. A blank/null size clears the
  // override so the size falls back to auto-detect (docker/.env) and then the full disk.
  static async setDatasourceCacheSize(
    datasourceName: string,
    size: string | null
  ): Promise<{
    cacheSizeOverrideBytes: number | null;
    resolvedCacheSizeBytes: number;
    cacheSizeSource: 'manual' | 'docker' | 'env' | 'fullDisk';
  }> {
    const res = await fetch(
      `${API_BASE}/system/datasources/${encodeURIComponent(datasourceName)}/cache-size`,
      this.getJsonFetchOptions({ size }, { method: 'PUT' })
    );
    return await this.handleResponse(res);
  }

  // Get directory write permissions and docker socket availability
  static async getDirectoryPermissions(): Promise<{
    cache: { path: string; exists: boolean; writable: boolean; readOnly: boolean };
    logs: { path: string; exists: boolean; writable: boolean; readOnly: boolean };
    dockerSocket: { available: boolean };
  }> {
    const res = await fetch(`${API_BASE}/system/permissions`, this.getFetchOptions());
    return await this.handleResponse(res);
  }

  // ==================== Steam API Key Management ====================

  // Test a Steam Web API key without saving it
  static async testSteamApiKey(apiKey: string): Promise<{ valid: boolean }> {
    const response = await fetch(
      `${API_BASE}/steam-api-keys/test`,
      this.getJsonFetchOptions({ apiKey }, { method: 'POST' })
    );
    return this.handleResponse<{ valid: boolean }>(response);
  }

  // Save a Steam Web API key
  static async saveSteamApiKey(apiKey: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/steam-api-keys`,
      this.getJsonFetchOptions(
        { apiKey },
        { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await assertOk(response);
  }

  // ==================== Steam Auth Mode ====================

  // Set Steam authentication mode (anonymous or authenticated)
  static async setSteamAuthMode(mode: 'anonymous' | 'authenticated'): Promise<void> {
    const response = await fetch(
      `${API_BASE}/steam-auth/mode`,
      this.getJsonFetchOptions(
        { mode },
        { method: 'PUT', signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS) }
      )
    );
    await assertOk(response);
  }

  // ==================== Setup Status ====================

  // Get setup status (public endpoint, no auth needed)
  static async getSetupStatus(): Promise<{
    isCompleted: boolean;
    hasProcessedLogs: boolean;
    setupCompleted: boolean;
    needsPostgresCredentials: boolean;
    currentSetupStep: string | null;
    dataSourceChoice: string | null;
    completedPlatforms: string | null;
    mode: 'embedded' | 'external';
    postgresHost: string | null;
    postgresPort: number | null;
    postgresDatabase: string | null;
    postgresUser: string | null;
  }> {
    const response = await fetch(
      `${API_BASE}/system/setup`,
      this.getFetchOptions({ cache: 'no-store' })
    );
    return this.handleResponse<{
      isCompleted: boolean;
      hasProcessedLogs: boolean;
      setupCompleted: boolean;
      needsPostgresCredentials: boolean;
      currentSetupStep: string | null;
      dataSourceChoice: string | null;
      completedPlatforms: string | null;
      mode: 'embedded' | 'external';
      postgresHost: string | null;
      postgresPort: number | null;
      postgresDatabase: string | null;
      postgresUser: string | null;
    }>(response);
  }

  // Mark setup as completed
  static async markSetupComplete(): Promise<void> {
    const response = await fetch(
      `${API_BASE}/system/setup`,
      this.getJsonFetchOptions({ completed: true }, { cache: 'no-store', method: 'PATCH' })
    );
    await assertOk(response);
  }

  // PICS/Depot related endpoints (consolidated from GameInfoController)
  static async getPicsStatus(signal?: AbortSignal): Promise<PicsStatus> {
    try {
      const res = await fetch(`${API_BASE}/depots/status`, this.getFetchOptions({ signal }));
      return await this.handleResponse<PicsStatus>(res);
    } catch (error: unknown) {
      console.error('getPicsStatus error:', error);
      throw error;
    }
  }

  static async triggerSteamKitRebuild(
    incremental = false,
    signal: AbortSignal = AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
  ): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/depots/rebuild?incremental=${incremental}`,
        this.getFetchOptions({
          method: 'POST',
          signal,
          headers: { 'Content-Type': 'application/json' }
        })
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('triggerSteamKitRebuild error:', error);
      throw error;
    }
  }

  static async cancelSteamKitRebuild(signal?: AbortSignal): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/depots/rebuild`,
        this.getFetchOptions({
          method: 'DELETE',
          signal,
          headers: { 'Content-Type': 'application/json' }
        })
      );
      await assertOk(res);
    } catch (error: unknown) {
      console.error('cancelSteamKitRebuild error:', error);
      throw error;
    }
  }

  static async checkIncrementalViability(signal?: AbortSignal): Promise<IncrementalViabilityCheck> {
    try {
      const res = await fetch(
        `${API_BASE}/depots/rebuild/check-incremental`,
        this.getFetchOptions({
          method: 'GET',
          signal,
          startsWork: true
        })
      );
      return await this.handleResponse<IncrementalViabilityCheck>(res);
    } catch (error: unknown) {
      console.error('checkIncrementalViability error:', error);
      throw error;
    }
  }

  static async setDepotScheduledScanMode(
    mode: 'incremental' | 'hybrid' | 'full' | 'github',
    signal?: AbortSignal
  ): Promise<void> {
    const payload: boolean | 'github' | 'hybrid' =
      mode === 'github' || mode === 'hybrid' ? mode : mode === 'incremental';

    try {
      const res = await fetch(
        `${API_BASE}/depots/rebuild/config/mode`,
        this.getJsonFetchOptions(payload, { method: 'PUT', signal })
      );
      await this.handleResponse<{ incrementalMode?: boolean | string; message?: string }>(res);
    } catch (error: unknown) {
      console.error('setDepotScheduledScanMode error:', error);
      throw error;
    }
  }

  static async downloadPrecreatedDepotData(signal?: AbortSignal): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/depots/import?source=github`,
        this.getFetchOptions({
          method: 'POST',
          // No limit of its own: the server answers once the whole import has ended.
          signal: signal ?? null
        })
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) {
        console.error('downloadPrecreatedDepotData error:', error);
      }
      throw error;
    }
  }

  static async applyDepotMappings(signal?: AbortSignal): Promise<OperationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/depots`,
        this.getFetchOptions({
          method: 'PATCH',
          signal,
          headers: { 'Content-Type': 'application/json' }
        })
      );
      return await this.handleResponse<OperationResponse>(res);
    } catch (error: unknown) {
      console.error('applyDepotMappings error:', error);
      throw error;
    }
  }

  // Set cache clearing delete mode (requires auth)
  static async setCacheDeleteMode(
    deleteMode: string
  ): Promise<{ message: string; deleteMode: string }> {
    const res = await fetch(
      `${API_BASE}/system/cache-delete-mode`,
      this.getJsonFetchOptions({ deleteMode }, { method: 'PATCH' })
    );
    return await this.handleResponse<{ message: string; deleteMode: string }>(res);
  }

  // Get the cache slice size in bytes; null means Auto. The server drops null fields, so a
  // missing sliceSizeBytes is Auto.
  static async getCacheSliceSize(): Promise<number | null> {
    const res = await fetch(`${API_BASE}/system/cache-slice-size`, this.getFetchOptions());
    const body = await this.handleResponse<{ sliceSizeBytes?: number }>(res);
    return body.sliceSizeBytes ?? null;
  }

  // Set the cache slice size in bytes; null sets Auto (requires auth)
  static async setCacheSliceSize(bytes: number | null): Promise<void> {
    const res = await fetch(
      `${API_BASE}/system/cache-slice-size`,
      this.getJsonFetchOptions({ sliceSizeBytes: bytes }, { method: 'PATCH' })
    );
    await this.handleResponse<void>(res);
  }

  // Get the cache removal mode; defaults to thorough on a fresh install.
  static async getCacheRemovalMode(): Promise<'thorough' | 'fast'> {
    const res = await fetch(`${API_BASE}/system/cache-removal-mode`, this.getFetchOptions());
    const body = await this.handleResponse<{ mode: 'thorough' | 'fast' }>(res);
    return body.mode;
  }

  // Set the cache removal mode (requires auth)
  static async setCacheRemovalMode(mode: 'thorough' | 'fast'): Promise<void> {
    const res = await fetch(
      `${API_BASE}/system/cache-removal-mode`,
      this.getJsonFetchOptions(
        { mode },
        { method: 'PATCH', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await this.handleResponse<void>(res);
  }

  // Check if rsync is available on the system
  static async isRsyncAvailable(): Promise<{ available: boolean }> {
    try {
      const res = await fetch(`${API_BASE}/system/rsync/available`, this.getFetchOptions());
      return await this.handleResponse<{ available: boolean }>(res);
    } catch (error: unknown) {
      console.error('isRsyncAvailable error:', error);
      throw error;
    }
  }

  // Get cache size with deletion time estimates. A force refresh is an asynchronous operation
  // that may wait behind another one, and returns CacheSizeScanStartInfo. A non-force read only
  // reads the persisted result and may report an active scan or the expected
  // not-yet-calculated empty state.
  static async getCacheSize(
    force?: boolean,
    signal?: AbortSignal
  ): Promise<
    CacheSizeInfo | CacheSizeScanningInfo | CacheSizeUnavailableInfo | CacheSizeScanStartInfo
  > {
    try {
      const params = new URLSearchParams();
      if (force) params.set('force', 'true');
      const queryString = params.toString();
      const url = queryString ? `${API_BASE}/cache/size?${queryString}` : `${API_BASE}/cache/size`;
      // No timeout - cache size calculation can take a very long time for large caches. The
      // optional signal lets a caller abort an in-flight request (e.g. superseded by a newer one).
      const res = await fetch(url, this.getFetchOptions({ signal, startsWork: force }));
      return await this.handleResponse<
        CacheSizeInfo | CacheSizeScanningInfo | CacheSizeUnavailableInfo | CacheSizeScanStartInfo
      >(res);
    } catch (error: unknown) {
      // A canceled request (aborted via signal) is a distinct terminal outcome, not a failure -
      // don't log it as an error; the caller filters it via isAbortError.
      if (!isAbortError(error)) {
        console.error('getCacheSize error:', error);
      }
      throw error;
    }
  }

  // Get the cached corruption scan for one detection method (returns immediately without
  // running a scan). The method is required so a load can never adopt the other method's scan.
  static async getCachedCorruptionDetection(
    detectionMethod: CorruptionDetectionMethod
  ): Promise<CachedCorruptionDetectionResponse> {
    try {
      const params = new URLSearchParams();
      params.set('detectionMethod', detectionMethod);
      const res = await fetch(
        `${API_BASE}/cache/corruption/cached?${params.toString()}`,
        this.getFetchOptions({
          signal: AbortSignal.timeout(30000) // 30 seconds for large datasets
        })
      );
      return await this.handleResponse<CachedCorruptionDetectionResponse>(res);
    } catch (error: unknown) {
      console.error('getCachedCorruptionDetection error:', error);
      throw error;
    }
  }

  // Start background corruption detection scan
  static async startCorruptionDetection(
    detectionMethod: CorruptionDetectionMethod = 'repeated_miss',
    threshold = 3,
    lookbackDays = 30,
    scanMode?: StructuralScanMode
  ): Promise<{
    operationId: string;
    message: string;
    status: string;
    scanMode?: StructuralScanMode;
  }> {
    try {
      const params = new URLSearchParams();
      params.set('detectionMethod', detectionMethod);
      if (detectionMethod === 'repeated_miss') {
        params.set('threshold', String(threshold));
        params.set('lookbackDays', String(lookbackDays));
      } else if (scanMode) {
        params.set('scanMode', scanMode);
      }
      const res = await fetch(
        `${API_BASE}/cache/corruption/detect?${params.toString()}`,
        this.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' }
        })
      );
      return await this.handleResponse<{
        operationId: string;
        message: string;
        status: string;
        scanMode?: StructuralScanMode;
      }>(res);
    } catch (error: unknown) {
      console.error('startCorruptionDetection error:', error);
      throw error;
    }
  }

  // Get corruption detection status

  // Remove corrupted chunks for a specific service (requires auth)
  static async removeCorruptedChunks(
    service: string,
    scanId: string
  ): Promise<{
    message: string;
    service: string;
    operationId?: string;
    status?: OperationStartResponse['status'];
  }> {
    try {
      const params = new URLSearchParams();
      params.set('scanId', scanId);
      const res = await fetch(
        `${API_BASE}/cache/services/${encodeURIComponent(service)}/corruption?${params.toString()}`,
        this.getFetchOptions({
          method: 'DELETE',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<{
        message: string;
        service: string;
        operationId?: string;
        status?: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeCorruptedChunks error:', error);
      throw error;
    }
  }

  static async removeAllCorruptedChunks(
    scanId: string,
    services?: string[]
  ): Promise<{ message: string; started: boolean; operationId?: string }> {
    try {
      const params = new URLSearchParams();
      params.set('scanId', scanId);
      // Optional subset filter: absent = remove corruption for all services (unchanged).
      if (services && services.length > 0) {
        params.set('services', services.join(','));
      }
      const res = await fetch(
        `${API_BASE}/cache/corruption?${params.toString()}`,
        this.getFetchOptions({
          method: 'DELETE',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      // 202 Accepted = an operation was started or is waiting. Its body carries that
      // operation's id. 200 OK is a no-op with no run to follow.
      const started = res.status === 202;
      const body = await this.handleResponse<{ message?: string; operationId?: string }>(res);
      const reportedId = body?.operationId;
      let operationId: string | undefined;
      if (
        typeof reportedId === 'string' &&
        reportedId.length > 0 &&
        reportedId !== '00000000-0000-0000-0000-000000000000'
      ) {
        operationId = reportedId;
      }
      const result: { message: string; started: boolean; operationId?: string } = {
        message: '',
        started
      };
      if (typeof body?.message === 'string') {
        result.message = body.message;
      }
      if (operationId !== undefined) {
        result.operationId = operationId;
      }
      return result;
    } catch (error: unknown) {
      console.error('removeAllCorruptedChunks error:', error);
      throw error;
    }
  }

  // Get detailed corruption information for a specific service
  static async getCorruptionDetails(
    service: string,
    scanId: string
  ): Promise<CorruptedChunkDetail[]> {
    try {
      const params = new URLSearchParams();
      params.set('scanId', scanId);
      const url = `${API_BASE}/cache/services/${encodeURIComponent(service)}/corruption?${params.toString()}`;
      const res = await fetch(
        url,
        this.getFetchOptions({
          // No timeout - wait for backend to complete analysis (could take several minutes for large logs)
        })
      );
      return await this.handleResponse<CorruptedChunkDetail[]>(res);
    } catch (error: unknown) {
      console.error('getCorruptionDetails error:', error);
      throw error;
    }
  }

  // List retained corruption scan snapshots (at most three per detection method,
  // newest first, including zero-result scans)
  static async getCorruptionScanHistory(): Promise<CorruptionScanHistoryResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/corruption/history`,
        this.getFetchOptions({
          signal: AbortSignal.timeout(30000)
        })
      );
      return await this.handleResponse<CorruptionScanHistoryResponse>(res);
    } catch (error: unknown) {
      console.error('getCorruptionScanHistory error:', error);
      throw error;
    }
  }

  // Read-only stored evidence for one service of a saved history snapshot. This dedicated
  // route never requires the snapshot to be current and cannot be used for removal.
  static async getCorruptionHistoryDetails(
    scanId: string,
    service: string
  ): Promise<CorruptedChunkDetail[]> {
    try {
      const url = `${API_BASE}/cache/corruption/history/${encodeURIComponent(scanId)}/services/${encodeURIComponent(service)}`;
      const res = await fetch(
        url,
        this.getFetchOptions({
          signal: AbortSignal.timeout(30000)
        })
      );
      return await this.handleResponse<CorruptedChunkDetail[]>(res);
    } catch (error: unknown) {
      console.error('getCorruptionHistoryDetails error:', error);
      throw error;
    }
  }

  // Delete one saved corruption scan snapshot (database record and stored evidence only,
  // never cache files, access-log entries, or download history)
  static async deleteCorruptionScanHistory(scanId: string): Promise<{ message?: string }> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/corruption/history/${encodeURIComponent(scanId)}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(30000)
        })
      );
      const body = await this.handleResponse<{ message?: string }>(res);
      return body ?? {};
    } catch (error: unknown) {
      console.error('deleteCorruptionScanHistory error:', error);
      throw error;
    }
  }

  // Start game cache detection as background operation
  static async startGameCacheDetection(
    forceRefresh = false
  ): Promise<{ operationId: string; status?: OperationStartResponse['status'] }> {
    try {
      const url = `${API_BASE}/games/detect${forceRefresh ? '?forceRefresh=true' : ''}`;
      const res = await fetch(
        url,
        this.getFetchOptions({
          method: 'POST',
          // The route asks the log folder before it answers.
          signal: AbortSignal.timeout(15000)
        })
      );
      return await this.handleResponse<{ operationId: string }>(res);
    } catch (error: unknown) {
      console.error('startGameCacheDetection error:', error);
      throw error;
    }
  }

  /**
   * Joins the read in `slot` or sends a new one. `changedAt` is the `performance.now()` at which the
   * caller heard of a change: a read that began before it may hold what was true before the change,
   * so only one that began after it, or for the same event, is joined. A caller without a change
   * joins any read. A read that ends empties the slot only while it still holds that read.
   */
  private static shareRead<T>(
    slot: { current: SharedRead<T> | null },
    changedAt: number | undefined,
    send: () => Promise<T>
  ): Promise<T> {
    const running = slot.current;
    if (
      running &&
      (changedAt === undefined || running.sameTurn || running.startedAt >= changedAt)
    ) {
      return running.answer;
    }

    const startedAt = performance.now();
    const read: SharedRead<T> = {
      startedAt,
      sameTurn: true,
      answer: send().finally(() => {
        if (slot.current === read) slot.current = null;
      })
    };
    slot.current = read;
    queueMicrotask(() => {
      read.sameTurn = false;
    });
    return read.answer;
  }

  // StorageSection and GameCacheDetector mount on one tick and hear the same events, so they share
  // one request for the same data.
  private static _cachedGameDetectionInFlight: {
    current: SharedRead<CachedGameDetectionResponse> | null;
  } = { current: null };

  // Get cached game detection results from database (if available)
  static getCachedGameDetection(changedAt?: number): Promise<CachedGameDetectionResponse> {
    return ApiService.shareRead(ApiService._cachedGameDetectionInFlight, changedAt, async () => {
      try {
        const res = await fetch(`${API_BASE}/games/detect/cached`, ApiService.getFetchOptions({}));
        return await ApiService.handleResponse<CachedGameDetectionResponse>(res);
      } catch (error: unknown) {
        console.error('getCachedGameDetection error:', error);
        throw error;
      }
    });
  }

  // Remove all cache files for a specific game (fire-and-forget, requires auth)
  static async removeGameFromCache(steamAppId: number): Promise<{
    message: string;
    operationId: string;
    appId: string;
    gameName: string;
    status: OperationStartResponse['status'];
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/games/${steamAppId}?${CACHE_FILE_REMOVAL_SCOPE}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
          // Returns immediately with 202 Accepted - removal happens in background
        })
      );
      return await this.handleResponse<{
        message: string;
        operationId: string;
        appId: string;
        gameName: string;
        status: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeGameFromCache error:', error);
      throw error;
    }
  }

  // Remove all cache files for a specific Epic game by its Epic app id, since two Epic games can
  // share a title; the name is the operation's display text (fire-and-forget, requires auth)
  static async removeEpicGameFromCache(
    gameName: string,
    epicAppId: string
  ): Promise<{
    message: string;
    operationId: string;
    appId: string;
    gameName: string;
    status: OperationStartResponse['status'];
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/games/epic/${encodeURIComponent(gameName)}?${CACHE_FILE_REMOVAL_SCOPE}&epicAppId=${encodeURIComponent(epicAppId)}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
          // Returns immediately with 202 Accepted - removal happens in background
        })
      );
      return await this.handleResponse<{
        message: string;
        operationId: string;
        appId: string;
        gameName: string;
        status: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeEpicGameFromCache error:', error);
      throw error;
    }
  }

  // Remove all cache files for a specific named game (Blizzard/Riot/Xbox) by service + name, and by
  // its game key when it has one (two Xbox editions can share a title) (fire-and-forget, requires auth)
  static async removeNamedGameFromCache(
    service: string,
    gameName: string,
    gameKey: string | null
  ): Promise<{
    message: string;
    operationId: string;
    appId: string;
    gameName: string;
    status: OperationStartResponse['status'];
  }> {
    const keyQuery = gameKey !== null ? `&gameKey=${encodeURIComponent(gameKey)}` : '';
    try {
      const res = await fetch(
        `${API_BASE}/games/named/${encodeURIComponent(service)}/${encodeURIComponent(gameName)}?${CACHE_FILE_REMOVAL_SCOPE}${keyQuery}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
          // Returns immediately with 202 Accepted - removal happens in background
        })
      );
      return await this.handleResponse<{
        message: string;
        operationId: string;
        appId: string;
        gameName: string;
        status: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeNamedGameFromCache error:', error);
      throw error;
    }
  }

  // Check which of the given services require the no-log removal path under the current mode.
  static async getNoLogServices(names: string[], signal?: AbortSignal): Promise<string[]> {
    if (names.length === 0) return [];
    const params = new URLSearchParams();
    for (const name of names) {
      params.append('names', name);
    }
    try {
      const res = await fetch(
        `${API_BASE}/cache/services/no-log?${params.toString()}`,
        this.getFetchOptions({ method: 'GET', signal })
      );
      const response = await this.handleResponse<{ services: string[] }>(res);
      return response.services;
    } catch (error: unknown) {
      console.error('getNoLogServices error:', error);
      throw error;
    }
  }

  // Remove all cache files for a specific service (fire-and-forget, requires auth)
  static async removeServiceFromCache(
    serviceName: string,
    limits?: { maxFiles: number; maxBytes: number }
  ): Promise<{
    message: string;
    serviceName: string;
    status: OperationStartResponse['status'];
    operationId: string;
  }> {
    const limitsQuery =
      limits !== undefined ? `&maxFiles=${limits.maxFiles}&maxBytes=${limits.maxBytes}` : '';
    try {
      const res = await fetch(
        `${API_BASE}/cache/services/${encodeURIComponent(serviceName)}?${CACHE_FILE_REMOVAL_SCOPE}${limitsQuery}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
          // Returns immediately with 202 Accepted - removal happens in background
        })
      );
      return await this.handleResponse<{
        message: string;
        serviceName: string;
        status: OperationStartResponse['status'];
        operationId: string;
      }>(res);
    } catch (error: unknown) {
      console.error('removeServiceFromCache error:', error);
      throw error;
    }
  }

  // Remove the cache files no detected game or service claims (fire-and-forget, requires auth).
  // The caps are the counted figures the person confirmed; the server deletes nothing beyond them.
  static async removeUnmappedFiles(
    maxFiles: number,
    maxBytes: number
  ): Promise<{ operationId: string }> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/unmapped?${CACHE_FILE_REMOVAL_SCOPE}&maxFiles=${maxFiles}&maxBytes=${maxBytes}`,
        this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      return await this.handleResponse<{ operationId: string }>(res);
    } catch (error: unknown) {
      console.error('removeUnmappedFiles error:', error);
      throw error;
    }
  }

  // Start the background count of the cache files a removal would delete (requires auth). The
  // count walks the same URLs and probes the same slices the removal walks, so it costs minutes
  // on a large entity, which is why it is a tracked operation the caller can cancel rather than
  // a plain request. One method per removal route, because the identity differs.
  static async startServiceCacheFileCount(serviceName: string): Promise<CacheFileCountStart> {
    return this.startCacheFileCount(
      `${API_BASE}/cache/count/service/${encodeURIComponent(serviceName)}`,
      'startServiceCacheFileCount'
    );
  }

  static async startGameCacheFileCount(steamAppId: number): Promise<CacheFileCountStart> {
    return this.startCacheFileCount(
      `${API_BASE}/cache/count/game/${steamAppId}`,
      'startGameCacheFileCount'
    );
  }

  static async startEpicGameCacheFileCount(
    gameName: string,
    epicAppId: string
  ): Promise<CacheFileCountStart> {
    return this.startCacheFileCount(
      `${API_BASE}/cache/count/game/epic/${encodeURIComponent(gameName)}?epicAppId=${encodeURIComponent(epicAppId)}`,
      'startEpicGameCacheFileCount'
    );
  }

  static async startNamedGameCacheFileCount(
    service: string,
    gameName: string,
    gameKey: string | null
  ): Promise<CacheFileCountStart> {
    const keyQuery = gameKey !== null ? `?gameKey=${encodeURIComponent(gameKey)}` : '';
    return this.startCacheFileCount(
      `${API_BASE}/cache/count/game/named/${encodeURIComponent(service)}/${encodeURIComponent(gameName)}${keyQuery}`,
      'startNamedGameCacheFileCount'
    );
  }

  static async startUnmappedCacheFileCount(): Promise<CacheFileCountStart> {
    return this.startCacheFileCount(
      `${API_BASE}/cache/count/unmapped`,
      'startUnmappedCacheFileCount'
    );
  }

  private static async startCacheFileCount(
    url: string,
    label: string
  ): Promise<CacheFileCountStart> {
    try {
      const res = await fetch(
        url,
        this.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(15000)
        })
      );
      return await this.handleResponse<CacheFileCountStart>(res);
    } catch (error: unknown) {
      console.error(`${label} error:`, error);
      throw error;
    }
  }

  // Poll one running count by the id its start returned. `cacheFilesFound` is present only once
  // the count finished; while it runs, `stageKey` and `context` carry the progress line the
  // confirmation shows.
  static async getCacheFileCountStatus(operationId: string): Promise<CacheFileCountStatus> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/count/${encodeURIComponent(operationId)}/status`,
        this.getFetchOptions({
          signal: AbortSignal.timeout(10000)
        })
      );
      return await this.handleResponse<CacheFileCountStatus>(res);
    } catch (error: unknown) {
      console.error('getCacheFileCountStatus error:', error);
      throw error;
    }
  }

  // Move a running cache-file count to the background so the dialog can close without stopping it.
  static async keepCacheFileCountInBackground(operationId: string): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/count/${encodeURIComponent(operationId)}/background`,
        this.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(5000)
        })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('keepCacheFileCountInBackground error:', error);
      throw error;
    }
  }

  // Stop a dialog's cache-file count on close; the server ignores this if the count is already
  // running in the background.
  static async stopCacheFileCount(operationId: string): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/count/${encodeURIComponent(operationId)}/stop`,
        this.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(5000)
        })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('stopCacheFileCount error:', error);
      throw error;
    }
  }

  // Remove ALL evicted downloads, log entries, and detection rows in one batched backend
  // operation (single log rewrite pass + single DB transaction + single disk-summary refresh).
  // Progress/cancel flow through the standard eviction_removal notification (bulk scope).
  static async removeAllEvicted(): Promise<{
    operationId: string;
    status?: OperationStartResponse['status'];
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/evicted`,
        this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      return await this.handleResponse<{ operationId: string }>(res);
    } catch (error: unknown) {
      console.error('removeAllEvicted error:', error);
      throw error;
    }
  }

  // Remove only the evicted downloads (and their log entries) for a Steam game (fire-and-forget, requires auth)
  static async removeEvictedForGame(steamAppId: number): Promise<{
    operationId: string;
    scope: string;
    key: string;
    status?: OperationStartResponse['status'];
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/evicted/steam?key=${steamAppId}`,
        this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      return await this.handleResponse<{
        operationId: string;
        scope: string;
        key: string;
        status?: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeEvictedForGame error:', error);
      throw error;
    }
  }

  // Remove only the evicted downloads (and their log entries) for an Epic game (fire-and-forget, requires auth)
  static async removeEvictedForEpicGame(epicAppId: string): Promise<{
    operationId: string;
    scope: string;
    key: string;
    status?: OperationStartResponse['status'];
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/evicted/epic?key=${encodeURIComponent(epicAppId)}`,
        this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      return await this.handleResponse<{
        operationId: string;
        scope: string;
        key: string;
        status?: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeEvictedForEpicGame error:', error);
      throw error;
    }
  }

  // Remove only the evicted downloads (and their log entries) for a non-game service (fire-and-forget, requires auth)
  static async removeEvictedForService(serviceName: string): Promise<{
    operationId: string;
    scope: string;
    key: string;
    status?: OperationStartResponse['status'];
  }> {
    try {
      const res = await fetch(
        `${API_BASE}/cache/evicted/service?key=${encodeURIComponent(serviceName)}`,
        this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      return await this.handleResponse<{
        operationId: string;
        scope: string;
        key: string;
        status?: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeEvictedForService error:', error);
      throw error;
    }
  }

  // Remove only the evicted downloads (and their log entries) for a named (Blizzard/Riot/Xbox)
  // game identified by (service, gameName), narrowed by its game key when it has one. Named games
  // have no Steam/Epic AppId, so they use a dedicated two-segment route. Fire-and-forget,
  // requires auth.
  static async removeEvictedForNamedGame(
    service: string,
    gameName: string,
    gameKey: string | null
  ): Promise<{
    operationId: string;
    scope: string;
    service: string;
    gameName: string;
    status?: OperationStartResponse['status'];
  }> {
    const keyQuery = gameKey !== null ? `?gameKey=${encodeURIComponent(gameKey)}` : '';
    try {
      const res = await fetch(
        `${API_BASE}/cache/evicted/named/${encodeURIComponent(service)}/${encodeURIComponent(gameName)}${keyQuery}`,
        this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      return await this.handleResponse<{
        operationId: string;
        scope: string;
        service: string;
        gameName: string;
        status?: OperationStartResponse['status'];
      }>(res);
    } catch (error: unknown) {
      console.error('removeEvictedForNamedGame error:', error);
      throw error;
    }
  }

  // Get active cache operations (for recovery on page load)
  // Note: Used by NotificationsContext for operation recovery

  // Get all active removal operations (games, services, corruption)
  // Used for universal recovery on page refresh

  // Get guest session duration configuration with source labeling (admin-only).
  static async getGuestSessionDuration(signal?: AbortSignal): Promise<GuestDurationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/auth/guest/config/duration`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<GuestDurationResponse>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getGuestSessionDuration error:', error);
      }
      throw error;
    }
  }

  // Set or clear the guest session duration UI override.
  // Pass `null` to clear the override and revert to env/appsettings default.
  static async setGuestSessionDuration(
    durationHours: number | null
  ): Promise<GuestDurationResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/auth/guest/config/duration`,
        this.getJsonFetchOptions(
          { durationHours },
          { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<GuestDurationResponse>(res);
    } catch (error: unknown) {
      console.error('setGuestSessionDuration error:', error);
      throw error;
    }
  }

  // ==================== Events API ====================

  // Get all events
  static async getEvents(signal?: AbortSignal): Promise<Event[]> {
    try {
      const res = await fetch(`${API_BASE}/events`, this.getFetchOptions({ signal }));
      return await this.handleResponse<Event[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getEvents error:', error);
      }
      throw error;
    }
  }

  // Get currently active events
  static async getActiveEvents(signal?: AbortSignal): Promise<Event[]> {
    try {
      const res = await fetch(`${API_BASE}/events/active`, this.getFetchOptions({ signal }));
      return await this.handleResponse<Event[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getActiveEvents error:', error);
      }
      throw error;
    }
  }

  // Get a single event by ID

  // Create a new event
  static async createEvent(data: CreateEventRequest): Promise<Event> {
    try {
      const res = await fetch(
        `${API_BASE}/events`,
        this.getJsonFetchOptions(data, {
          method: 'POST',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<Event>(res);
    } catch (error: unknown) {
      console.error('createEvent error:', error);
      throw error;
    }
  }

  // Update an existing event
  static async updateEvent(
    id: number,
    data: UpdateEventRequest
  ): Promise<SaveResult<Event, Event>> {
    try {
      const res = await fetch(
        `${API_BASE}/events/${id}`,
        this.getJsonFetchOptions(data, {
          method: 'PUT',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      const current = await this.readRefusedSave<Event>(res);
      if (current !== null) {
        return { status: 'stale', current };
      }
      return { status: 'saved', saved: await this.handleResponse<Event>(res) };
    } catch (error: unknown) {
      console.error('updateEvent error:', error);
      throw error;
    }
  }

  // Delete an event
  static async deleteEvent(id: number): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/events/${id}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      await assertOkOrGone(res);
    } catch (error: unknown) {
      console.error('deleteEvent error:', error);
      throw error;
    }
  }

  // Get downloads for an event

  // ==================== Downloads with Associations ====================

  // Get a single download with its events

  // Get events for multiple downloads in a single batch request
  static async getBatchDownloadEvents(
    downloadIds: number[],
    signal?: AbortSignal
  ): Promise<Record<number, { events: { id: number; name: string; colorIndex: number }[] }>> {
    if (downloadIds.length === 0) {
      return {};
    }
    // The route answers the first 500 ids it is sent and drops the rest, so a group larger than
    // that would leave its older rows permanently without their event tags. Send the ids in
    // slices and join the answers. Keyed by download id, so the order requests complete in
    // does not matter.
    const idsPerRequest = 500;
    try {
      const events: Record<number, { events: { id: number; name: string; colorIndex: number }[] }> =
        {};
      for (let start = 0; start < downloadIds.length; start += idsPerRequest) {
        // IMPORTANT: use getFetchOptions() to include credentials for HttpOnly session cookies.
        const res = await fetch(
          `${API_BASE}/downloads/batch-download-events`,
          this.getJsonFetchOptions(
            { downloadIds: downloadIds.slice(start, start + idsPerRequest) },
            { signal, method: 'POST', allowedInMockMode: true }
          )
        );
        Object.assign(
          events,
          await this.handleResponse<
            Record<number, { events: { id: number; name: string; colorIndex: number }[] }>
          >(res)
        );
      }
      return events;
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getBatchDownloadEvents error:', error);
      }
      throw error;
    }
  }

  // =====================================================
  // Real-time Download Speed API
  // =====================================================

  // Get current download speeds snapshot
  static async getCurrentSpeeds(signal?: AbortSignal): Promise<DownloadSpeedSnapshot> {
    try {
      const res = await fetch(`${API_BASE}/speeds/current`, this.getFetchOptions({ signal }));
      return await this.handleResponse<DownloadSpeedSnapshot>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getCurrentSpeeds error:', error);
      }
      throw error;
    }
  }

  // In-flight dedupe, same reason as getCachedGameDetection: the four Management sections that
  // read the scan gate mount on one tick, and every CacheScanBlockedChanged sends all four back
  // at once, so one answer was being fetched four times. Takes no AbortSignal, because a shared
  // promise cannot honor one caller's cancellation without canceling the others, and no caller
  // passes one.
  private static _cacheScanBlockedInFlight: {
    current: SharedRead<CacheScanBlockedResponse> | null;
  } = { current: null };

  // Would a cache scan be refused right now. Answered from the UNFILTERED download set, so a
  // hidden client's download blocks scans the same as anyone else's.
  static getCacheScanBlocked(changedAt?: number): Promise<CacheScanBlockedResponse> {
    return ApiService.shareRead(ApiService._cacheScanBlockedInFlight, changedAt, async () => {
      try {
        const res = await fetch(`${API_BASE}/speeds/scan-blocked`, ApiService.getFetchOptions({}));
        return await ApiService.handleResponse<CacheScanBlockedResponse>(res);
      } catch (error: unknown) {
        if (!isAbortError(error)) {
          console.error('getCacheScanBlocked error:', error);
        }
        throw error;
      }
    });
  }

  // Get historical download speeds for a time period
  static async getSpeedHistory(minutes = 60, signal?: AbortSignal): Promise<SpeedHistorySnapshot> {
    try {
      const res = await fetch(
        `${API_BASE}/speeds/history?minutes=${minutes}`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<SpeedHistorySnapshot>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getSpeedHistory error:', error);
      }
      throw error;
    }
  }

  // ==================== Client Groups API ====================

  // Get all client groups
  static async getClientGroups(signal?: AbortSignal): Promise<ClientGroup[]> {
    try {
      const res = await fetch(`${API_BASE}/client-groups`, this.getFetchOptions({ signal }));
      return await this.handleResponse<ClientGroup[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getClientGroups error:', error);
      }
      throw error;
    }
  }

  // Get a single client group by ID

  /**
   * Reads a 409 body from a clone, so a conflict this caller does not recognize still reaches the
   * shared throw site in `handleResponse` with its own stream unread.
   */
  private static async readConflictBody(
    response: Response
  ): Promise<Record<string, unknown> | null> {
    const body: unknown = await response
      .clone()
      .json()
      .catch(() => null);
    return typeof body === 'object' && body !== null ? (body as Record<string, unknown>) : null;
  }

  /**
   * Reads a refused save (`409` with `error: "changed-elsewhere"`), returning the stored row
   * sent back by the server, or null for any other status or conflict code.
   */
  static async readRefusedSave<TCurrent>(response: Response): Promise<TCurrent | null> {
    if (response.status !== 409) {
      return null;
    }
    const body = await this.readConflictBody(response);
    const current = body?.current;
    if (body?.error === 'changed-elsewhere' && typeof current === 'object' && current !== null) {
      return current as TCurrent;
    }
    return null;
  }

  private static async readRefusedGroupSave(
    response: Response
  ): Promise<({ status: 'stale' } & ClientGroupConflict) | null> {
    if (response.status !== 409) {
      return null;
    }
    // The nickname moved on after the editor loaded it, so nothing was written and the
    // server sent back its own copy to re-seed from.
    const body = await this.readConflictBody(response);
    const currentGroup = body?.currentGroup;
    if (
      typeof body?.error === 'string' &&
      typeof currentGroup === 'object' &&
      currentGroup !== null
    ) {
      return { status: 'stale', error: body.error, currentGroup: currentGroup as ClientGroup };
    }
    return null;
  }

  // Create a new client group
  static async createClientGroup(data: CreateClientGroupRequest): Promise<CreateClientGroupResult> {
    try {
      const res = await fetch(
        `${API_BASE}/client-groups`,
        this.getJsonFetchOptions(data, { method: 'POST' })
      );
      if (res.status === 409) {
        // Every requested address was already held elsewhere, so the server removed the nickname
        // it had just made: there is no group to return, only the rejection.
        const body = await this.readConflictBody(res);
        if (typeof body?.error === 'string' && Array.isArray(body.rejectedIps)) {
          return {
            status: 'rejected',
            error: body.error,
            rejectedIps: body.rejectedIps.filter((ip): ip is string => typeof ip === 'string')
          };
        }
      }
      const created = await this.handleResponse<CreateClientGroupResponse>(res);
      return { status: 'created', ...created };
    } catch (error: unknown) {
      console.error('createClientGroup error:', error);
      throw error;
    }
  }

  // Update an existing client group. `data.expectedUpdatedAtUtc` is the copy the editor started
  // from, and null or omitted asks for no precondition.
  static async updateClientGroup(
    id: number,
    data: UpdateClientGroupRequest
  ): Promise<UpdateClientGroupResult> {
    try {
      const res = await fetch(
        `${API_BASE}/client-groups/${id}`,
        this.getJsonFetchOptions(data, { method: 'PUT' })
      );
      const refused = await this.readRefusedGroupSave(res);
      if (refused !== null) {
        return refused;
      }
      const saved = await this.handleResponse<ClientGroup>(res);
      return { status: 'saved', ...saved };
    } catch (error: unknown) {
      console.error('updateClientGroup error:', error);
      throw error;
    }
  }

  // Delete a client group
  static async deleteClientGroup(id: number): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/client-groups/${id}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      await assertOkOrGone(res);
    } catch (error: unknown) {
      console.error('deleteClientGroup error:', error);
      throw error;
    }
  }

  // Replace a client group's whole membership in one request: anything missing from
  // clientIps is removed, so an edit session saves as a single atomic call.
  // `expectedUpdatedAtUtc` is the copy the editor started from, and null asks for no precondition.
  static async setClientGroupMembers(
    groupId: number,
    clientIps: string[],
    expectedUpdatedAtUtc: string | null
  ): Promise<SetMembersResult> {
    try {
      const res = await fetch(
        `${API_BASE}/client-groups/${groupId}/members`,
        this.getJsonFetchOptions({ clientIps, expectedUpdatedAtUtc }, { method: 'PUT' })
      );
      const refused = await this.readRefusedGroupSave(res);
      if (refused !== null) {
        return refused;
      }
      const saved = await this.handleResponse<SetMembersResponse>(res);
      return { status: 'saved', group: saved.group, rejectedIps: saved.rejectedIps };
    } catch (error: unknown) {
      console.error('setClientGroupMembers error:', error);
      throw error;
    }
  }

  // Get IP to group mapping for efficient lookups

  // =====================================================
  // Universal Operation Cancellation APIs
  // =====================================================

  // Cancel any operation by ID. `alreadyFinished` is true when the operation was tracked but
  // had already reached a terminal state, so the request stopped nothing and any card still
  // showing it as running is stale. Optional because an older backend build omits the field.
  static async cancelOperation(operationId: string): Promise<{ alreadyFinished?: boolean }> {
    try {
      const res = await fetch(
        `${API_BASE}/operations/${operationId}/cancel`,
        this.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          signal: AbortSignal.timeout(5000)
        })
      );
      return await this.handleResponse<{ alreadyFinished?: boolean }>(res);
    } catch (error: unknown) {
      console.error('cancelOperation error:', error);
      throw error;
    }
  }

  static async closeOperation(operationId: string): Promise<void> {
    const res = await fetch(
      `${API_BASE}/operations/${operationId}/close`,
      this.getFetchOptions({
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        signal: AbortSignal.timeout(5000)
      })
    );
    await assertOkOrGone(res);
  }

  static async retryRepair(operationId: string): Promise<void> {
    const res = await fetch(
      `${API_BASE}/operations/${operationId}/retry-repair`,
      this.getFetchOptions({
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        signal: AbortSignal.timeout(5000)
      })
    );
    if (!res.ok) {
      await this.handleResponse<void>(res);
    }
  }

  static async forceKillOperation(operationId: string): Promise<{ operationId: string }> {
    try {
      const res = await fetch(
        `${API_BASE}/operations/${operationId}/force-kill`,
        this.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          // The server answers a running card after at most 10 s (a 5 s cancel grace, then a 5 s
          // wait after the kill), so the request needs room beyond that.
          signal: AbortSignal.timeout(20000)
        })
      );
      return await this.handleResponse<{ operationId: string }>(res);
    } catch (error: unknown) {
      console.error('forceKillOperation error:', error);
      throw error;
    }
  }

  // =====================
  // Prefill Admin APIs
  // =====================

  // Get prefill sessions (paginated)
  // A dialog can wait for this read, so it ends by itself when the caller brings no signal.
  static async getPrefillSessions(
    page = 1,
    pageSize = 20,
    status?: PrefillSessionStatus,
    platform?: string,
    signal: AbortSignal = AbortSignal.timeout(SAVE_TIMEOUT_MS)
  ): Promise<PrefillSessionsResponse> {
    try {
      const params = new URLSearchParams({ page: page.toString(), pageSize: pageSize.toString() });
      if (status) params.set('status', status);
      if (platform) params.append('platform', platform);
      const res = await fetch(
        `${API_BASE}/prefill-admin/sessions?${params}`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<PrefillSessionsResponse>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) console.error('getPrefillSessions error:', error);
      throw error;
    }
  }

  // Get active prefill sessions (in-memory)
  static async getActivePrefillSessions(
    signal: AbortSignal = AbortSignal.timeout(SAVE_TIMEOUT_MS)
  ): Promise<DaemonSessionDto[]> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/sessions/active`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<DaemonSessionDto[]>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) console.error('getActivePrefillSessions error:', error);
      throw error;
    }
  }

  // Get prefill history for a specific session
  static async getPrefillSessionHistory(
    sessionId: string,
    signal?: AbortSignal
  ): Promise<PrefillHistoryEntryDto[]> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/sessions/${sessionId}/history`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<PrefillHistoryEntryDto[]>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) console.error('getPrefillSessionHistory error:', error);
      throw error;
    }
  }

  // Terminate a specific prefill session
  static async terminatePrefillSession(
    sessionId: string,
    reason?: string,
    force = false
  ): Promise<{ message: string }> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/sessions/${sessionId}/terminate`,
        this.getJsonFetchOptions(
          { reason, force },
          { method: 'POST', signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<{ message: string }>(res);
    } catch (error: unknown) {
      console.error('terminatePrefillSession error:', error);
      throw error;
    }
  }

  // Terminate all prefill sessions
  static async terminateAllPrefillSessions(
    reason?: string,
    force = true
  ): Promise<{ count: number }> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/sessions/terminate-all`,
        this.getJsonFetchOptions(
          { reason, force },
          { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<{ count: number }>(res);
    } catch (error: unknown) {
      console.error('terminateAllPrefillSessions error:', error);
      throw error;
    }
  }

  // Get prefill user bans
  static async getPrefillBans(
    includeLifted = false,
    signal: AbortSignal = AbortSignal.timeout(SAVE_TIMEOUT_MS)
  ): Promise<BannedPrefillUserDto[]> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/bans?includeLifted=${includeLifted}`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<BannedPrefillUserDto[]>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) console.error('getPrefillBans error:', error);
      throw error;
    }
  }

  // Ban a prefill user by session ID
  static async banPrefillUserBySession(
    sessionId: string,
    reason?: string
  ): Promise<BannedPrefillUserDto> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/bans/by-session/${sessionId}`,
        this.getJsonFetchOptions(
          { reason },
          { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<BannedPrefillUserDto>(res);
    } catch (error: unknown) {
      console.error('banPrefillUserBySession error:', error);
      throw error;
    }
  }

  // Lift a prefill user ban
  static async liftPrefillBan(banId: number): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/bans/${banId}/lift`,
        this.getFetchOptions({
          method: 'POST',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      await assertOkOrGone(res);
    } catch (error: unknown) {
      console.error('liftPrefillBan error:', error);
      throw error;
    }
  }

  // =====================
  // Prefill Cache APIs
  // =====================

  // Get all cached apps
  static async getPrefillCachedApps(
    service: string,
    signal?: AbortSignal
  ): Promise<CachedAppDto[]> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/cache?service=${encodeURIComponent(service)}`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<CachedAppDto[]>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) console.error('getPrefillCachedApps error:', error);
      throw error;
    }
  }

  // Check cache status for apps via daemon (verifies manifests/build versions)
  static async getPrefillCacheStatus(
    sessionId: string,
    appIds: string[],
    serviceBasePath = 'steam-daemon',
    operatingSystems?: string[],
    signal?: AbortSignal
  ): Promise<PrefillCacheStatusDto> {
    try {
      const res = await fetch(
        `${API_BASE}/${serviceBasePath}/sessions/${sessionId}/cache-status`,
        this.getJsonFetchOptions(
          { appIds, operatingSystems },
          {
            method: 'POST',
            signal,
            allowedInMockMode: true
          }
        )
      );
      return await this.handleResponse<PrefillCacheStatusDto>(res);
    } catch (error: unknown) {
      if (!isAbortError(error)) console.error('getPrefillCacheStatus error:', error);
      throw error;
    }
  }

  // Cancel one run of a Prefill page session
  static async cancelPrefillRun(
    sessionId: string,
    runId: string,
    serviceBasePath: string
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/${serviceBasePath}/sessions/${sessionId}/runs/${runId}/cancel`,
        this.getFetchOptions({ method: 'POST' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('cancelPrefillRun error:', error);
      throw error;
    }
  }

  // End one run of a Prefill page session that is still reconnecting
  static async endReconnectingPrefillRun(
    sessionId: string,
    runId: string,
    serviceBasePath: string
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/${serviceBasePath}/sessions/${sessionId}/runs/${runId}/end-reconnecting`,
        this.getFetchOptions({ method: 'POST' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('endReconnectingPrefillRun error:', error);
      throw error;
    }
  }

  // End a Prefill page session and remove its container
  static async endPrefillSession(sessionId: string, serviceBasePath: string): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/${serviceBasePath}/sessions/${sessionId}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
        })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('endPrefillSession error:', error);
      throw error;
    }
  }

  // Clear entire prefill cache
  static async clearAllPrefillCache(service: string): Promise<{ message: string }> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/cache?service=${encodeURIComponent(service)}`,
        this.getFetchOptions({
          method: 'DELETE',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<{ message: string }>(res);
    } catch (error: unknown) {
      console.error('clearAllPrefillCache error:', error);
      throw error;
    }
  }

  // Drop one app's cached-depot records (database rows only, never cache files on disk)
  static async deletePrefillCachedApp(
    appId: string,
    service: string
  ): Promise<{ message: string; removedDepots: number; removedApps: number }> {
    try {
      const res = await fetch(
        `${API_BASE}/prefill-admin/cache/${encodeURIComponent(appId)}?service=${encodeURIComponent(service)}`,
        this.getFetchOptions({
          method: 'DELETE'
        })
      );
      return await this.handleResponse<{
        message: string;
        removedDepots: number;
        removedApps: number;
      }>(res);
    } catch (error: unknown) {
      console.error('deletePrefillCachedApp error:', error);
      throw error;
    }
  }

  // =====================================================
  // Migration / Import APIs
  // =====================================================

  // Validate a connection string for migration. The string holds the source password, so it goes in
  // the body rather than the address.
  static async validateMigrationConnection(connectionString: string): Promise<ValidationResult> {
    const res = await fetch(
      `${API_BASE}/migration/validate-connection`,
      this.getJsonFetchOptions(
        { connectionString },
        { method: 'POST', signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS) }
      )
    );
    return this.handleResponse<ValidationResult>(res);
  }

  // Import from LancacheManager database
  static async importFromLancacheManager(
    connectionString: string,
    batchSize: number,
    overwriteExisting: boolean
  ): Promise<ImportResult> {
    const res = await fetch(
      `${API_BASE}/migration/import-lancache-manager`,
      // No limit: the server answers once the whole import has ended and shows its progress meanwhile.
      this.getJsonFetchOptions(
        { connectionString, batchSize, overwriteExisting },
        { method: 'POST', signal: null }
      )
    );
    return this.handleResponse<ImportResult>(res);
  }

  // Whether an import runs, and which one. It ends by itself, so a read that gets no answer is tried again.
  static async getDatabaseImportStatus(): Promise<DataImportStatusResponse> {
    const res = await fetch(
      `${API_BASE}/migration/import/status`,
      this.getFetchOptions({ signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    return this.handleResponse<DataImportStatusResponse>(res);
  }

  // =====================================================
  // Epic Game Mappings API
  // =====================================================

  // Battle.net and Riot prefill anonymously, so their management cards have no session to read a
  // status from and poll this service-agnostic status route instead. The platforms that do log in
  // get the same numbers pushed over the prefill hub.
  static async getBattleNetDaemonStatus(): Promise<DaemonStatusDto> {
    const response = await fetch(`${API_BASE}/battlenet-daemon/status`, this.getFetchOptions());
    return ApiService.handleResponse<DaemonStatusDto>(response);
  }

  static async getRiotDaemonStatus(): Promise<DaemonStatusDto> {
    const response = await fetch(`${API_BASE}/riot-daemon/status`, this.getFetchOptions());
    return ApiService.handleResponse<DaemonStatusDto>(response);
  }

  // Xbox game mappings share Epic's SHARED-catalog model (AdminOnly read). Resolution is automatic
  // (Rust ingest + RustLogProcessor post-pass + the xboxMapping schedule), so this exposes just the
  // catalog, stats and search for the game-library list.
  static async getXboxGameMappings(): Promise<XboxGameMappingDto[]> {
    const response = await fetch(`${API_BASE}/xbox/game-mappings`, this.getFetchOptions());
    return ApiService.handleResponse<XboxGameMappingDto[]>(response);
  }

  static async getXboxMappingStats(): Promise<XboxMappingStats> {
    const response = await fetch(`${API_BASE}/xbox/game-mappings/stats`, this.getFetchOptions());
    return ApiService.handleResponse<XboxMappingStats>(response);
  }

  static async searchXboxGames(query: string): Promise<XboxGameMappingDto[]> {
    const response = await fetch(
      `${API_BASE}/xbox/game-mappings/search?q=${encodeURIComponent(query)}`,
      this.getFetchOptions()
    );
    return ApiService.handleResponse<XboxGameMappingDto[]>(response);
  }

  static assertIntegrationAccess(
    value: unknown,
    purpose: 'login' | 'management',
    status: number
  ): asserts value is IntegrationAccess {
    const access = value as IntegrationAccess | null;
    const flags = ['canSignIn', 'canLogout', 'canCancel', 'canRecover'] as const;
    if (
      !access ||
      typeof access !== 'object' ||
      Array.isArray(access) ||
      typeof access.canManage !== 'boolean' ||
      flags.some((flag) =>
        purpose === 'login'
          ? typeof access[flag] !== 'boolean'
          : access[flag] !== undefined && typeof access[flag] !== 'boolean'
      ) ||
      (access.ownershipReason != null && !isIntegrationReason(access.ownershipReason)) ||
      ((!access.canManage || (purpose === 'login' && !access.canSignIn)) &&
        !isIntegrationReason(access.ownershipReason))
    ) {
      throw new ApiError({
        kind: 'parse',
        status,
        message: i18n.t('errors.integration.statusUnavailable'),
        body: { stageKey: 'errors.integration.statusUnavailable' },
        cause: value
      });
    }
  }

  // Xbox mapping auth — mirrors Epic's auth-status/login/logout shape (daemon-free MSA device-code).
  static async getXboxMappingAuthStatus(attemptId?: string | null): Promise<XboxMappingAuthStatus> {
    const response = await fetch(
      `${API_BASE}/xbox/game-mappings/auth-status${attemptId ? `?attemptId=${encodeURIComponent(attemptId)}` : ''}`,
      this.getFetchOptions()
    );
    const status = await ApiService.handleResponse<XboxMappingAuthStatus>(response);
    this.assertIntegrationAccess(status, 'login', response.status);
    return status;
  }

  static async startXboxMappingLogin(
    signal: AbortSignal,
    login?: IntegrationLoginRequest
  ): Promise<{
    userCode: string;
    verificationUri: string;
    interval: number;
    attemptId: string;
    expiresAtUtc: string;
  }> {
    return withSaveLimit(signal, async (limited) => {
      const response = await fetch(
        `${API_BASE}/xbox/game-mappings/auth/login`,
        this.getJsonFetchOptions(login ?? {}, { method: 'POST', signal: limited })
      );
      return ApiService.handleResponse(response);
    });
  }

  static async logoutXboxMapping(): Promise<void> {
    const response = await fetch(
      `${API_BASE}/xbox/game-mappings/auth`,
      this.getFetchOptions({ method: 'DELETE' })
    );
    await ApiService.handleResponse(response);
  }

  // Cancels a pending device-code login poll (e.g. when the login modal is closed) WITHOUT clearing
  // credentials or signing out an already-authenticated account. Distinct from logoutXboxMapping.
  static async cancelXboxMappingLogin(attemptId?: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/xbox/game-mappings/auth/cancel`,
      this.getJsonFetchOptions({ attemptId }, { method: 'POST' })
    );
    await ApiService.handleResponse(response);
  }

  static async getEpicGameMappings(): Promise<EpicGameMappingDto[]> {
    const response = await fetch(`${API_BASE}/epic/game-mappings`, this.getFetchOptions());
    return ApiService.handleResponse<EpicGameMappingDto[]>(response);
  }

  static async getEpicMappingStats(): Promise<EpicMappingStats> {
    const response = await fetch(`${API_BASE}/epic/game-mappings/stats`, this.getFetchOptions());
    return ApiService.handleResponse<EpicMappingStats>(response);
  }

  static async searchEpicGames(query: string): Promise<EpicGameMappingDto[]> {
    const response = await fetch(
      `${API_BASE}/epic/game-mappings/search?q=${encodeURIComponent(query)}`,
      this.getFetchOptions()
    );
    return ApiService.handleResponse<EpicGameMappingDto[]>(response);
  }

  static async getEpicMappingAuthStatus(attemptId?: string | null): Promise<EpicMappingAuthStatus> {
    const response = await fetch(
      `${API_BASE}/epic/game-mappings/auth-status${attemptId ? `?attemptId=${encodeURIComponent(attemptId)}` : ''}`,
      // A sign-in whose code got no answer waits for this read, so it ends by itself.
      this.getFetchOptions({ signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    const status = await ApiService.handleResponse<EpicMappingAuthStatus>(response);
    this.assertIntegrationAccess(status, 'login', response.status);
    return status;
  }

  static async getEpicScheduleStatus(): Promise<EpicScheduleStatus> {
    const response = await fetch(`${API_BASE}/epic/game-mappings/schedule`, this.getFetchOptions());
    return ApiService.handleResponse<EpicScheduleStatus>(response);
  }

  static async startEpicMappingLogin(
    signal: AbortSignal,
    login?: IntegrationLoginRequest
  ): Promise<{ authorizationUrl: string; attemptId: string; expiresAtUtc: string }> {
    return withSaveLimit(signal, async (limited) => {
      const response = await fetch(
        `${API_BASE}/epic/game-mappings/auth/login`,
        this.getJsonFetchOptions(login ?? {}, { method: 'POST', signal: limited })
      );
      return ApiService.handleResponse(response);
    });
  }

  static async logoutEpicMapping(): Promise<void> {
    const response = await fetch(
      `${API_BASE}/epic/game-mappings/auth`,
      this.getFetchOptions({ method: 'DELETE' })
    );
    await ApiService.handleResponse(response);
  }

  static async completeEpicMappingAuth(
    authorizationCode: string,
    signal: AbortSignal,
    attemptId?: string
  ): Promise<void> {
    await withSaveLimit(signal, async (limited) => {
      const response = await fetch(
        `${API_BASE}/epic/game-mappings/auth/complete`,
        this.getJsonFetchOptions(
          { authorizationCode, attemptId },
          { method: 'POST', signal: limited }
        )
      );
      await ApiService.handleResponse(response);
    });
  }

  static async cancelEpicMappingLogin(attemptId: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/epic/game-mappings/schedule/refresh`,
      this.getJsonFetchOptions({ attemptId }, { method: 'DELETE' })
    );
    await ApiService.handleResponse(response);
  }

  // ── Log Rotation ──────────────────────────────────────────────────────────

  // ── Events ────────────────────────────────────────────────────────────────

  static async getEventDownloads<T>(eventId: number): Promise<T> {
    const response = await fetch(`${API_BASE}/events/${eventId}/downloads`, this.getFetchOptions());
    return ApiService.handleResponse<T>(response);
  }

  // ── Memory ────────────────────────────────────────────────────────────────

  static async getMemoryStats<T>(): Promise<T> {
    const response = await fetch(`${API_BASE}/memory`, this.getFetchOptions());
    return ApiService.handleResponse<T>(response);
  }

  // ── Sessions ──────────────────────────────────────────────────────────────

  static async getSessions<T>(page: number, pageSize: number): Promise<T> {
    const response = await fetch(
      `${API_BASE}/sessions?page=${page}&pageSize=${pageSize}`,
      this.getFetchOptions()
    );
    return ApiService.handleResponse<T>(response);
  }

  static async revokeSession(sessionId: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/sessions/${encodeURIComponent(sessionId)}/revoke`,
      this.getFetchOptions({ method: 'PATCH', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    await assertOkOrGone(response);
  }

  static async deleteSession(sessionId: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/sessions/${encodeURIComponent(sessionId)}`,
      this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    await assertOkOrGone(response);
  }

  static async getSessionPreferences<T>(sessionId: string): Promise<T> {
    const response = await fetch(
      `${API_BASE}/user-preferences/session/${encodeURIComponent(sessionId)}`,
      this.getFetchOptions()
    );
    return ApiService.handleResponse<T>(response);
  }

  static async updateSessionPreference(
    sessionId: string,
    key: string,
    value: unknown
  ): Promise<void> {
    const response = await fetch(
      `${API_BASE}/user-preferences/session/${encodeURIComponent(sessionId)}/${encodeURIComponent(key)}`,
      this.getJsonFetchOptions(value, {
        method: 'PATCH',
        signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
      })
    );
    await ApiService.handleResponse(response);
  }

  static async setSessionRefreshRate(sessionId: string, refreshRate: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/sessions/${encodeURIComponent(sessionId)}/refresh-rate`,
      this.getJsonFetchOptions(
        { refreshRate },
        { method: 'PATCH', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await ApiService.handleResponse(response);
  }

  static async updateOwnClientInfo(payload: {
    timezone: string | null;
    language: string | null;
    screenResolution: string | null;
  }): Promise<void> {
    const response = await fetch(
      `${API_BASE}/sessions/me/client-info`,
      this.getJsonFetchOptions(payload, { method: 'POST', allowedInMockMode: true })
    );
    await ApiService.handleResponse(response);
  }

  static async toggleGuestPrefillService(
    sessionId: string,
    service: string,
    enabled: boolean
  ): Promise<void> {
    const response = await fetch(
      `${API_BASE}/auth/guest/prefill/toggle/${encodeURIComponent(sessionId)}?service=${service}`,
      this.getJsonFetchOptions(
        { enabled },
        { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await ApiService.handleResponse(response);
  }

  static async bulkResetSessionsToDefaults<T>(): Promise<T> {
    const response = await fetch(
      `${API_BASE}/sessions/bulk/reset-to-defaults`,
      this.getFetchOptions({ method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    return ApiService.handleResponse<T>(response);
  }

  static async bulkClearGuestSessions<T>(): Promise<T> {
    const response = await fetch(
      `${API_BASE}/sessions/bulk/clear-guests`,
      this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    return ApiService.handleResponse<T>(response);
  }

  // ── Guest Config ──────────────────────────────────────────────────────────

  static async getGuestConfig<T>(): Promise<T> {
    const response = await fetch(`${API_BASE}/auth/guest/config`, this.getFetchOptions());
    return ApiService.handleResponse<T>(response);
  }

  static async setGuestConfigLock(isLocked: boolean): Promise<void> {
    const response = await fetch(
      `${API_BASE}/auth/guest/config/lock`,
      this.getJsonFetchOptions(
        { isLocked },
        { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await ApiService.handleResponse(response);
  }

  /**
   * The API key is sent explicitly because this runs while the database is unreachable: no
   * session cookie can be minted or validated in that state, so the key is the only credential
   * the endpoint can accept.
   */
  static async setExternalDbCredentials(
    payload: {
      host: string;
      port: number;
      database: string;
      username: string;
      password: string;
    },
    apiKey: string
  ): Promise<{ success: boolean; message: string; restartRequired: boolean }> {
    const response = await fetch(
      `${API_BASE}/setup/external`,
      ApiService.getJsonFetchOptions(payload, {
        method: 'POST',
        headers: { 'X-Api-Key': apiKey }
      })
    );
    return ApiService.handleResponse(response);
  }

  static async getGuestThemePreference<T>(): Promise<T> {
    const response = await fetch(`${API_BASE}/themes/preferences/guest`, this.getFetchOptions());
    return ApiService.handleResponse<T>(response);
  }

  static async setGuestThemePreference(themeId: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/themes/preferences/guest`,
      this.getJsonFetchOptions(
        { themeId },
        { method: 'PUT', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await ApiService.handleResponse(response);
  }

  static async getDefaultGuestRefreshRate<T>(): Promise<T> {
    const response = await fetch(
      `${API_BASE}/system/default-guest-refresh-rate`,
      this.getFetchOptions()
    );
    return ApiService.handleResponse<T>(response);
  }

  static async setDefaultGuestRefreshRate(refreshRate: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/system/default-guest-refresh-rate`,
      this.getJsonFetchOptions(
        { refreshRate },
        { method: 'PATCH', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await ApiService.handleResponse(response);
  }

  static async setGuestRefreshRateLock(locked: boolean): Promise<void> {
    const response = await fetch(
      `${API_BASE}/system/guest-refresh-rate-lock`,
      this.getJsonFetchOptions(
        { locked },
        { method: 'PATCH', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await ApiService.handleResponse(response);
  }

  // ── Prefill Defaults ──────────────────────────────────────────────────────

  static async getPrefillDefaults(service: string): Promise<PrefillDefaults> {
    const response = await fetch(
      `${API_BASE}/system/prefill-defaults?service=${service}`,
      this.getFetchOptions()
    );
    return ApiService.handleResponse<PrefillDefaults>(response);
  }

  static async updatePrefillDefaults(changes: Partial<PrefillDefaults>): Promise<void> {
    const response = await fetch(
      `${API_BASE}/system/prefill-defaults`,
      // Later picks on the same control wait behind this save, so it cannot be left unanswered.
      this.getJsonFetchOptions(changes, {
        method: 'PATCH',
        signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
      })
    );
    await ApiService.handleResponse(response);
  }

  // ── Steam Auth ────────────────────────────────────────────────────────────

  static async clearSteamAuth(): Promise<void> {
    const response = await fetch(
      `${API_BASE}/steam-auth`,
      this.getFetchOptions({
        method: 'DELETE',
        signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
      })
    );
    await ApiService.handleResponse(response);
  }

  // Cancels an in-flight sign-in (e.g. when the login modal is closed) WITHOUT clearing credentials
  // or signing out an already-authenticated account. Distinct from clearSteamAuth.
  static async cancelSteamLogin(attemptId?: string): Promise<void> {
    const response = await fetch(
      `${API_BASE}/steam-auth/login/cancel`,
      this.getJsonFetchOptions({ attemptId }, { method: 'POST' })
    );
    await ApiService.handleResponse(response);
  }

  // ── Version ───────────────────────────────────────────────────────────────

  static async getVersionResponse(): Promise<VersionResponse> {
    const response = await fetch(`${API_BASE}/version`, this.getFetchOptions());
    return await ApiService.handleResponse<VersionResponse>(response);
  }

  static async getVersion(): Promise<string> {
    const data = await this.getVersionResponse();
    // handleResponse returns undefined on an empty 2xx body; default to '' rather than deref.
    return data?.version ?? '';
  }

  // The Schedules page and the full scan prompt wait for this read, so it ends by itself, also when
  // the caller brings a signal of its own.
  static async getSchedules(signal?: AbortSignal): Promise<ServiceScheduleInfo[]> {
    const read = async (limited: AbortSignal): Promise<ServiceScheduleInfo[]> => {
      const res = await fetch(
        `${API_BASE}/system/schedules`,
        this.getFetchOptions({ signal: limited })
      );
      return await this.handleResponse<ServiceScheduleInfo[]>(res);
    };
    try {
      return signal
        ? await withSaveLimit(signal, read)
        : await read(AbortSignal.timeout(SAVE_TIMEOUT_MS));
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getSchedules error:', error);
      }
      throw error;
    }
  }

  static async getScheduleHistory(
    query: ScheduleHistoryQuery,
    signal?: AbortSignal
  ): Promise<ScheduleExecutionResponse> {
    const params = new URLSearchParams({
      page: query.page.toString(),
      pageSize: query.pageSize.toString()
    });
    if (query.search.trim().length > 0) params.set('search', query.search.trim());
    if (query.serviceKey.length > 0) params.set('serviceKey', query.serviceKey);
    if (query.status.length > 0) params.set('status', query.status);
    const response = await fetch(
      `${API_BASE}/system/schedules/history?${params}`,
      this.getFetchOptions({ signal })
    );
    return await this.handleResponse<ScheduleExecutionResponse>(response);
  }

  static async updateSchedule(serviceKey: string, intervalHours: number): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/${serviceKey}`,
        this.getJsonFetchOptions({ intervalHours }, { method: 'PUT' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('updateSchedule error:', error);
      throw error;
    }
  }

  /** `null` clears the schedule and puts the service back on its plain interval, which is left
   * untouched on the server for exactly that purpose. */
  static async setScheduleCustomSchedule(
    serviceKey: string,
    customSchedule: CustomSchedule | null,
    expected?: StoredTiming
  ): Promise<SaveResult<void, StoredTiming>> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/${serviceKey}/customSchedule`,
        this.getJsonFetchOptions(
          { customSchedule, expected },
          { method: 'PUT', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      const current = await this.readRefusedSave<StoredTiming>(res);
      if (current !== null) {
        return { status: 'stale', current };
      }
      await this.handleResponse<void>(res);
      return { status: 'saved', saved: undefined };
    } catch (error: unknown) {
      console.error('setScheduleCustomSchedule error:', error);
      throw error;
    }
  }

  static async setScheduleRunOnStartup(serviceKey: string, runOnStartup: boolean): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/${serviceKey}/runOnStartup`,
        this.getJsonFetchOptions({ runOnStartup }, { method: 'PUT' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('setScheduleRunOnStartup error:', error);
      throw error;
    }
  }

  static async setScheduleNotificationMode(
    serviceKey: string,
    mode: NotificationMode
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/${serviceKey}/notificationMode`,
        this.getJsonFetchOptions(mode, { method: 'PUT' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('setScheduleNotificationMode error:', error);
      throw error;
    }
  }

  static async setScheduleNotificationDisplayMode(
    serviceKey: string,
    displayMode: NotificationDisplayMode
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/${serviceKey}/notificationDisplayMode`,
        this.getJsonFetchOptions(displayMode, { method: 'PUT' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('setScheduleNotificationDisplayMode error:', error);
      throw error;
    }
  }

  static async getGlobalNotificationDisplayMode(): Promise<NotificationDisplayMode> {
    const res = await fetch(
      `${API_BASE}/system/schedules/notification-display-mode`,
      this.getFetchOptions()
    );
    const response = await this.handleResponse<{ mode: NotificationDisplayMode }>(res);
    return response.mode;
  }

  static async setGlobalNotificationDisplayMode(mode: NotificationDisplayMode): Promise<void> {
    const res = await fetch(
      `${API_BASE}/system/schedules/notification-display-mode`,
      this.getJsonFetchOptions(mode, { method: 'PUT' })
    );
    await this.handleResponse<void>(res);
  }

  static async clearScheduleNotificationDisplayMode(serviceKey: string): Promise<void> {
    const res = await fetch(
      `${API_BASE}/system/schedules/${serviceKey}/notificationDisplayMode`,
      this.getFetchOptions({ method: 'DELETE' })
    );
    await this.handleResponse<void>(res);
  }

  static async setScheduleScanMode(
    serviceKey: string,
    scanMode: GameDetectionScanMode
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/${serviceKey}/scanMode`,
        this.getJsonFetchOptions(scanMode, { method: 'PUT' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('setScheduleScanMode error:', error);
      throw error;
    }
  }

  static async triggerSchedule(serviceKey: string): Promise<OperationStartResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/${serviceKey}/run`,
        this.getFetchOptions({ method: 'POST' })
      );
      return await this.handleResponse<OperationStartResponse>(res);
    } catch (error: unknown) {
      console.error('triggerSchedule error:', error);
      throw error;
    }
  }

  static async resetSchedules(): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/reset`,
        this.getFetchOptions({ method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('resetSchedules error:', error);
      throw error;
    }
  }

  static async getScheduledPrefillConfig(signal?: AbortSignal): Promise<ScheduledPrefillConfigDto> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/scheduledPrefill/config`,
        this.getFetchOptions({ signal })
      );
      const config = await this.handleResponse<ScheduledPrefillConfigDto>(res);
      return normalizeScheduledPrefillConfig(config);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getScheduledPrefillConfig error:', error);
      }
      throw error;
    }
  }

  static async createScheduledPrefillSchedule(
    platform: ScheduledPrefillServiceId,
    schedule: ScheduledPrefillSchedule
  ): Promise<ScheduledPrefillConfigDto> {
    const res = await fetch(
      `${API_BASE}/system/schedules/scheduledPrefill/services/${platform}/schedules`,
      this.getJsonFetchOptions(schedule, {
        method: 'POST',
        signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
      })
    );
    return this.handleResponse<ScheduledPrefillConfigDto>(res);
  }

  static async updateScheduledPrefillSchedule(
    platform: ScheduledPrefillServiceId,
    schedule: ScheduledPrefillSchedule,
    expected: ScheduledPrefillSchedule
  ): Promise<SaveResult<ScheduledPrefillConfigDto, ScheduledPrefillSchedule>> {
    const res = await fetch(
      `${API_BASE}/system/schedules/scheduledPrefill/services/${platform}/schedules/${encodeURIComponent(schedule.id)}`,
      this.getJsonFetchOptions(
        { ...schedule, expected },
        { method: 'PUT', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    const current = await this.readRefusedSave<ScheduledPrefillSchedule>(res);
    if (current !== null) {
      return { status: 'stale', current };
    }
    return { status: 'saved', saved: await this.handleResponse<ScheduledPrefillConfigDto>(res) };
  }

  static async setScheduledPrefillScheduleEnabled(
    platform: ScheduledPrefillServiceId,
    scheduleId: string,
    enabled: boolean
  ): Promise<ScheduledPrefillConfigDto> {
    const res = await fetch(
      `${API_BASE}/system/schedules/scheduledPrefill/services/${platform}/schedules/${encodeURIComponent(scheduleId)}/enabled`,
      this.getJsonFetchOptions({ enabled }, { method: 'PUT' })
    );
    return this.handleResponse<ScheduledPrefillConfigDto>(res);
  }

  static async setScheduledPrefillScheduleTiming(
    platform: ScheduledPrefillServiceId,
    scheduleId: string,
    intervalHours: number,
    customSchedule: CustomSchedule | null,
    expected?: StoredTiming
  ): Promise<SaveResult<ScheduledPrefillConfigDto, StoredTiming>> {
    const res = await fetch(
      `${API_BASE}/system/schedules/scheduledPrefill/services/${platform}/schedules/${encodeURIComponent(scheduleId)}/timing`,
      this.getJsonFetchOptions(
        { intervalHours, customSchedule, expected },
        { method: 'PUT', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    const current = await this.readRefusedSave<StoredTiming>(res);
    if (current !== null) {
      return { status: 'stale', current };
    }
    return { status: 'saved', saved: await this.handleResponse<ScheduledPrefillConfigDto>(res) };
  }

  static async deleteScheduledPrefillSchedule(
    platform: ScheduledPrefillServiceId,
    scheduleId: string
  ): Promise<void> {
    const res = await fetch(
      `${API_BASE}/system/schedules/scheduledPrefill/services/${platform}/schedules/${encodeURIComponent(scheduleId)}`,
      this.getFetchOptions({ method: 'DELETE', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    await assertOkOrGone(res);
  }

  static async setScheduledPrefillSchedulesEnabled(
    enabled: boolean
  ): Promise<ScheduledPrefillConfigDto> {
    const res = await fetch(
      `${API_BASE}/system/schedules/scheduledPrefill/schedules/enabled`,
      this.getJsonFetchOptions({ enabled }, { method: 'PUT' })
    );
    return this.handleResponse<ScheduledPrefillConfigDto>(res);
  }

  static async setScheduledPrefillPersistence(
    mode: ScheduledPrefillPersistenceMode
  ): Promise<ScheduledPrefillConfigDto> {
    const res = await fetch(
      `${API_BASE}/system/schedules/scheduledPrefill/settings`,
      this.getJsonFetchOptions(
        { mode },
        { method: 'PUT', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    return this.handleResponse<ScheduledPrefillConfigDto>(res);
  }

  static async getScheduledPrefillSchedule(
    signal?: AbortSignal
  ): Promise<ScheduledPrefillServiceScheduleDto[]> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/scheduledPrefill/schedule`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<ScheduledPrefillServiceScheduleDto[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getScheduledPrefillSchedule error:', error);
      }
      throw error;
    }
  }

  /**
   * Starts one scheduled-prefill platform immediately. Neither outcome below is a failure, so both
   * come back as a flag rather than being thrown: 409 means that platform is already running. The run
   * starts on its own task, so it never waits behind another platform's run and there is no third
   * outcome to report.
   */
  static async runScheduledPrefillService(
    platform: ScheduledPrefillServiceId,
    scheduleId: string
  ): Promise<{ alreadyRunning: boolean }> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/scheduledPrefill/services/${platform}/schedules/${scheduleId}/run`,
        this.getFetchOptions({ method: 'POST' })
      );
      if (res.status === 409) {
        return { alreadyRunning: true };
      }
      await this.handleResponse(res);
      return { alreadyRunning: false };
    } catch (error: unknown) {
      console.error('runScheduledPrefillService error:', error);
      throw error;
    }
  }

  static async getPersistentPrefillContainers(
    signal?: AbortSignal
  ): Promise<PersistentPrefillContainerDto[]> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/list`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<PersistentPrefillContainerDto[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getPersistentPrefillContainers error:', error);
      }
      throw error;
    }
  }

  static async getPersistentPrefillRunFailedGames(
    service: PersistentPrefillServiceId,
    runId: string,
    signal?: AbortSignal
  ): Promise<PrefillRunFailedGame[]> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/runs/${encodeURIComponent(runId)}/failed-games?service=${encodeURIComponent(service)}`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<PrefillRunFailedGame[]>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getPersistentPrefillRunFailedGames error:', error);
      }
      throw error;
    }
  }

  static async getPersistentIntegrationLoginAvailability(
    service: PersistentPrefillServiceId,
    signal?: AbortSignal
  ): Promise<PersistentIntegrationLoginAvailability> {
    const res = await fetch(
      `${API_BASE}/system/prefill/persistent/integration-login?service=${encodeURIComponent(service)}`,
      this.getFetchOptions({ signal })
    );
    const availability = await this.handleResponse<PersistentIntegrationLoginAvailability>(res);
    if (
      !availability ||
      typeof availability !== 'object' ||
      Array.isArray(availability) ||
      typeof availability.available !== 'boolean' ||
      (availability.account != null && typeof availability.account !== 'string') ||
      (availability.reason != null && !isIntegrationReason(availability.reason)) ||
      (availability.available === false && !isIntegrationReason(availability.reason))
    ) {
      throw new ApiError({
        kind: 'parse',
        status: res.status,
        message: i18n.t('errors.integration.statusUnavailable'),
        body: { stageKey: 'errors.integration.statusUnavailable' },
        cause: availability
      });
    }
    return availability;
  }

  /**
   * Lists owned games (+ up-to-date cached app ids) for the RUNNING persistent session of a service.
   * Hits the AdminOnly endpoint that bypasses per-user session ownership (safe because it is
   * restricted to persistent/system-owned sessions), avoiding the 403 from the user-scoped
   * `/{service}-daemon/sessions/{id}/games` route which checks session.UserId == admin session id.
   */
  static async getPersistentPrefillGames(
    service: PersistentPrefillServiceId,
    signal?: AbortSignal,
    expectedSessionId?: string,
    operatingSystems?: string[]
  ): Promise<PersistentPrefillGamesDto> {
    try {
      const query = new URLSearchParams({ service });
      if (expectedSessionId) query.set('expectedSessionId', expectedSessionId);
      for (const operatingSystem of operatingSystems ?? [])
        query.append('operatingSystems', operatingSystem);
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/games?${query}`,
        this.getFetchOptions({
          signal
        })
      );
      return await this.handleResponse<PersistentPrefillGamesDto>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getPersistentPrefillGames error:', error);
      }
      throw error;
    }
  }

  private static pageSessionRoot(key: LoginKey): string | null {
    const { service, sessionId } = splitLoginKey(key);
    if (sessionId === null) {
      return null;
    }
    const basePath = prefillServiceConfig(
      persistentPrefillServiceToEventKey(service)
    ).serviceBasePath;
    return `${API_BASE}/${basePath}/sessions/${encodeURIComponent(sessionId)}`;
  }

  static async startPersistentLogin(
    service: LoginKey,
    sessionId?: string,
    reuseIntegration = false,
    loginId?: string
  ): Promise<PersistentChallengeResponse> {
    try {
      const root = this.pageSessionRoot(service);
      const url = root ? `${root}/login` : `${API_BASE}/system/prefill/persistent/login`;
      const body = root ? { loginId } : { service, sessionId, reuseIntegration, loginId };
      // No limit here: the sign-in runs on its own clock and has a Cancel.
      const res = await fetch(
        url,
        this.getJsonFetchOptions(body, { method: 'POST', signal: null })
      );
      return await this.handleResponse<PersistentChallengeResponse>(res);
    } catch (error: unknown) {
      console.error('startPersistentLogin error:', error);
      throw error;
    }
  }

  /**
   * Parses the typed 409 body `{ error, state }` from the persistent-login session-pinning REST
   * leg (RC3 fix) and attaches it as `.cause`, mirroring the
   * `getPersistentChallenge` 404 pattern below - a caller detects this structurally via
   * `.cause.error`, never by sniffing the message text.
   */
  private static async buildPersistentSessionConflictError(
    res: Response
  ): Promise<Error & { cause: PersistentSessionConflictInfo }> {
    const bodyText = await res.text().catch(() => '');
    let errorKind: PersistentSessionConflictInfo['error'] = 'session_replaced';
    let state = '';
    let message = 'HTTP 409: persistent session replaced';
    try {
      const body = bodyText ? JSON.parse(bodyText) : null;
      if (body?.error === 'credential_rejected' || body?.error === 'session_replaced') {
        errorKind = body.error;
      }
      if (typeof body?.state === 'string') {
        state = body.state;
      }
      if (typeof body?.error === 'string' && body.error) {
        message = `HTTP 409: ${body.error}`;
      }
    } catch {
      // Not JSON - fall through with the defaults above
    }
    const conflictError = new Error(message) as Error & { cause?: PersistentSessionConflictInfo };
    conflictError.cause = { status: 409, error: errorKind, state };
    return conflictError as Error & { cause: PersistentSessionConflictInfo };
  }

  static async providePersistentCredential(
    service: LoginKey,
    challenge: CredentialChallenge,
    credential: string,
    sessionId: string
  ): Promise<void> {
    try {
      const root = this.pageSessionRoot(service);
      const url = root ? `${root}/credential` : `${API_BASE}/system/prefill/persistent/credential`;
      const body = root ? { challenge, credential } : { service, challenge, credential, sessionId };
      // No limit here: the sign-in runs on its own clock and has a Cancel.
      const res = await fetch(
        url,
        this.getJsonFetchOptions(body, { method: 'POST', signal: null })
      );
      if (!root && res.status === 409) {
        throw await this.buildPersistentSessionConflictError(res);
      }
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('providePersistentCredential error:', error);
      throw error;
    }
  }

  static async getPersistentChallenge(
    service: LoginKey,
    sessionId: string,
    loginAttempt?: number | null
  ): Promise<PersistentChallengeResponse> {
    try {
      const root = this.pageSessionRoot(service);
      const params = root ? new URLSearchParams() : new URLSearchParams({ service, sessionId });
      if (typeof loginAttempt === 'number') params.set('loginAttempt', loginAttempt.toString());
      const query = params.toString();
      const url = root
        ? `${root}/challenge${query ? `?${query}` : ''}`
        : `${API_BASE}/system/prefill/persistent/challenge?${query}`;
      const res = await fetch(url, this.getFetchOptions());
      if (!root && res.status === 404) {
        // Handled here, not by the generic handleResponse below: ResolveRunningPersistentSession's
        // typed NotFound body has an `error` field, so handleResponse's structured-error branch
        // would throw that message with no "HTTP 404" prefix. Parse the typed body ourselves and
        // attach status+state as `.cause` so detection is structural.
        const bodyText = await res.text().catch(() => '');
        let state: PersistentSessionNotFoundState = 'notStarted';
        let message = 'HTTP 404: persistent session not found';
        try {
          const body = bodyText ? JSON.parse(bodyText) : null;
          if (body?.state === 'errored' || body?.state === 'notStarted') {
            state = body.state;
          }
          if (typeof body?.error === 'string' && body.error) {
            message = `HTTP 404: ${body.error}`;
          }
        } catch {
          // Not JSON - fall through with the defaults above
        }
        const notFoundError = new Error(message) as Error & {
          cause?: PersistentSessionNotFoundInfo;
        };
        notFoundError.cause = { status: 404, state };
        throw notFoundError;
      }
      if (!root && res.status === 409) {
        // sessionId no longer matches the active session (RC3) - never serve another session's
        // challenge. See buildPersistentSessionConflictError.
        throw await this.buildPersistentSessionConflictError(res);
      }
      return await this.handleResponse<PersistentChallengeResponse>(res);
    } catch (error: unknown) {
      console.error('getPersistentChallenge error:', error);
      throw error;
    }
  }

  static async cancelPersistentLogin(
    service: LoginKey,
    sessionId: string,
    identity: PersistentLoginCancelIdentity,
    stopReason?: string
  ): Promise<void> {
    try {
      const root = this.pageSessionRoot(service);
      const url = root
        ? `${root}/cancel-login`
        : `${API_BASE}/system/prefill/persistent/cancel-login`;
      const body = root
        ? stopReason
          ? { ...identity, stopReason }
          : { ...identity }
        : stopReason
          ? { service, sessionId, ...identity, stopReason }
          : { service, sessionId, ...identity };
      const res = await fetch(url, this.getJsonFetchOptions(body, { method: 'POST' }));
      // A sessionId or loginAttempt mismatch here is an idempotent 200 no-op (it must NOT cancel a
      // replacement session's or a newer attempt's login). A 409 means the daemon did not confirm
      // the cancel, and the caller reports that.
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('cancelPersistentLogin error:', error);
      throw error;
    }
  }

  static async logoutPersistentPrefillContainer(
    service: PersistentPrefillServiceId,
    sessionId: string
  ): Promise<PersistentLogoutResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/logout`,
        this.getJsonFetchOptions(
          { service, sessionId },
          { method: 'POST', signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<PersistentLogoutResponse>(res);
    } catch (error: unknown) {
      console.error('logoutPersistentPrefillContainer error:', error);
      throw error;
    }
  }

  /**
   * Wipes stored logins for every persistent-container service in one call (logs out any running
   * container and removes the saved credentials of stopped ones). The exact per-service result
   * shape is intentionally left as `unknown` here - callers must normalize it defensively rather
   * than assume specific fields, since it comes from a separately-shipped backend endpoint.
   */
  static async clearPersistentLogins(): Promise<unknown> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/clear-logins`,
        this.getFetchOptions({
          method: 'POST',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
        })
      );
      return await this.handleResponse<unknown>(res);
    } catch (error: unknown) {
      console.error('clearPersistentLogins error:', error);
      throw error;
    }
  }

  static async startPersistentPrefillContainer(
    service: PersistentPrefillServiceId
  ): Promise<DaemonSessionDto> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/start`,
        this.getJsonFetchOptions(
          { service },
          { method: 'POST', signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS) }
        )
      );
      return await this.handleResponse<DaemonSessionDto>(res);
    } catch (error: unknown) {
      console.error('startPersistentPrefillContainer error:', error);
      throw error;
    }
  }

  static async cancelPersistentPrefill(
    service: PersistentPrefillServiceId,
    sessionId: string,
    runId?: string | null
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/cancel-prefill`,
        this.getJsonFetchOptions({ service, sessionId, runId }, { method: 'POST' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('cancelPersistentPrefill error:', error);
      throw error;
    }
  }

  static async endReconnectingPersistentRun(
    service: PersistentPrefillServiceId,
    sessionId: string,
    runId: string
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/end-reconnecting-run`,
        this.getJsonFetchOptions({ service, sessionId, runId }, { method: 'POST' })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('endReconnectingPersistentRun error:', error);
      throw error;
    }
  }

  static async stopPersistentPrefillContainer(sessionId: string): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/stop`,
        this.getJsonFetchOptions(
          { sessionId },
          { method: 'POST', signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS) }
        )
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('stopPersistentPrefillContainer error:', error);
      throw error;
    }
  }

  static async getPersistentPrefillValidity(
    signal?: AbortSignal
  ): Promise<PersistentPrefillValiditySettings> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/validity`,
        this.getFetchOptions({ signal })
      );
      return await this.handleResponse<PersistentPrefillValiditySettings>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getPersistentPrefillValidity error:', error);
      }
      throw error;
    }
  }

  static async updatePersistentPrefillValidity(
    settings: PersistentPrefillValiditySettings
  ): Promise<void> {
    try {
      const res = await fetch(
        `${API_BASE}/system/prefill/persistent/validity`,
        this.getJsonFetchOptions(settings, {
          method: 'PUT',
          signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
        })
      );
      await this.handleResponse<void>(res);
    } catch (error: unknown) {
      console.error('updatePersistentPrefillValidity error:', error);
      throw error;
    }
  }

  static async getMetricsSecurity(signal?: AbortSignal): Promise<MetricsSecurityResponse> {
    try {
      const res = await fetch(`${API_BASE}/metrics/security`, this.getFetchOptions({ signal }));
      return await this.handleResponse<MetricsSecurityResponse>(res);
    } catch (error: unknown) {
      if (isAbortError(error)) {
        // Silently ignore abort errors
      } else {
        console.error('getMetricsSecurity error:', error);
      }
      throw error;
    }
  }

  static async setMetricsSecurity(enabled: boolean | null): Promise<MetricsSecurityResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/metrics/security`,
        this.getJsonFetchOptions({ enabled }, { method: 'POST' })
      );
      return await this.handleResponse<MetricsSecurityResponse>(res);
    } catch (error: unknown) {
      console.error('setMetricsSecurity error:', error);
      throw error;
    }
  }

  static async runAllSchedules(): Promise<TriggerAllResponse> {
    try {
      const res = await fetch(
        `${API_BASE}/system/schedules/run-all`,
        this.getFetchOptions({ method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
      );
      return await this.handleResponse<TriggerAllResponse>(res);
    } catch (error: unknown) {
      console.error('runAllSchedules error:', error);
      throw error;
    }
  }

  // Status Check (Management > Status Check DNS diagnostics)
  // A failed Run waits for this read before it says so, so it ends by itself when the caller brings no signal.
  static async getStatusCheck(
    signal: AbortSignal = AbortSignal.timeout(SAVE_TIMEOUT_MS)
  ): Promise<StatusCheckStatusResponse> {
    const response = await fetch(`${API_BASE}/status-check`, this.getFetchOptions({ signal }));
    return this.handleResponse<StatusCheckStatusResponse>(response);
  }

  static async runStatusCheck(): Promise<StatusCheckRunResponse> {
    const response = await fetch(
      `${API_BASE}/status-check/run`,
      this.getFetchOptions({ method: 'POST' })
    );
    return this.handleResponse<StatusCheckRunResponse>(response);
  }

  static async testStatusCheckDomain(domain: string): Promise<StatusCheckTestDomainResponse> {
    const response = await fetch(
      `${API_BASE}/status-check/test-domain`,
      this.getJsonFetchOptions({ domain }, { method: 'POST', allowedInMockMode: true })
    );
    return this.handleResponse<StatusCheckTestDomainResponse>(response);
  }

  static async refreshCacheDomains(): Promise<StatusCheckRefreshDomainsResponse> {
    const response = await fetch(
      `${API_BASE}/status-check/refresh-domains`,
      this.getFetchOptions({
        method: 'POST',
        signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
      })
    );
    return this.handleResponse<StatusCheckRefreshDomainsResponse>(response);
  }

  static async getCacheDomains(signal?: AbortSignal): Promise<StatusCheckDomainsResponse> {
    const response = await fetch(
      `${API_BASE}/status-check/domains`,
      this.getFetchOptions({ signal })
    );
    return this.handleResponse<StatusCheckDomainsResponse>(response);
  }

  static async setStatusCheckResolverMode(
    mode: StatusCheckResolverMode
  ): Promise<StatusCheckResolverModeResponse> {
    const response = await fetch(
      `${API_BASE}/status-check/resolver-mode`,
      this.getJsonFetchOptions({ mode }, { method: 'POST' })
    );
    return this.handleResponse<StatusCheckResolverModeResponse>(response);
  }

  // Client hostnames (reverse DNS names shown in place of client addresses)
  static async getClientHostnames(signal?: AbortSignal): Promise<ClientHostnamesResponse> {
    const response = await fetch(`${API_BASE}/clients/hostnames`, this.getFetchOptions({ signal }));
    return this.handleResponse<ClientHostnamesResponse>(response);
  }

  static async setClientHostnameLookup(enabled: boolean): Promise<ClientHostnameLookupResponse> {
    const response = await fetch(
      `${API_BASE}/clients/hostnames/enabled`,
      this.getJsonFetchOptions({ enabled }, { method: 'POST' })
    );
    return this.handleResponse<ClientHostnameLookupResponse>(response);
  }

  /**
   * Names the DNS server the lookup asks first, or clears it with an empty string. For the networks
   * where the app cannot work out which server holds the reverse records on its own.
   */
  static async setClientHostnameSettings(
    settings: ClientHostnameSettings
  ): Promise<ClientHostnameSettings> {
    const response = await fetch(
      `${API_BASE}/clients/hostnames/settings`,
      this.getJsonFetchOptions(settings, { method: 'POST' })
    );
    return this.handleResponse<ClientHostnameSettings>(response);
  }

  /**
   * The addresses the network publishes for a name. The other direction from getClientHostnames,
   * and unaffected by that lookup's global toggle: this one runs only when someone asks for it.
   */
  static async resolveClientAddresses(
    hostname: string,
    signal?: AbortSignal
  ): Promise<ResolveClientAddressResponse> {
    const response = await fetch(
      `${API_BASE}/clients/hostnames/resolve`,
      this.getJsonFetchOptions({ hostname }, { method: 'POST', signal, allowedInMockMode: true })
    );
    return this.handleResponse<ResolveClientAddressResponse>(response);
  }
}

// Prefill admin types
export interface PrefillSessionDto {
  id: number;
  sessionId: string;
  containerId?: string;
  containerName?: string;
  accountUsername?: string;
  status: PrefillSessionStatus;
  isAuthenticated: boolean;
  createdAtUtc: string;
  endedAtUtc?: string;
  expiresAtUtc: string;
  terminationReason?: string;
  terminatedBy?: string;
  isLive: boolean;
  platform?: string;
  username?: string;
  isPersistent?: boolean;
}

export interface DnsTestResult {
  domain: string;
  resolvedIps?: string[];
  isPrivateIp: boolean;
  success: boolean;
  error?: string;
}

// Status Check (Management > Status Check) - mirrors the backend StatusCheckResponses contract
export interface StatusCheckDomainResult {
  /** Hostname actually queried (wildcard entries probe a literal "status-check" label). */
  domain: string;
  /** Raw cache-domains list entry (display this, e.g. "*.cdn.blizzard.com"). */
  originalEntry: string;
  service: string;
  /** v1.4 semantics: resolved = heartbeat-verified live OR matches expectedIps; mismatched =
   *  public answer with no heartbeat/match; unverified = private answer with no heartbeat/match.
   *  blocked (v1.5) = every answer is a deliberate blackhole (0.0.0.0/::) - benign, never a failure. */
  status: 'resolved' | 'mismatched' | 'unresolved' | 'unverified' | 'blocked';
  resolvedIps: string[];
  expectedIps: string[];
  /** True when a resolved IP answered /lancache-heartbeat during this sweep (v1.4). */
  heartbeatVerified: boolean;
  /** X-LanCache-Processed-By hostname of the verifying IP; null when not heartbeat-verified. */
  servedBy: string | null;
  error: string | null;
  latencyMs: number | null;
  /** Public-edge HTTP/HTTPS probe of this hostname (v1.5), present on swept and ad hoc tested
   *  domains. Null/absent on pre-v1.5 snapshots and when the probe crashed unexpectedly. */
  edgeProbe?: StatusCheckHostProtocolProbeResult | null;
  /** When the commit that added this failing name to the domain list was made, set only when it
   *  is newer than every name the DNS server sends to the cache. Absent when no date is proven. */
  addedToListAtUtc?: string | null;
}

export interface StatusCheckServiceResult {
  service: string;
  description: string;
  /** "disabled" = DISABLE_<SERVICE>=true in lancache-dns; skipped by the sweep (domains: []).
   *  "unverified" = resolving, but no expected cache IP was known to verify against (v1.3). */
  status: 'resolved' | 'partial' | 'unresolved' | 'disabled' | 'unverified';
  resolvedCount: number;
  totalCount: number;
  domains: StatusCheckDomainResult[];
}

export interface StatusCheckHeartbeatResult {
  reachable: boolean;
  servedBy: string | null;
  cacheIp: string | null;
  error: string | null;
}

export interface StatusCheckSummary {
  totalServices: number;
  resolvedServices: number;
  partialServices: number;
  unresolvedServices: number;
  /** Services intentionally not cached (DISABLE_* in lancache-dns) - excluded from verdict math. */
  disabledServices: number;
  /** Services resolving with no expected cache IP to verify against (v1.3) - excluded from verdict math. */
  unverifiedServices: number;
  totalDomains: number;
  resolvedDomains: number;
  /** Domains resolving with no expected cache IP to verify against (v1.3). */
  unverifiedDomains: number;
}

/** One cache node behind the resolved fleet, identified by its X-LanCache-Processed-By hostname,
 *  with every verified IP that answered as it. */
export interface StatusCheckCacheNodeInfo {
  servedBy: string;
  ips: string[];
}

export type StatusCheckContentAvailability =
  | 'available'
  | 'logMissing'
  | 'unreadable'
  | 'noSamples';

export type StatusCheckProtocolStatus =
  | 'notRun'
  | 'bothUsable'
  | 'httpUsable'
  | 'httpsOnlyCandidate'
  | 'inconclusive';

export type StatusCheckProtocolOutcome =
  | 'content'
  | 'redirectToHttps'
  | 'otherRedirect'
  | 'denied'
  | 'notFoundOrStale'
  | 'rangeRejected'
  | 'serverError'
  | 'tlsCertificateFailure'
  | 'connectFailure'
  | 'timeout'
  | 'invalidResponse';

export interface StatusCheckCacheTraversalEvidence {
  outcome: 'hit' | 'miss';
  statusCode: number;
  bytes: number;
}

export interface StatusCheckProtocolProbeResult {
  outcome: StatusCheckProtocolOutcome;
  statusCode: number | null;
  redirectScheme: string | null;
}

export interface StatusCheckContentPathEdgeResult {
  address: string;
  addressFamily: 'ipv4' | 'ipv6';
  http: StatusCheckProtocolProbeResult;
  https: StatusCheckProtocolProbeResult;
}

export interface StatusCheckContentPathResult {
  service: string;
  host: string;
  pathDisplay: string;
  sampleObservedAtUtc: string | null;
  cacheEvidence: StatusCheckCacheTraversalEvidence | null;
  protocolStatus: StatusCheckProtocolStatus;
  /** Bounded enum-like backend value. The UI maps known values and never prints this raw. */
  protocolReason: string | null;
  consensusEdges: number;
  totalPublicEdges: number;
  edges: StatusCheckContentPathEdgeResult[];
}

export interface StatusCheckContentReport {
  availability: StatusCheckContentAvailability;
  checkedAtUtc: string | null;
  scanTruncated: boolean;
  scannedBytes: number;
  paths: StatusCheckContentPathResult[];
}

export interface StatusCheckResult {
  startedAtUtc: string;
  completedAtUtc: string;
  resolverSource: 'configured' | 'detected' | 'system';
  dnsServer: string | null;
  expectedCacheIps: string[];
  /** Where the expected cache IP(s) came from (contract amendment v1.1/v1.2); "none" means no
   *  source could determine one (expectedCacheIps is empty in that case). */
  expectedIpSource: 'config' | 'dns' | 'dockerInspect' | 'envFile' | 'detected' | 'none';
  heartbeat: StatusCheckHeartbeatResult;
  services: StatusCheckServiceResult[];
  summary: StatusCheckSummary;
  /** Mean latencyMs across every domain result with a non-null latency, regardless of status;
   *  null when nothing in the sweep measured one. */
  avgLatencyMs: number | null;
  /** Verified cache IPs grouped by the hostname that answered their heartbeat; empty when nothing
   *  heartbeat-verified during this sweep. */
  cacheNodes: StatusCheckCacheNodeInfo[];
  /** Optional for stale browser snapshots created before content-path checks were introduced. */
  contentReport?: StatusCheckContentReport | null;
}

export interface StatusCheckDomainsSource {
  repoUrl: string;
  branch: string;
  envFilePath: string | null;
  /** Where CACHE_DOMAINS_REPO/BRANCH/NOFETCH were read from (contract amendment v1.2). */
  envSource: 'dockerInspect' | 'envFile' | 'defaults';
  noFetch: boolean;
  fetchedAtUtc: string | null;
  fromCache: boolean;
  /** Set when the last fetch attempt failed or NOFETCH blocked a fetch with no disk copy. */
  error: string | null;
  /** i18n key for {@link error}, so the browser draws the reason in the reader's language. */
  stageKey?: string | null;
  /** Substitution values for {@link stageKey}. */
  context?: Record<string, string | number | boolean | null> | null;
}

/** Forces which DNS-resolution strategy the next sweep uses. "auto" probes every
 *  strategy and heartbeat-verifies; "bridge" queries the lancache-dns container's
 *  bridge IP; "host" queries the host DNS via the docker bridge gateway / localhost. */
export type StatusCheckResolverMode = 'auto' | 'bridge' | 'host';

export interface StatusCheckStatusResponse {
  lastResult: StatusCheckResult | null;
  domainsSource: StatusCheckDomainsSource | null;
  isRunning: boolean;
  operationId: string | null;
  resolverMode: StatusCheckResolverMode;
}

interface StatusCheckRunResponse {
  operationId: string;
}

interface StatusCheckResolverModeResponse {
  resolverMode: StatusCheckResolverMode;
}

/** Why the hostname map came back empty or partial. 'none' means there is nothing to explain
 *  (names were found, or the lookup is off); the other members each describe a specific reason
 *  no name could be found and are shown to the user instead of a silent empty result. */
export type ClientHostnamesReason =
  | 'none'
  | 'noClients'
  | 'noResolver'
  | 'noRecords'
  | 'resolverTimeout'
  | 'someUnnamed'
  | 'stillLooking'
  | 'tooManyClients';

/** Reverse-DNS names for the client addresses currently known to the server. An address missing
 *  from the map has no name; the lookup is a global admin setting and is off by default. */
export interface ClientHostnamesResponse {
  enabled: boolean;
  hostnames: Record<string, string>;
  reason: ClientHostnamesReason;
  /** Which servers the lookup may ask, and whether guests are shown the answers. */
  settings?: ClientHostnameSettings;
}

interface ClientHostnameLookupResponse {
  enabled: boolean;
}

/** Which DNS servers client hostname lookups may ask, and who is shown the answers. */
export interface ClientHostnameSettings {
  /** The DNS server to ask first. Empty hands the choice back to discovery. */
  resolver: string | null;
  /** Whether guest sessions are shown client machine names. */
  guestAccess: boolean;
  /** Whether the lookup may ask the router addresses of each client subnet. */
  routerLookup: boolean;
  /** Whether the lookup may ask Docker for resolvers and the Docker host. */
  dockerLookup: boolean;
}

/** Why a forward lookup found no address for the name it was given. Narrower than
 *  ClientHostnamesReason because one name is asked about at a time: there is no partial batch,
 *  no cap, and nothing still running after the answer. */
export type ClientAddressLookupReason = 'none' | 'noRecords' | 'noResolver' | 'resolverTimeout';

/** Every address the network publishes for one name, and why the list is empty when it is. The
 *  name comes back as it was asked about, so a reply can be matched to the request that made it. */
interface ResolveClientAddressResponse {
  hostname: string;
  addresses: string[];
  reason: ClientAddressLookupReason;
}

/** Current public-edge HTTP/HTTPS behavior of one ad hoc tested hostname (v1.5), produced by
 *  the same resolve-and-probe pipeline as the sweep's content lane. */
export interface StatusCheckHostProtocolProbeResult {
  protocolStatus: StatusCheckProtocolStatus;
  /** Bounded enum-like backend value. The UI maps known values and never prints this raw. */
  protocolReason: string | null;
  consensusEdges: number;
  totalPublicEdges: number;
  edges: StatusCheckContentPathEdgeResult[];
}

export interface StatusCheckTestDomainResponse {
  /** Carries the public-edge probe in result.edgeProbe (v1.5). */
  result: StatusCheckDomainResult;
  /** Attempted against the domain's resolved IP when it resolves; null otherwise. */
  heartbeat: StatusCheckHeartbeatResult | null;
}

interface StatusCheckRefreshDomainsResponse {
  domainsSource: StatusCheckDomainsSource;
  serviceCount: number;
  domainCount: number;
}

export interface StatusCheckDomainGroup {
  name: string;
  description: string;
  domains: string[];
}

interface StatusCheckDomainsResponse {
  services: StatusCheckDomainGroup[];
  domainsSource: StatusCheckDomainsSource;
}

export interface NetworkDiagnostics {
  internetConnectivity?: boolean | null;
  internetConnectivityError?: string;
  internetConnectivityIpv4?: boolean | null;
  internetConnectivityIpv4Error?: string;
  internetConnectivityIpv6?: boolean | null;
  internetConnectivityIpv6Error?: string;
  dnsResults: DnsTestResult[];
  /** True when every configured DNS domain was tested. False when Docker stopped the sweep. */
  dnsFinished?: boolean;
  testedAt: string;
  /** True if container uses host networking - steam-prefill will detect lancache via localhost/gateway fallback */
  useHostNetworking?: boolean;
  /** LANCache server IP injected via the LANCACHE_IP env var. Null when no cache IP was determined. */
  lancacheIpInjected: string | null;
  /** How the injected IP was located: config | dockerInspect | envFile | detected | none. */
  lancacheIpSource?: string;
}

export interface DaemonSessionDto {
  runs?: PrefillRun[];
  daemonInstanceId?: string | null;
  features?: string[];
  maxConcurrentRuns?: number;
  activeRunCount?: number;
  recovering?: boolean;
  id: string;
  userId: string;
  containerName: string;
  status: DaemonSessionStatus;
  authState: DaemonAuthState;
  createdAt: string;
  expiresAt: string;
  // Client info for admin visibility
  ipAddress?: string;
  operatingSystem?: string;
  browser?: string;
  lastSeenAt: string;
  accountUsername?: string;
  // Network diagnostics results
  networkDiagnostics?: NetworkDiagnostics;
  platform?: string;
  username?: string;
  isPersistent?: boolean;
  isTemporary?: boolean;
  needsRelogin?: boolean;
  health?: DaemonSessionHealth;
  // Left out of the JSON when the Log in waits for nothing.
  loginWaitKey?: PersistentLoginWaitKey;
}

interface PrefillSessionsResponse {
  sessions: PrefillSessionDto[];
  totalCount: number;
  page: number;
  pageSize: number;
  lastPrefillCacheIp?: string | null;
  lastPrefillCacheIpSource?: string | null;
}

export interface BannedPrefillUserDto {
  id: number;
  username?: string;
  banReason?: string;
  bannedAtUtc: string;
  bannedBy?: string;
  isLifted: boolean;
  liftedAtUtc?: string;
  liftedBy?: string;
  isActive: boolean;
}

export interface PrefillHistoryEntryDto {
  runId?: string | null;
  sequence?: number;
  reason?: string | null;
  id: number;
  sessionId: string;
  appId: string;
  appName?: string;
  startedAtUtc: string;
  completedAtUtc?: string;
  bytesDownloaded: number;
  totalBytes: number;
  status: string;
  errorMessage?: string;
}

interface CachedAppDto {
  appId: string;
  appName?: string;
  depotCount: number;
  totalBytes: number;
  cachedAtUtc: string;
  cachedBy?: string;
}

interface PrefillCacheStatusDto {
  upToDateAppIds: string[];
  outdatedAppIds: string[];
  unknownAppIds: string[];
  apps?: CacheAppResponse[];
  message?: string;
}

interface PersistentPrefillOwnedGameDto {
  appId: string;
  name: string;
}

interface PersistentPrefillGamesDto {
  games: PersistentPrefillOwnedGameDto[];
  cachedAppIds: string[];
  outdatedAppIds: string[];
  unknownAppIds: string[];
  apps?: CacheAppResponse[];
  message?: string;
}

export default ApiService;
