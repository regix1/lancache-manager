// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import PaneSkeleton from '@components/common/PaneSkeleton';

interface HeldPaneProps {
  /** Whether a read the pane draws from is still out. */
  waiting: boolean;
  /** How many lines the pane's header shows under its title. */
  lines: number;
  children: React.ReactNode;
}

/**
 * A detail pane that is mounted before its reads end: until then it stands invisible and gives the
 * page its loaded height, and the loading picture lies over its top. Only its look changes when the
 * reads end, so it is never mounted a second time. The box around it is `relative`.
 */
const HeldPane: React.FC<HeldPaneProps> = ({ waiting, lines, children }) => (
  <>
    {waiting && (
      <div className="absolute inset-x-0 top-0">
        <PaneSkeleton lines={lines} />
      </div>
    )}
    <div className={`session-pane${waiting ? ' invisible' : ''}`} aria-hidden={waiting}>
      {children}
    </div>
  </>
);

export default HeldPane;
