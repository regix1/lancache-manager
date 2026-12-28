// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import i18n from '@/i18n';
import { ApiError } from '../services/apiError';

/**
 * Type guard to check if an error is an AbortError (a canceled/aborted request). Cancellation is a
 * distinct terminal outcome, not a failure - callers use this to skip error surfacing.
 */
export function isAbortError(error: unknown): boolean {
  return error instanceof Error && error.name === 'AbortError';
}

/**
 * True when a request's own deadline (`AbortSignal.timeout`) ended it. The browser stopped waiting,
 * not the server, so a write may still have been stored.
 */
export function isTimeoutError(error: unknown): boolean {
  return error instanceof Error && error.name === 'TimeoutError';
}

/**
 * True when the response was a 400, which is all a status code can say. It is NOT evidence that
 * the server declined rather than failed: most gated routes answer 400 for a refusal AND for a
 * fleet whose datasources disagree about their cache-key scheme, and the two are identical on the
 * wire. Softening every 400 into a notice on such a route hides the configuration failure behind
 * the refusal's wording.
 *
 * So this may only be used where the route's ONLY 400 is the decline, established by reading that
 * controller. Its one caller is the cache-size read, whose sole 400 is the download denial
 * (`CacheController.GetCacheSizeAsync`); its authorization failures are 401 and 403.
 * Use {@link getErrorMessage} to read the sentence itself.
 */
export function isRefusal(error: unknown): error is ApiError {
  return error instanceof ApiError && error.status === 400;
}

/**
 * True when a failure names no reason: an {@link ApiError} whose body has no `stageKey`,
 * `message` or `error`, or a `fetch` `TypeError` that never reached the server. Does not inspect
 * the HTTP status.
 */
export function isErrorWithoutReason(error: unknown): boolean {
  if (error instanceof ApiError) {
    const body = error.body;
    if (body?.stageKey) {
      return false;
    }
    return !(
      body &&
      ((typeof body.message === 'string' && body.message.trim()) ||
        (typeof body.error === 'string' && body.error.trim()))
    );
  }
  // fetch() rejects with a TypeError when the server cannot be reached, worded differently by each
  // browser.
  return (
    error instanceof TypeError && /failed to fetch|load failed|network ?error/i.test(error.message)
  );
}

/**
 * True when an answer without a reason cannot say what became of a change: its body could not be read,
 * a gateway answered in the server's place, or the server is upgrading its database (a 503 with a code).
 */
function isServerAnswerMissing(error: ApiError): boolean {
  return error.kind === 'parse' || error.status >= 502;
}

/**
 * True when a failed change may still have been stored: its time ran out, the connection was lost,
 * or the answer cannot say what became of it. An empty 4xx or 500 is a refusal.
 */
export function isUnansweredError(error: unknown): boolean {
  if (error instanceof ApiError) {
    return isErrorWithoutReason(error) && isServerAnswerMissing(error);
  }
  return isTimeoutError(error) || isErrorWithoutReason(error);
}

/**
 * Extract a display message from an unknown error. For a typed {@link ApiError} whose body names a
 * reason, the already-composed `.message` wins - `pickErrorMessage` built it with the one documented
 * precedence (`message + details + suggestion` -> `message` -> `error`), so returning it preserves
 * the richer details/suggestion text. Unknown failures use the Error message or String coercion,
 * with empty text classified here as an unknown error.
 *
 * When the body names the refusal with a `stageKey`, that key is what the reader sees, in their own
 * language. A key this build's locale has no words for shows as its key path;
 * test-server-stage-keys.mjs keeps every key the API sends in both locales.
 *
 * A failure that names no reason (an empty proxy 502, an HTML gateway page, a bare 401, a fetch
 * that never reached the server, a timeout) maps to one translated sentence per class, so boxes,
 * banners and popups all say the same thing for it instead of "HTTP 502: Bad Gateway" or
 * "Failed to fetch".
 */
export function getErrorMessage(error: unknown): string {
  if (error instanceof ApiError) {
    if (!isErrorWithoutReason(error)) {
      if (error.body?.stageKey) {
        return i18n.t(error.body.stageKey, error.body.context);
      }
      // A body that names a reason is the server's own sentence, already composed by pickErrorMessage.
      return error.message;
    }
    // No reason in the body: an empty proxy 502, an HTML gateway page, a bare 401 challenge or a
    // framework ProblemDetails. The status is all that is known, so it maps to one sentence per class.
    if (isServerAnswerMissing(error)) {
      return i18n.t('common.errors.serverUnreachable');
    }
    if (error.status === 401 || error.status === 403) {
      return i18n.t('common.errors.notAuthorized');
    }
    return i18n.t('common.errors.requestFailed');
  }
  if (isTimeoutError(error)) {
    return i18n.t('errors.http.timeout');
  }
  if (isErrorWithoutReason(error)) {
    return i18n.t('common.errors.serverUnreachable');
  }
  const message = error instanceof Error ? error.message : String(error);
  if (!message.trim()) {
    return i18n.t('common.unknownError');
  }
  return message;
}

/**
 * {@link getErrorMessage} for a request that changes something. One that got no answer may still go
 * through on the server, so its text says that instead of "timed out" or "could not reach".
 */
export function getChangeErrorMessage(error: unknown): string {
  return isUnansweredError(error) ? i18n.t('common.errors.changeNoAnswer') : getErrorMessage(error);
}

/**
 * What the dialog that asked for a change shows when it failed. A change that got no answer may
 * still go through, so its text stands without a `title` that says it failed.
 */
export function changeFailure(title: string, error: unknown): { title?: string; text: string } {
  return {
    title: isUnansweredError(error) ? undefined : title,
    text: getChangeErrorMessage(error)
  };
}
