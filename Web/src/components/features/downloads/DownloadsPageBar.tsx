// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

import { Pagination } from '@components/ui/Pagination';

interface DownloadsPageBarProps {
  currentPage: number;
  totalPages: number;
  totalItems: number;
  totalDownloads?: number;
  itemsPerPage: number;
  onPageChange: (page: number) => void;
  itemLabel: string;
  /** No answer has come and more than one page can: the bar keeps its place, empty. */
  expected: boolean;
}

/** The page bar above a Downloads list, or its empty frame while the page count is not known. */
const DownloadsPageBar: React.FC<DownloadsPageBarProps> = ({
  currentPage,
  totalPages,
  expected,
  ...page
}) => {
  const empty = totalPages <= 1;
  if (empty && !expected) return null;
  return (
    <div className="pagination-sticky">
      <div className="p-2 rounded-lg bg-[var(--theme-bg-secondary)] border border-[var(--theme-border-primary)]">
        <div className={empty ? 'invisible' : undefined}>
          {/* Two pages, because `Pagination` draws nothing for one. */}
          <Pagination
            {...page}
            currentPage={empty ? 1 : currentPage}
            totalPages={empty ? 2 : totalPages}
            showCard={false}
          />
        </div>
      </div>
    </div>
  );
};

export default DownloadsPageBar;
