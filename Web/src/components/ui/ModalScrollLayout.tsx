// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';

interface ModalScrollLayoutProps {
  children: React.ReactNode;
  /** The button row. It sits under the scrolling content and stays on screen. */
  actions: React.ReactNode;
  /** Extra classes for the column that holds the content and the row. */
  className?: string;
  /** Classes for the scrolling content, such as its spacing. */
  contentClassName?: string;
}

/**
 * The body of a Modal opened with `bodyFlexLayout`: the content scrolls in its own region and the
 * button row stays below it, so a short screen never pushes the buttons out of reach.
 */
export const ModalScrollLayout: React.FC<ModalScrollLayoutProps> = ({
  children,
  actions,
  className = '',
  contentClassName = ''
}) => (
  <div className={`modal-body-layout ${className}`}>
    <CustomScrollbar
      maxHeight="none"
      className="modal-body-scroll"
      contentClassName={contentClassName}
      railPlacement="outer"
      radius="none"
    >
      {children}
    </CustomScrollbar>
    {actions}
  </div>
);
