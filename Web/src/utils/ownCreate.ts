// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/** A create that got no answer: what it sent, and the ids that were listed before it was sent. */
export interface UnansweredCreate<TSent, TId> {
  sent: TSent;
  knownIds: Set<TId>;
}

/**
 * The listed record that one of `creates` stored: it was not there before that create, and `holds`
 * says it has the values the create sent. Undefined when the list holds none.
 */
export const ownCreateIn = <TStored extends { id: TId }, TSent, TId>(
  listed: TStored[],
  creates: UnansweredCreate<TSent, TId>[],
  holds: (stored: TStored, sent: TSent) => boolean
): TStored | undefined =>
  listed.find((one) =>
    creates.some(({ sent, knownIds }) => !knownIds.has(one.id) && holds(one, sent))
  );
