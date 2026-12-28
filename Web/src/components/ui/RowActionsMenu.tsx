// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { ReactNode, Ref } from 'react';
import { useTranslation } from 'react-i18next';
import { MoreHorizontal } from 'lucide-react';
import { Button } from './Button';
import { ActionMenu } from './ActionMenu';

interface RowActionsMenuProps {
  /** Render-prop: receives a `close` fn each item's onClick must call after firing its action. */
  children: (close: () => void) => ReactNode;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /**
   * Hides the trigger until the row is hovered or focused. Only ThemeCard's grid needs this - the
   * other four sites show the trigger at rest. Reveals on group-focus-within too, so a keyboard
   * user tabbing through the row can still find and activate it.
   */
  revealOnHover?: boolean;
  /** Passed to ActionMenu. Row labels such as "Terminate session" need more than the menu default. */
  width?: string;
  /** The panel's id; the trigger points `aria-controls` at it when set. */
  id?: string;
  /** Passed to ActionMenu, for rows whose menu items need their own sizing. */
  className?: string;
  /**
   * The trigger's square: `sm` (32px) for dense list rows, `md` for a line of field controls,
   * where it takes their height (40px, 44px on a phone).
   */
  size?: 'sm' | 'md';
  disabled?: boolean;
  /** Lets a list return focus to this trigger after a row action removes a neighbor. */
  triggerRef?: Ref<HTMLButtonElement>;
  /** Names the open panel. The trigger keeps its own "More actions" name. */
  'aria-label'?: string;
}

// Controlled row-level kebab menu, the per-row sibling of SectionActionsMenu (which owns its own
// open state). A row list re-renders many trigger instances, so the open row's state has to live
// with the list, not inside each trigger.
export function RowActionsMenu({
  children,
  open,
  onOpenChange,
  revealOnHover = false,
  width = 'w-56',
  id,
  className,
  size = 'sm',
  disabled,
  triggerRef,
  'aria-label': ariaLabel
}: RowActionsMenuProps) {
  const { t } = useTranslation();
  const close = () => onOpenChange(false);

  return (
    <ActionMenu
      isOpen={open}
      onClose={close}
      width={width}
      id={id}
      className={className}
      aria-label={ariaLabel}
      trigger={
        <Button
          ref={triggerRef}
          type="button"
          variant="menu"
          size="sm"
          open={open}
          className={`btn-icon-square${size === 'sm' ? ' btn-icon-square--sm' : ''} pointer-target-44${
            revealOnHover ? ' opacity-0 group-hover:opacity-100 group-focus-within:opacity-100' : ''
          }${open ? ' opacity-100' : ''}`}
          onClick={() => onOpenChange(!open)}
          disabled={disabled}
          aria-label={t('common.moreActions')}
          aria-expanded={open}
          aria-controls={id}
        >
          <MoreHorizontal className="w-4 h-4" />
        </Button>
      }
    >
      {children(close)}
    </ActionMenu>
  );
}
