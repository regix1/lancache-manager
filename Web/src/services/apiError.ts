// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { APP_EVENTS } from '@utils/constants';
import i18n from '@/i18n';
/**
 * The frontend error taxonomy and single typed API error.
 *
 * This module owns shared API error classification and translates canonical typed conflicts at
 * the HTTP boundary without importing the higher-level error renderer back into the API layer.
 */

/**
 * Closed taxonomy classifying an API failure by the boundary that produced it. Callers branch on
 * this structurally (`error instanceof ApiError && error.kind === 'conflict'`) instead of sniffing
 * the message string. Not exported: comparisons against the string literals need no named type.
 */
type ApiErrorKind = 'auth' | 'forbidden' | 'conflict' | 'http' | 'parse' | 'network';

/**
 * The backend error body shape parsed by the API layer. Mirrors the C# `ErrorResponse`
 * (`{ error, details }`) plus the richer structured error (`{ message, details, suggestion }`) and
 * the legacy `{ error }` field. Every field is optional because different endpoints and the global
 * exception middleware each emit a different subset.
 */
export interface ApiErrorData {
  code?: string;
  message?: string;
  error?: string;
  details?: string;
  suggestion?: string;
  /**
   * i18n key naming the reason the request was refused, sent beside the English sentence by the
   * global exception middleware and by the routes that answer a refusal directly. `getErrorMessage`
   * renders it, so the reader gets the refusal in their own language.
   */
  stageKey?: string;
  /** Substitution values for the {@link stageKey} template. */
  context?: Record<string, unknown>;
}

/**
 * Structured payload the backend returns for an HTTP 409 Conflict (matches C#
 * `OperationConflictResponse`, camelCase). A conflict is NOT a hard failure - the queue returns
 * 202/409 by design - so its full body is preserved on `ApiError.cause` for i18n stageKey lookup.
 */
export interface OperationConflictBody {
  code: string;
  stageKey: string;
  error?: string;
  activeOperationId?: string | null;
  activeOperationType?: string | null;
  activeOperationScope?: string | null;
  context?: Record<string, unknown> | null;
}

interface ApiErrorInit {
  message: string;
  status: number;
  kind: ApiErrorKind;
  body: ApiErrorData | null;
  cause?: unknown;
}

/**
 * The ONE typed error thrown by the API layer (`ApiService.handleResponse`, `assertOk`,
 * `buildApiError`). Extends `Error` so the 123 existing `catch (error: unknown)` / `throw error`
 * call sites stay zero-touch, and adds `status` / `kind` / `body` / `cause` so callers can branch
 * structurally instead of parsing the message text.
 *
 * Cancellation is deliberately NOT an `ApiError`: a 499 / aborted request keeps
 * `name === 'AbortError'` so `isAbortError` catches it (cancellation is a distinct terminal
 * outcome, never a failure).
 */
export class ApiError extends Error {
  readonly status: number;
  readonly kind: ApiErrorKind;
  readonly body: ApiErrorData | null;
  readonly cause?: unknown;

  constructor(init: ApiErrorInit) {
    super(init.message);
    if (!init.message.trim()) {
      throw new Error('API errors require a nonempty message');
    }
    this.name = 'ApiError';
    this.status = init.status;
    this.kind = init.kind;
    this.body = init.body;
    this.cause = init.cause;
  }
}

/**
 * Apply the ONE message precedence for a parsed backend error body:
 * `message + details + suggestion` (full structured error) -> `message` -> `error` (legacy) ->
 * `HTTP {status}: {raw text or statusText}`. Every failure status funnels through this so the
 * 401/403/409 branches no longer each pick a bespoke subset.
 */
function pickErrorMessage(body: ApiErrorData | null, rawText: string, response: Response): string {
  if (body) {
    if (
      typeof body.message === 'string' &&
      body.message.trim() &&
      body.details &&
      body.suggestion
    ) {
      return `${body.message}\n\n${body.details}\n\n${body.suggestion}`;
    }
    if (typeof body.message === 'string' && body.message.trim()) {
      return body.message;
    }
    if (typeof body.error === 'string' && body.error.trim()) {
      return body.error;
    }
    if (
      body.code === 'OPERATION_CONFLICT' &&
      typeof body.stageKey === 'string' &&
      body.stageKey.trim()
    ) {
      return i18n.t(body.stageKey, body.context ?? undefined);
    }
  }
  return `HTTP ${response.status}: ${rawText || response.statusText}`;
}

/**
 * Build the single typed `ApiError` from a failed `Response`. Reads the body exactly once, applies
 * the one message precedence, classifies `kind` by status, performs the per-status side effects
 * (dispatch the auth-refresh event on 401, warn on 403) and preserves a structured 409
 * `OperationConflictBody` as `cause`.
 *
 * Callers must have already established `!response.ok` and handled 499 as cancellation first
 * (`assertOk` / `handleResponse` do this).
 */
export async function buildApiError(response: Response): Promise<ApiError> {
  const status = response.status;

  if (status === 401) {
    // Trigger an auth refresh so the app re-evaluates the session (moved verbatim from the old
    // per-status branch in handleResponse).
    window.dispatchEvent(new Event(APP_EVENTS.AUTH_STATE_CHANGED));
  } else if (status === 403) {
    console.warn('403 Forbidden: Access denied. User may lack required permissions.');
  }

  // ONE body read for every failure status.
  const rawText = await response.text().catch(() => '');
  let body: ApiErrorData | null = null;
  try {
    body = rawText ? (JSON.parse(rawText) as ApiErrorData) : null;
  } catch {
    // Non-JSON body (plain text / empty): leave `body` null; `rawText` is the message fallback.
  }

  // A structured 409 keeps its full body on `cause` for i18n stageKey lookup - the one place
  // structured conflict data survives on the thrown error.
  let cause: unknown;
  if (status === 409) {
    const conflict = body;
    if (conflict?.code === 'OPERATION_CONFLICT') {
      if (typeof conflict.stageKey !== 'string' || !conflict.stageKey.trim()) {
        return new ApiError({
          status,
          kind: 'parse',
          body: null,
          cause: conflict,
          message: i18n.t('common.errors.invalidJsonResponse')
        });
      }
      cause = conflict;
    } else if (conflict?.stageKey) {
      cause = conflict;
    }
  }

  const kind: ApiErrorKind =
    status === 401 ? 'auth' : status === 403 ? 'forbidden' : status === 409 ? 'conflict' : 'http';

  return new ApiError({
    status,
    kind,
    body,
    cause,
    message: pickErrorMessage(body, rawText, response)
  });
}

/**
 * Body-less counterpart to `ApiService.handleResponse`, for endpoints with no response body to
 * parse (void POST/PUT/PATCH/DELETE). On a failed response it throws the SAME typed error a full
 * `handleResponse` would (499 -> `AbortError`, otherwise `ApiError` via `buildApiError`); on
 * success it returns the untouched `Response`. Use it so every bypass path funnels through the one
 * throw site instead of hand-rolling `if (!res.ok) throw new Error(...)`.
 */
export async function assertOk(response: Response): Promise<Response> {
  // Cancellation stays the AbortError path, never an ApiError.
  if (response.status === 499) {
    const error = new Error('Request canceled');
    error.name = 'AbortError';
    throw error;
  }
  if (!response.ok) {
    throw await buildApiError(response);
  }
  return response;
}

/**
 * {@link assertOk} for a delete, or another request that ends something. A 404 means it is gone
 * already, for example after an earlier try whose answer was lost, so it counts as done.
 */
export async function assertOkOrGone(response: Response): Promise<void> {
  if (response.status !== 404) await assertOk(response);
}
