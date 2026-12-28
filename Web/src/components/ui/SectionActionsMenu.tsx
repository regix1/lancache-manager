// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useState, type ReactNode } from 'react';
import { MoreHorizontal } from 'lucide-react';
import { Button } from './Button';
import { ActionMenu } from './ActionMenu';

interface SectionActionsMenuProps {
  /** Render-prop: receives a `close` fn each item's onClick must call after firing its action. */
  children: (close: () => void) => ReactNode;
  /** aria-label for the trigger (i18n string). */
  label: string;
  /** Menu alignment relative to the trigger. */
  align?: 'left' | 'right';
  /** Menu width utility class. */
  width?: string;
  /** Disables the whole trigger. */
  disabled?: boolean;
}

export function SectionActionsMenu({
  children,
  label,
  align = 'right',
  width = 'w-56',
  disabled
}: SectionActionsMenuProps) {
  const [open, setOpen] = useState(false);
  const close = () => setOpen(false);

  return (
    <ActionMenu
      isOpen={open}
      onClose={close}
      align={align}
      width={width}
      trigger={
        <Button
          variant="menu"
          size="sm"
          open={open}
          className="btn-icon-square"
          onClick={() => setOpen((o) => !o)}
          disabled={disabled}
          aria-label={label}
        >
          <MoreHorizontal className="w-5 h-5" />
        </Button>
      }
    >
      {children(close)}
    </ActionMenu>
  );
}
