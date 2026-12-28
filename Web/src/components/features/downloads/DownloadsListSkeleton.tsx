// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';

import { CARD_GRID_CLASS } from './types';
import './VirtualizedList.css';

interface DownloadsListSkeletonProps {
  view: 'normal' | 'card' | 'compact';
  cardSize: 'small' | 'medium' | 'large';
}

const BOX_CLASSES = {
  normal: 'virtual-list-parent-normal',
  card: 'virtual-list-parent-cardgrid',
  compact: 'virtual-list-parent-compact'
};

// Enough to fill a window 2160 px high; the box draws only the rows that fit whole.
const ROW_COUNTS = { normal: 12, card: 96, compact: 36 };

/**
 * The rows of the normal, card and Compact lists before their first answer: gray rows in the box
 * the loaded list scrolls in, so the list starts and ends where it will once the rows are there.
 */
const DownloadsListSkeleton: React.FC<DownloadsListSkeletonProps> = ({ view, cardSize }) => {
  const { t } = useTranslation();

  const row =
    view === 'normal' ? (
      <div className="dl-card">
        <div className="dl-card-header h-full justify-center">
          <div className="flex-shrink-0 max-sm:w-full max-sm:p-3">
            <div className="dl-card-banner skeleton-shimmer" />
          </div>
          <div className="dl-card-body max-sm:flex-none w-full">
            <div className="h-5 w-2/5 rounded skeleton-shimmer" />
            <div className="flex gap-9">
              <div className="h-8 w-20 rounded skeleton-shimmer" />
              <div className="h-8 w-20 rounded skeleton-shimmer" />
            </div>
            <div className="h-2 w-full rounded skeleton-shimmer" />
          </div>
        </div>
      </div>
    ) : view === 'card' ? (
      <div className="card-grid-item">
        <div className="h-full flex items-center justify-center bg-[var(--theme-bg-secondary)]">
          <div className="h-12 w-16 rounded skeleton-shimmer" />
        </div>
      </div>
    ) : (
      <>
        <div className="flex items-center gap-3">
          <div className="h-4 w-4 rounded flex-shrink-0 skeleton-shimmer" />
          <div className="h-4 w-14 rounded flex-shrink-0 skeleton-shimmer" />
          <div className="h-4 w-1/3 sm:w-1/5 rounded skeleton-shimmer" />
          <div className="hidden sm:block h-4 w-16 rounded ml-auto skeleton-shimmer" />
          <div className="hidden sm:block h-4 w-10 rounded skeleton-shimmer" />
        </div>
        <div className="flex sm:hidden items-center justify-between pl-7">
          <div className="h-3 w-1/3 rounded skeleton-shimmer" />
          <div className="h-3 w-20 rounded skeleton-shimmer" />
        </div>
      </>
    );
  const rowClass = {
    normal: 'virtual-row-normal grid',
    card: 'virtual-row-normal grid pt-1',
    compact: 'px-3 flex flex-col justify-center gap-2'
  }[view];

  return (
    <div role="status" aria-live="polite" aria-busy="true">
      <span className="sr-only">{t('common.loading')}</span>
      <div className="space-y-1">
        {view === 'compact' && (
          <div className="px-3 py-2 text-sm font-semibold text-themed-primary">
            {t('downloads.tab.compact.sections.overview')}
          </div>
        )}
        <div
          className={`virtual-list-parent ${BOX_CLASSES[view]} virtual-list-held`}
          aria-hidden="true"
        >
          <div
            className={`virtual-list-loading${
              view === 'card' ? ` ${CARD_GRID_CLASS[cardSize]}` : ''
            }`}
          >
            {Array.from({ length: ROW_COUNTS[view] }, (_, index) => (
              <div key={index} className={rowClass}>
                {row}
              </div>
            ))}
          </div>
        </div>
      </div>
    </div>
  );
};

export default DownloadsListSkeleton;
