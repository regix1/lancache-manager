// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface PaneHeaderProps {
  title: React.ReactNode;
  /** The first line reads as the summary, the rest as muted detail. Empty renders no line block. */
  lines: React.ReactNode[];
  actions?: React.ReactNode;
}

/** The band at the top of a detail pane: the picked item's name, its lines, its actions. */
const PaneHeader: React.FC<PaneHeaderProps> = ({ title, lines, actions }) => (
  <header className="pane-head">
    <div className="pane-head__text">
      <h2 className="pane-head__title">{title}</h2>
      {lines.map((line: React.ReactNode, index: number) => (
        <p
          // The lines are fixed positions in one header, never reordered, so the index is their identity.
          key={index}
          className={index === 0 ? 'pane-head__line' : 'pane-head__line text-themed-muted'}
        >
          {line}
        </p>
      ))}
    </div>
    {actions !== undefined && <div className="mgmt-row__actions">{actions}</div>}
  </header>
);

export default PaneHeader;
