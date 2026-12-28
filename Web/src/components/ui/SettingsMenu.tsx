// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useState, type ReactNode } from 'react';
import { Settings } from 'lucide-react';
import { Button } from './Button';
import { ActionMenu } from './ActionMenu';
import { Tooltip } from './Tooltip';

interface SettingsMenuProps {
  /** Render-prop: receives a `close` fn each item's onClick must call after firing its action. */
  children: (close: () => void) => ReactNode;
  /** Names the gear button, its tooltip and the menu (i18n string). */
  label: string;
  /** Panel width as a Tailwind width class; a menu with side-by-side sections passes a wider one. */
  width?: string;
}

/**
 * A card's one settings button: a gear at control height that opens a menu holding the card's
 * view choices and actions, so no second row of buttons sits beside or under its controls.
 */
export function SettingsMenu({ children, label, width = 'w-56' }: SettingsMenuProps) {
  const [open, setOpen] = useState(false);
  // ActionMenu lists onClose in its effects, so a new function each render would re-bind them.
  const close = useCallback(() => setOpen(false), []);

  return (
    <ActionMenu
      isOpen={open}
      onClose={close}
      align="right"
      width={width}
      className="settings-menu"
      aria-label={label}
      trigger={
        <Tooltip content={label}>
          <Button
            variant="menu"
            size="md"
            open={open}
            onClick={() => setOpen((wasOpen) => !wasOpen)}
            aria-label={label}
            aria-expanded={open}
            className="btn-icon-square flex-shrink-0"
          >
            <Settings className="w-4 h-4" />
          </Button>
        </Tooltip>
      }
    >
      {children(close)}
    </ActionMenu>
  );
}
