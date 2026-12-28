// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * A failure drawn in a `role="alert"` box, with a count that moves on every failure. A retry that
 * fails with the same text would otherwise leave React the same element with the same text, so a
 * screen reader reads nothing and focus stays where it was; keying the box on `attempt` makes each
 * failure a new alert.
 */
export interface FailureAttempt {
  text: string;
  attempt: number;
}

/**
 * The state update that shows `failure` as the next failure: its own fields, with the count moved
 * on from the failure shown before it. For a failure that is more than one text (a title key with
 * a detail, a per-field map entry).
 */
export const failedWith =
  <T extends object>(failure: T) =>
  (current: { attempt: number } | null): T & { attempt: number } => ({
    ...failure,
    attempt: (current?.attempt ?? 0) + 1
  });

/** The state update that shows `text` as the next failure. */
export const failedAttempt =
  (text: string) =>
  (current: FailureAttempt | null): FailureAttempt =>
    failedWith({ text })(current);

/** A change that failed, drawn in the dialog that asked for it: `changeFailure` with its count. */
export interface ChangeFailure extends FailureAttempt {
  title?: string;
}
