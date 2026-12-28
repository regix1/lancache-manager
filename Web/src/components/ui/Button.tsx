// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { useOptionalDirectoryPermissionsContext } from '@contexts/useDirectoryPermissionsContext';

interface ButtonProps extends React.ButtonHTMLAttributes<HTMLButtonElement> {
  variant?: 'filled' | 'subtle' | 'default' | 'transparent' | 'accordion' | 'menu';
  /**
   * Adds `.is-open`. Accordion uses the accent wash; menu uses the primary
   * tint (⋯ and gear triggers). Other variants only get the class.
   */
  open?: boolean;
  /**
   * The job the button does. `run`, `stop`, `destructive`, `primary` and `secondary` say what the
   * button is for and let the theme decide its color; the palette names below say the color
   * outright and are being migrated away from, one directory at a time. Each job name resolves to
   * the class its palette name already produced, so the two spellings render identically.
   */
  color?:
    | 'run'
    | 'stop'
    | 'destructive'
    | 'primary'
    | 'secondary'
    | 'blue'
    | 'green'
    | 'red'
    | 'yellow'
    | 'purple'
    | 'gray'
    | 'orange'
    | 'default';
  size?: 'xs' | 'sm' | 'md' | 'lg';
  loading?: boolean;
  /** Explicit permission-check state (overrides awaitPermissions). */
  checkingPermissions?: boolean;
  /** Read checkingPermissions from DirectoryPermissionsProvider and gate this button. */
  awaitPermissions?: boolean;
  leftSection?: React.ReactNode;
  rightSection?: React.ReactNode;
  fullWidth?: boolean;
}

export const Button = React.forwardRef<HTMLButtonElement, ButtonProps>(function Button(
  {
    children,
    variant = 'default',
    color = 'blue',
    size = 'md',
    open = false,
    loading = false,
    checkingPermissions,
    awaitPermissions = false,
    leftSection,
    rightSection,
    fullWidth = false,
    className = '',
    disabled,
    onClick,
    'aria-disabled': ariaDisabled,
    ...props
  },
  ref
) {
  const getVariantClasses = () => {
    if (variant === 'filled') {
      const colors = {
        run: 'action-process',
        stop: 'action-stop',
        destructive: 'action-delete',
        primary: 'themed-button-primary',
        secondary: 'btn-field-surface text-themed-primary',
        blue: 'themed-button-primary',
        green: 'action-process',
        red: 'action-delete',
        yellow: 'action-reset',
        purple: 'themed-button-primary',
        gray: 'btn-field-surface text-themed-primary',
        orange: 'action-reset',
        default: 'btn-field-surface text-themed-primary'
      };
      return colors[color];
    }
    if (variant === 'subtle') {
      // Muted solid (no transparent look) — the same field surface for every color.
      return 'btn-field-surface text-themed-primary';
    }
    if (variant === 'transparent') {
      return '';
    }
    if (variant === 'accordion') {
      return open
        ? 'bg-themed-accent-subtle text-themed-accent'
        : 'bg-transparent hover:bg-themed-tertiary text-themed-muted';
    }
    // Everything left over — the plain default variant and the menu triggers — wears the
    // shared field surface with primary text. Primary text at rest matters for a menu
    // trigger: the secondary tone is what a disabled control fades toward, so a live
    // trigger wearing it read as switched off. A menu trigger's open wash and its open
    // text color come from its own rules in buttons.css, which outrank this one class.
    return 'btn-field-surface text-themed-primary';
  };

  // min-height per size = the text-button height, so an icon-only button (a shorter glyph)
  // still matches a text button of the same size in a control cluster instead of rendering
  // a few px shorter.
  const sizes = {
    xs: 'min-h-6 px-2 py-1 text-xs',
    sm: 'min-h-8 px-3 py-1.5 text-sm',
    md: 'min-h-10 px-4 py-2',
    lg: 'min-h-[3.25rem] px-6 py-3 text-lg'
  };

  const permissionsContext = useOptionalDirectoryPermissionsContext();
  const resolvedCheckingPermissions =
    checkingPermissions ??
    (awaitPermissions ? (permissionsContext?.checkingPermissions ?? false) : false);

  const showLoading = loading || resolvedCheckingPermissions;
  // A busy button stays enabled, because a browser moves focus off a button that turns disabled:
  // it is marked aria-disabled and ignores its clicks, so a keyboard user keeps their place. A
  // caller whose busy state is drawn elsewhere in the dialog marks the button aria-disabled itself.
  const refused = loading || ariaDisabled === true || ariaDisabled === 'true';

  // A busy button keeps its box: its content stays laid out by the button's own flex (the
  // `contents` span adds no box) and keeps naming the button, but does not paint, and the spinner
  // is laid over it. A save does not fade the button either. A permission check keeps the disabled
  // fade: it is a load, and a button that stays disabled after it would flash bright, then dim.
  return (
    <button
      ref={ref}
      data-variant={variant}
      className={`
        ${getVariantClasses()}
        ${sizes[size]}
        ${fullWidth ? 'w-full' : ''}
        ${showLoading ? 'relative' : ''}
        themed-button-radius font-medium whitespace-nowrap
        smooth-transition
        ${loading ? '' : 'disabled:opacity-50'} ${refused ? 'cursor-not-allowed' : 'disabled:cursor-not-allowed'}
        flex items-center justify-center gap-2
        button-press
        ${open ? 'is-open' : ''}
        ${className}
      `}
      disabled={disabled || resolvedCheckingPermissions}
      aria-disabled={refused || undefined}
      onClick={(event) => {
        if (refused) {
          // Also stops a busy submit button from sending its form again.
          event.preventDefault();
          return;
        }
        onClick?.(event);
      }}
      {...props}
    >
      <span className={`contents [&>svg]:flex-shrink-0 ${showLoading ? 'btn-busy-content' : ''}`}>
        {leftSection}
        {children}
        {rightSection}
      </span>
      {showLoading && (
        <span className="absolute inset-0 flex items-center justify-center">
          <LoadingSpinner inline size="sm" />
        </span>
      )}
    </button>
  );
});
