// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { AlertCircle, CheckCircle, Info, AlertTriangle, X } from 'lucide-react';

interface AlertProps {
  children: React.ReactNode;
  color?: 'info' | 'success' | 'warning' | 'error' | 'neutral';
  icon?: React.ReactNode;
  withCloseButton?: boolean;
  onClose?: () => void;
  closeButtonLabel?: string;
  /** Usually a string; the crash card passes an `h2` so heading navigation still finds it. */
  title?: React.ReactNode;
  /**
   * A control that belongs to this message, such as Retry. It is drawn inside the box at its right
   * edge, centered top to bottom, at every width.
   */
  action?: React.ReactNode;
  className?: string;
}

const COLOR_TO_CLASS: Record<NonNullable<AlertProps['color']>, string> = {
  info: 'alert-info',
  success: 'alert-success',
  warning: 'alert-warning',
  error: 'alert-error',
  neutral: 'alert-neutral'
};

const DEFAULT_ICONS: Record<NonNullable<AlertProps['color']>, React.ReactNode> = {
  info: <Info className="w-4 h-4" />,
  success: <CheckCircle className="w-4 h-4" />,
  warning: <AlertTriangle className="w-4 h-4" />,
  error: <AlertCircle className="w-4 h-4" />,
  neutral: <Info className="w-4 h-4" />
};

export const Alert: React.FC<AlertProps> = ({
  children,
  color = 'info',
  icon,
  withCloseButton,
  onClose,
  closeButtonLabel,
  title,
  action,
  className
}) => {
  const displayIcon = icon !== undefined ? icon : DEFAULT_ICONS[color];

  // A failure is read out when it appears; the other severities stay quiet so a page with notes on
  // it does not talk over the person.
  return (
    <div
      className={`alert ${COLOR_TO_CLASS[color]} ${className || ''}`}
      role={color === 'error' ? 'alert' : undefined}
    >
      {displayIcon && <div className="alert-icon">{displayIcon}</div>}
      <div className="alert-content">
        {title && <div className="font-medium mb-1">{title}</div>}
        <div>{children}</div>
      </div>
      {action && <div className="alert-action">{action}</div>}
      {withCloseButton && onClose && (
        <button
          type="button"
          onClick={onClose}
          className="alert-close pointer-target-44"
          aria-label={closeButtonLabel}
        >
          <X className="w-4 h-4" />
        </button>
      )}
    </div>
  );
};
