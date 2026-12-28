// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useEffect, useRef } from 'react';
import { X } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useMediaQuery } from '@hooks/useMediaQuery';
import { Tooltip } from './Tooltip';
import type { IpChipProps } from './IpChip.types';

// A removed chip leaves over a short exit on a strong ease-out curve.
const EXIT_MS = 150;
const EXIT_EASING = 'cubic-bezier(0.23, 1, 0.32, 1)';

export const IpChip: React.FC<IpChipProps> = ({
  address,
  state,
  onRemove,
  removeLabel,
  removeAriaLabel,
  staysOnRemove = false,
  disabled = false,
  mono = true,
  tooltip,
  note,
  className = ''
}) => {
  const { t } = useTranslation();
  const removeText = removeLabel ?? t('common.remove');
  const removeName = removeAriaLabel ?? `${removeText} ${address}`;
  const showRemove = state !== 'readonly' && onRemove !== undefined;
  const tooltipContent = tooltip ?? address;
  const reduceMotion = useMediaQuery('(prefers-reduced-motion: reduce)');
  const rootRef = useRef<HTMLDivElement>(null);
  const exitRef = useRef<Animation | null>(null);
  // The exit ends after the parent may have re-rendered, so it calls the newest handler: one built
  // at click time would write back a filter list or setting from before that render.
  const onRemoveRef = useRef(onRemove);
  onRemoveRef.current = onRemove;

  // A chip that comes to show another address or state is no longer the one that was leaving.
  useEffect(
    () => () => {
      exitRef.current?.cancel();
      exitRef.current = null;
    },
    [address, state]
  );

  const handleRemove = (): void => {
    if (exitRef.current !== null) return;
    const root = rootRef.current;
    const row = root?.parentElement;
    if (state !== 'added' || staysOnRemove || reduceMotion || !root || !row) {
      onRemove?.();
      return;
    }

    // The chip fades while its end margin pulls the chips after it into its place, so they slide
    // over instead of jumping when it unmounts. A row that is not a flex or grid box has no gap.
    const gap = parseFloat(getComputedStyle(row).columnGap);
    const room = root.getBoundingClientRect().width + (Number.isNaN(gap) ? 0 : gap);
    const exit = root.animate(
      [
        { opacity: 1, transform: 'scale(1)', marginInlineEnd: '0px' },
        { opacity: 0, transform: 'scale(0.95)', marginInlineEnd: `${-room}px` }
      ],
      { duration: EXIT_MS, easing: EXIT_EASING, fill: 'forwards' }
    );
    exitRef.current = exit;
    exit.onfinish = () => {
      onRemoveRef.current?.();
    };
  };

  return (
    <div
      ref={rootRef}
      className={`ip-chip ip-chip--${state} themed-border-radius-sm focus-ring ${className}`}
    >
      {/* An address can be long enough to truncate, so the full value stays reachable on hover. */}
      <Tooltip content={tooltipContent} position="top" className="min-w-0">
        <span className={`ip-chip__label text-sm block truncate${mono ? ' font-mono' : ''}`}>
          {address}
        </span>
      </Tooltip>
      {/* Never truncated with the label: a qualifier that is cut off changes what the chip says. */}
      {note !== undefined && <span className="ip-chip__note">{note}</span>}
      {showRemove && (
        <Tooltip content={removeText} position="top" className="flex items-center flex-shrink-0">
          <button
            type="button"
            onClick={handleRemove}
            disabled={disabled}
            aria-label={removeName}
            className="ip-chip__remove pointer-target-44 focus-ring"
          >
            <X className="w-3 h-3" />
          </button>
        </Tooltip>
      )}
    </div>
  );
};
