// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useId,
  useRef,
  type ReactNode
} from 'react';
import { createPortal } from 'react-dom';
import { Check } from 'lucide-react';
import { useAnchoredPanel } from '@hooks/useAnchoredPanel';
import { type AnchorRect } from '@hooks/useAnchorFollow';
import { resolveDropdownWidthToPx } from '@utils/dropdownWidth';
import { getFocusable } from '@utils/focus';
import { MENU_GUTTER_PX } from '@utils/viewportClamp';
import { CustomScrollbar } from './CustomScrollbar';

interface ActionMenuProps {
  isOpen: boolean;
  onClose: () => void;
  trigger: ReactNode;
  children: ReactNode;
  align?: 'left' | 'right';
  width?: string;
  id?: string;
  className?: string;
  'aria-label'?: string;
}

interface ActionMenuGroupProps {
  label?: string;
  children: ReactNode;
  /** Caps the group's items at this height and scrolls them under a header that stays put. */
  maxHeight?: string;
}

interface ActionMenuColumnsProps {
  children: ReactNode;
}

interface ActionMenuDividerProps {
  semantic?: boolean;
}

interface ActionMenuItemProps {
  onClick: () => void;
  icon?: ReactNode;
  children: ReactNode;
  disabled?: boolean;
  /** Marks the current pick when the items are a set of choices. */
  selected?: boolean;
}

interface ActionMenuDangerItemProps {
  onClick: () => void;
  icon?: ReactNode;
  children: ReactNode;
  disabled?: boolean;
}

const ActionMenuFocusContext = createContext<(() => void) | null>(null);

export const ActionMenu: React.FC<ActionMenuProps> = ({
  isOpen,
  onClose,
  trigger,
  children,
  align = 'right',
  width = 'w-40',
  className = '',
  id,
  'aria-label': ariaLabel
}) => {
  const triggerRef = useRef<HTMLDivElement>(null);
  const dropdownRef = useRef<HTMLDivElement>(null);

  const initialWidth = useCallback(
    (anchor: AnchorRect): number =>
      Math.max(anchor.width, resolveDropdownWidthToPx(width, anchor.width)),
    [width]
  );

  const focusTrigger = useCallback((): void => {
    const trigger = triggerRef.current;
    if (!trigger) return;
    getFocusable(trigger)[0]?.focus();
  }, []);

  const { present, closing, position, anchorWidth } = useAnchoredPanel({
    open: isOpen,
    anchorRef: triggerRef,
    panelRef: dropdownRef,
    onClose,
    onEscape: focusTrigger,
    gutter: MENU_GUTTER_PX,
    align,
    initialWidth
  });

  const focusNextAfterTrigger = useCallback((): void => {
    const trigger = triggerRef.current;
    if (!trigger) return;

    const triggerButton = getFocusable(trigger)[0];
    if (!triggerButton) return;

    const pageControls = getFocusable(document.body).filter(
      (element) => !dropdownRef.current?.contains(element)
    );
    const triggerIndex = pageControls.indexOf(triggerButton);
    if (triggerIndex < 0) return;
    pageControls[triggerIndex + 1]?.focus();
  }, []);

  const handleTriggerKeyDown = (event: React.KeyboardEvent<HTMLDivElement>): void => {
    if (!isOpen || event.key !== 'Tab') return;
    if (event.shiftKey) {
      onClose();
      return;
    }

    const dropdown = dropdownRef.current;
    if (!dropdown) return;

    const firstItem = getFocusable(dropdown)[0];
    if (!firstItem) return;

    event.preventDefault();
    event.stopPropagation();
    firstItem.focus();
  };

  const handleMenuKeyDown = (event: React.KeyboardEvent<HTMLDivElement>): void => {
    if (event.key !== 'Tab') return;

    const dropdown = dropdownRef.current;
    if (!dropdown) return;

    const items = getFocusable(dropdown);
    if (items.length === 0) return;

    if (event.shiftKey && event.target === items[0]) {
      event.preventDefault();
      event.stopPropagation();
      onClose();
      focusTrigger();
      return;
    }

    if (!event.shiftKey && event.target === items[items.length - 1]) {
      event.preventDefault();
      event.stopPropagation();
      onClose();
      focusNextAfterTrigger();
    }
  };

  // Click-outside stays here: which element counts as the trigger differs panel by
  // panel, so the shared hook deliberately owns neither this nor the scroll story.
  useEffect(() => {
    if (!isOpen) return;

    const handleClickOutside = (event: MouseEvent) => {
      const target = event.target as HTMLElement;

      // Check if click is on trigger button or its children
      const isTriggerButton = target.closest('[data-action-menu-trigger="true"]');

      // Check if click is inside dropdown
      const isInsideDropdown = dropdownRef.current && dropdownRef.current.contains(target);

      // Close dropdown if click is outside both the button and dropdown
      if (!isTriggerButton && !isInsideDropdown) {
        onClose();
      }
    };

    document.addEventListener('mousedown', handleClickOutside);
    return () => document.removeEventListener('mousedown', handleClickOutside);
  }, [isOpen, onClose]);

  return (
    <div className="relative inline-flex">
      {/* Trigger button wrapper - adds data attribute */}
      <div
        ref={triggerRef}
        data-action-menu-trigger="true"
        className="inline-flex"
        onKeyDown={handleTriggerKeyDown}
      >
        {trigger}
      </div>

      {/* Dropdown Menu - rendered via portal to escape stacking context.
          Rendered while `present` (not just `isOpen`) so the exit animation plays. */}
      {present &&
        createPortal(
          <div
            ref={dropdownRef}
            id={id}
            role={ariaLabel ? 'group' : undefined}
            aria-label={ariaLabel}
            data-closing={closing ? '' : undefined}
            className={`am-dropdown absolute ${width} ${className} light-card-shadow themed-border-radius-sm shadow-xl overflow-hidden border z-[85] ${
              closing
                ? 'animate-[dropdownSlideOut_0.14s_ease-in_forwards]'
                : 'animate-[dropdownSlide_0.15s_ease-out]'
            }`}
            style={{
              top: position.top,
              left: position.left,
              // A panel narrower than its trigger sticks out past the trigger's far edge and
              // reads as misplaced, so the trigger's measured width is the panel's floor, the
              // same way EnhancedDropdown sizes its own listbox.
              minWidth: anchorWidth,
              pointerEvents: closing ? 'none' : undefined
            }}
            onKeyDown={handleMenuKeyDown}
          >
            <ActionMenuFocusContext.Provider value={focusTrigger}>
              {children}
            </ActionMenuFocusContext.Provider>
          </div>,
          document.body
        )}
    </div>
  );
};

export const ActionMenuGroup: React.FC<ActionMenuGroupProps> = ({ label, children, maxHeight }) => {
  const labelId = useId();
  return (
    <div className="action-menu-group" role="group" aria-labelledby={label ? labelId : undefined}>
      {label && (
        <div id={labelId} className="action-menu-group__label">
          {label}
        </div>
      )}
      {maxHeight ? (
        <CustomScrollbar maxHeight={maxHeight} variant="float" radius="none">
          {children}
        </CustomScrollbar>
      ) : (
        children
      )}
    </div>
  );
};

/** Lays the groups inside it side by side, each in its own column. */
export const ActionMenuColumns: React.FC<ActionMenuColumnsProps> = ({ children }) => {
  return <div className="action-menu-columns">{children}</div>;
};

export const ActionMenuItem: React.FC<ActionMenuItemProps> = ({
  onClick,
  icon,
  children,
  disabled = false,
  selected
}) => {
  const focusTrigger = useContext(ActionMenuFocusContext);
  // The chosen item wears the same selected tint and trailing check as a dropdown's chosen option.
  return (
    <button
      type="button"
      onClick={() => {
        focusTrigger?.();
        onClick();
      }}
      disabled={disabled}
      aria-pressed={selected}
      className={`w-full px-3 py-2 text-left text-sm [&>svg]:flex-shrink-0 ${selected ? 'ed-option-selected text-[var(--theme-selected-text)]' : ''} flex items-center gap-2 transition-colors duration-150 disabled:opacity-50 disabled:cursor-not-allowed`}
    >
      {icon}
      <span className="min-w-0 truncate">{children}</span>
      {selected && <Check className="w-4 h-4 ml-auto flex-shrink-0" aria-hidden="true" />}
    </button>
  );
};

export const ActionMenuDivider: React.FC<ActionMenuDividerProps> = ({ semantic = false }) => {
  return (
    <div
      className="border-t border-themed-primary my-1"
      role={semantic ? 'separator' : undefined}
      aria-orientation={semantic ? 'horizontal' : undefined}
    />
  );
};

export const ActionMenuDangerItem: React.FC<ActionMenuDangerItemProps> = ({
  onClick,
  icon,
  children,
  disabled = false
}) => {
  const focusTrigger = useContext(ActionMenuFocusContext);
  return (
    <button
      type="button"
      onClick={() => {
        focusTrigger?.();
        onClick();
      }}
      disabled={disabled}
      className="w-full px-3 py-2 text-left text-sm [&>svg]:flex-shrink-0 flex items-center gap-2 transition-colors duration-150 text-themed-error bg-transparent hover:bg-[var(--theme-error-bg)] disabled:opacity-50 disabled:cursor-not-allowed"
    >
      {icon}
      <span className="min-w-0 truncate">{children}</span>
    </button>
  );
};
