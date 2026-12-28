// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { AlertCircle } from 'lucide-react';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { SectionHeaderChip } from '@components/ui/SectionHeaderActions';
import { Tooltip } from '@components/ui/Tooltip';
import { useConnectionLost } from '@hooks/useConnectionLost';
import { useRetry } from '@hooks/useRetry';

interface FailedReadButtonProps {
  /** Name of the setting that could not be read. */
  label: string;
  /** Why the read failed, shown in the tooltip. */
  error: string;
  /** Reads again; the button shows busy until a returned promise settles. */
  onRetry: () => void | Promise<unknown>;
  /** A glyph in place of the words, for the phone header's strip of single-glyph squares. */
  iconOnly?: boolean;
  /** Sizes the button to the field it stands for, for example `w-full`. */
  className?: string;
}

/**
 * Stands in the place of one field whose setting could not be read, at the field's own height, since
 * any value there would read as the saved setting. A click reads again.
 */
export const FailedReadButton: React.FC<FailedReadButtonProps> = ({
  label,
  error,
  onRetry,
  iconOnly = false,
  className = ''
}) => {
  const { t } = useTranslation();
  const connectionLost = useConnectionLost();
  const { running, retry } = useRetry(onRetry);
  const accessibleName = `${label}: ${t('common.failedToLoad')}. ${t('common.retry')}`;

  return (
    <Tooltip content={error} position="bottom" className={className}>
      <button
        type="button"
        // Under the outage banner, which names the reason every read fails, the place stays empty
        // until the reconnect read answers.
        className={`failed-read-button ed-trigger relative flex items-center justify-center gap-2 px-3 h-10 text-sm text-themed-primary themed-border-radius-sm border border-themed-secondary cursor-pointer ${className} ${
          connectionLost ? 'invisible' : ''
        }`}
        onClick={retry}
        aria-disabled={running || undefined}
        aria-label={accessibleName}
      >
        <span className={`contents ${running ? 'btn-busy-content' : ''}`}>
          {iconOnly ? (
            <AlertCircle className="icon-error" />
          ) : (
            <>
              <span className="whitespace-nowrap">{label}</span>
              <SectionHeaderChip variant="error">{t('common.failedToLoad')}</SectionHeaderChip>
            </>
          )}
        </span>
        {running && (
          <span className="absolute inset-0 flex items-center justify-center">
            <LoadingSpinner inline size="sm" />
          </span>
        )}
      </button>
    </Tooltip>
  );
};
