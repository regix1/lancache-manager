// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import authService from '@services/auth.service';
import type { SaveAnswer } from '@services/preferences.service';

/**
 * How long a setting save has to answer before the request is aborted. Matches Npgsql's default
 * command timeout; later saves of the same setting wait behind it.
 */
export const SAVE_TIMEOUT_MS = 30000;

/**
 * The limit for a change the server works on before it answers: it stops containers one after
 * another, or waits for a log job to end.
 */
export const LONG_CHANGE_TIMEOUT_MS = 120000;

const newest = new Map<string, Promise<SaveAnswer>>();

/**
 * Run saves sharing `key` one after another for the life of the page. A save still waiting when
 * `authService.sessionId` changes is never sent and resolves `'failed'`. Callers must convert
 * errors into a `SaveAnswer` so `send` never rejects.
 */
export const saveInTurn = (key: string, send: () => Promise<SaveAnswer>): Promise<SaveAnswer> => {
  const askedIn = authService.sessionId;
  const before = newest.get(key);
  const save = before
    ? before.then((): SaveAnswer | Promise<SaveAnswer> =>
        authService.sessionId === askedIn ? send() : 'failed'
      )
    : send();
  newest.set(key, save);
  const leave = (): void => {
    if (newest.get(key) === save) newest.delete(key);
  };
  void save.then(leave, leave);
  return save;
};

/** The newest save of `key` that has not ended, or undefined when none is out. */
export const unfinishedSave = (key: string): Promise<SaveAnswer> | undefined => newest.get(key);
