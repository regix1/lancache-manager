// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface PaneSectionProps {
  title: string;
  /** A HelpPopover shown after the title. */
  help?: React.ReactNode;
  children: React.ReactNode;
}

/** One titled group in a detail pane body. */
const PaneSection: React.FC<PaneSectionProps> = ({ title, help, children }) => (
  <section className="user-settings-group">
    <h3 className="pane-section__title">
      {title}
      {help}
    </h3>
    {children}
  </section>
);

export default PaneSection;
