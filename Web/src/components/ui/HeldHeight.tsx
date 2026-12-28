// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface HeldHeightProps {
  /**
   * What sets the height and is not shown: the place's loading rows, or its loaded form or panel,
   * whose real text wraps as it will once the read answers.
   */
  loading: React.ReactNode;
  /** What stands there instead: a loading picture, the failure or the empty text. */
  children: React.ReactNode;
}

/**
 * Gives a loading picture, an error or an empty text the room of the content it replaces, so a card
 * keeps its height before a read answers, when it fails and when it finds nothing. Both share one
 * grid cell, which is as high as the taller one.
 */
export const HeldHeight: React.FC<HeldHeightProps> = ({ loading, children }) => (
  <div className="grid grid-cols-1 flex-1">
    <div className="col-start-1 row-start-1 min-w-0 invisible" aria-hidden="true">
      {loading}
    </div>
    <div className="col-start-1 row-start-1 min-w-0 flex flex-col justify-center">{children}</div>
  </div>
);
