// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface PaneSettingRowProps {
  label: React.ReactNode;
  /** A HelpPopover shown after the label. */
  help?: React.ReactNode;
  children: React.ReactNode;
}

/** One setting in a detail pane: its label directly above its controls (styles in split-view.css). */
const PaneSettingRow: React.FC<PaneSettingRowProps> = ({ label, help, children }) => (
  <div className="user-settings-field-row">
    <div className="user-settings-field-label">
      <span>{label}</span>
      {help}
    </div>
    <div className="user-settings-field-controls">{children}</div>
  </div>
);

export default PaneSettingRow;
