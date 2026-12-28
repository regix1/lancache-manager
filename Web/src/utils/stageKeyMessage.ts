// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import i18n from '@/i18n';

const UNRESOLVED_INTERPOLATION = /{{|}}/;
type StageInterpolation = Record<string, string | number | boolean | null>;

/** True when an i18n result still exposes an interpolation token to the UI. */
export function hasUnresolvedInterpolation(value: string): boolean {
  return UNRESOLVED_INTERPOLATION.test(value);
}

/**
 * A value may itself hold `{{` or `}}`, so a finished sentence cannot say whether a token went
 * unfilled. Translating with every string value blanked leaves a token only where the context
 * supplied no value for it. Numbers keep their value because they pick the plural form.
 */
function blankStringValues(context: StageInterpolation | undefined): StageInterpolation {
  return Object.fromEntries(
    Object.entries(context ?? {}).map(
      ([name, value]): [string, string | number | boolean | null] => [
        name,
        typeof value === 'string' ? '' : value
      ]
    )
  );
}

/**
 * The values the text of a log processing datasource failure names. Without a datasource there is
 * nothing to name, so the caller's translation falls back instead of printing a bare `{{token}}`.
 */
export function datasourceFailureValues(
  datasource: string | null | undefined
): StageInterpolation | undefined {
  if (!datasource) return undefined;
  return { datasource };
}

/**
 * Translate a recovery stage or failed run message without exposing raw text or an unresolved
 * `{{token}}`. Incomplete context or an unkeyed string returns `fallbackKey` instead.
 */
export function translateRecoveryStage(
  stageKey: string | undefined | null,
  context: StageInterpolation | undefined,
  fallbackKey: string
): string {
  const fallback = i18n.t(fallbackKey);
  if (!stageKey || !i18n.exists(stageKey, context ?? {})) return fallback;

  const translated = i18n.t(stageKey, context ?? {});
  if (!hasUnresolvedInterpolation(i18n.t(stageKey, blankStringValues(context)))) return translated;

  if (import.meta.env.DEV) {
    console.warn(`[notifications] Incomplete recovery context for stage "${stageKey}"`);
  }
  return fallback;
}

/**
 * The namespaces the API sends keys from. `signalr.` names a progress stage and `errors.` a refusal;
 * a sign-in ends on a `prefill.` key, a refusal can carry a `management.` key, and a stopped sign-in
 * a `common.` one, and each of them can become a run's message or error.
 */
const API_KEY_PREFIXES = ['signalr.', 'errors.', 'prefill.', 'management.', 'common.'];

/**
 * Translate a backend stage key, or pass through plain-text status messages.
 *
 * Failed runs use `translateRecoveryStage` so raw server text never reaches the screen. Callers
 * that need pass-through (such as a skip reason or a repair reason key) call this function.
 */
export function translateStageKeyMessage(
  stageKeyOrMessage: string | undefined | null,
  context?: StageInterpolation,
  fallbackKey?: string
): string {
  if (stageKeyOrMessage) {
    const message = stageKeyOrMessage;
    return API_KEY_PREFIXES.some((prefix: string): boolean => message.startsWith(prefix))
      ? i18n.t(message, context ?? {})
      : message;
  }

  return fallbackKey ? i18n.t(fallbackKey, context ?? {}) : '';
}
