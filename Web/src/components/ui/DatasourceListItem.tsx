// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { FolderOpen, ChevronDown } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import Badge from '@components/ui/Badge';
import { Button } from '@components/ui/Button';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { Tooltip } from '@components/ui/Tooltip';
import { rowToggleHandlers } from '@utils/rowToggle';

interface DatasourceListItemProps {
  name: string;
  path: string;
  isExpanded: boolean;
  onToggle: () => void;
  enabled?: boolean;
  statusBadge?: React.ReactNode;
  statusIcons?: React.ReactNode;
  children?: React.ReactNode;
}

export const DatasourceListItem: React.FC<DatasourceListItemProps> = ({
  name,
  path,
  isExpanded,
  onToggle,
  enabled = true,
  statusBadge,
  statusIcons,
  children
}) => {
  const { t } = useTranslation();

  return (
    <div
      className={`group themed-border-radius light-card-shadow overflow-hidden transition duration-300 border ${
        isExpanded
          ? `bg-themed-card ${enabled ? 'border-themed-primary' : 'border-themed-secondary'}`
          : 'bg-[var(--theme-bg-primary-emphasis)] border-themed-secondary'
      } ${enabled ? 'opacity-100' : 'opacity-65'}`}
    >
      {/* Header is a row, not a <button>, so the expand control can be a real Button. */}
      <div
        className={`w-full p-3 text-left cursor-pointer transition duration-200 ${
          isExpanded
            ? 'bg-[linear-gradient(135deg,var(--theme-accent-faint)_0%,transparent_100%)]'
            : 'bg-transparent'
        }`}
        aria-expanded={isExpanded}
        {...rowToggleHandlers(onToggle)}
      >
        {/* Top Row: Name, Status Badge, Chevron */}
        <div className="flex items-center gap-3">
          {/* Badges that do not fit beside the whole name go to a line of their own. */}
          <div className="flex flex-wrap items-center gap-x-2.5 gap-y-2 min-w-0 flex-1">
            <div className={`flex items-center gap-2.5 min-w-0 ${enabled ? 'flex-auto' : ''}`}>
              {/* Folder Icon */}
              <div
                className={`w-7 h-7 shrink-0 themed-button-radius flex items-center justify-center transition duration-300 ${
                  isExpanded
                    ? 'bg-[var(--theme-icon-blue-subtle)] scale-105'
                    : 'bg-themed-tertiary scale-100'
                }`}
              >
                <FolderOpen
                  className={`w-3.5 h-3.5 transition-colors duration-300 ${
                    isExpanded ? 'icon-primary' : 'text-themed-muted'
                  }`}
                />
              </div>

              {/* Name */}
              <Tooltip content={name} position="top" className="min-w-0">
                <span
                  className={`block font-semibold transition-colors duration-200 truncate min-w-0 ${
                    isExpanded ? 'text-themed-primary' : 'text-themed-secondary'
                  }`}
                >
                  {name}
                </span>
              </Tooltip>
            </div>

            {/* Disabled Badge: beside the name, with the free room after it */}
            {!enabled && (
              <div className="flex flex-auto">
                <Badge variant="neutral">{t('ui.datasource.disabled')}</Badge>
              </div>
            )}

            {(statusBadge || statusIcons) && (
              <div className="flex flex-wrap items-center gap-3">
                {/* Status Badge */}
                {statusBadge && (
                  <span
                    className={`text-xs inline-flex items-center px-2.5 py-1 rounded-full transition duration-300 tabular-nums ${
                      isExpanded
                        ? 'bg-[var(--theme-accent-subtle)] text-themed-primary'
                        : 'bg-themed-tertiary text-themed-muted'
                    }`}
                  >
                    {statusBadge}
                  </span>
                )}

                {statusIcons}
              </div>
            )}
          </div>

          <Button
            type="button"
            variant="accordion"
            size="sm"
            open={isExpanded}
            className="btn-icon-square btn-icon-square--sm pointer-target-44"
            onClick={(e) => {
              e.stopPropagation();
              onToggle();
            }}
            aria-label={
              isExpanded ? t('ui.accordion.collapseSection') : t('ui.accordion.expandSection')
            }
            aria-expanded={isExpanded}
          >
            <ChevronDown
              className={`w-4 h-4 transition duration-200 ease-out${
                isExpanded ? ' rotate-180 text-themed-accent' : ' rotate-0 text-themed-muted'
              }`}
            />
          </Button>
        </div>

        {/* Path display */}
        <div className="flex items-center gap-2 mt-2">
          <Tooltip content={path} position="top" className="flex min-w-0 max-w-full">
            <code
              className={`min-w-0 text-xs px-2 py-1 rounded truncate transition duration-300 max-w-full ${
                isExpanded
                  ? 'bg-[var(--theme-bg-tertiary-emphasis)] text-themed-secondary'
                  : 'bg-themed-tertiary text-themed-muted'
              }`}
            >
              {path}
            </code>
          </Tooltip>
        </div>
      </div>

      {/* Expanded content with smooth animation */}
      {children && (
        <CollapsibleRegion
          open={isExpanded}
          contentClassName="px-3 pb-3 bg-[linear-gradient(180deg,var(--theme-bg-tertiary-muted)_0%,transparent_100%)]"
        >
          {children}
        </CollapsibleRegion>
      )}
    </div>
  );
};

interface DatasourceListSkeletonProps {
  /** Read out while the list loads. */
  message: string;
  /** The datasources the config names; one row is drawn even when it names none. */
  count: number;
  /** A line above the rows, where the loaded list has its own first line. */
  note?: React.ReactNode;
}

/** A list of `DatasourceListItem` that is still loading: closed rows with bars for their words. */
export const DatasourceListSkeleton: React.FC<DatasourceListSkeletonProps> = ({
  message,
  count,
  note
}) => (
  <div role="status" aria-live="polite" aria-busy="true">
    <span className="sr-only">{message}</span>
    <div className="space-y-3">
      {note}
      {Array.from({ length: Math.max(1, count) }, (_, index) => (
        <div
          key={index}
          className="themed-border-radius light-card-shadow border border-themed-secondary bg-[var(--theme-bg-primary-emphasis)] p-3"
          aria-hidden="true"
        >
          <div className="flex items-center gap-3">
            <div className="flex items-center gap-2.5 min-w-0 flex-1">
              <div className="w-7 h-7 shrink-0 themed-button-radius skeleton-shimmer" />
              <span className="block font-semibold">
                <span className="text-skeleton skeleton-shimmer w-24" />
              </span>
            </div>
            <span className="btn-icon-square btn-icon-square--sm themed-button-radius skeleton-shimmer" />
          </div>
          <div className="flex items-center gap-2 mt-2">
            <code className="text-xs px-2 py-1">
              <span className="text-skeleton skeleton-shimmer w-32" />
            </code>
          </div>
        </div>
      ))}
    </div>
  </div>
);
