// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Search } from 'lucide-react';
import '../managementSectionContent.css';
import { Button } from '@components/ui/Button';
import { Checkbox } from '@components/ui/Checkbox';
import { EmptyState } from '@components/ui/ManagerCard';
import { Pagination } from '@components/ui/Pagination';
import { SearchInput } from '@components/ui/SearchInput';
import { usePaginatedList } from '@hooks/usePaginatedList';
import { useCacheRemovalActive } from '@hooks/useCacheRemovalActive';
import type { SelectionAdapter } from '@hooks/useSelectionSet';

interface CacheEntityListRenderState {
  itemId: string;
  isExpanded: boolean;
  onToggleDetails: (itemId: string) => void;
  selectable: boolean;
  selected: boolean;
  onSelectToggle: () => void;
}

interface CacheEntityListProps<TItem> {
  items: TItem[];
  searchPlaceholder: string;
  getEmptyMessage: (query: string) => string;
  itemLabel: string;
  getItemKey: (item: TItem) => string;
  filterAndSortItems: (items: TItem[], query: string) => TItem[];
  renderItem: (item: TItem, state: CacheEntityListRenderState) => React.ReactNode;
  selection?: SelectionAdapter;
}

const ITEMS_PER_PAGE = 20;
const PAGINATION_TOP_THRESHOLD = 100;

function CacheEntityList<TItem>({
  items,
  searchPlaceholder,
  getEmptyMessage,
  itemLabel,
  getItemKey,
  filterAndSortItems,
  renderItem,
  selection
}: CacheEntityListProps<TItem>) {
  const { t } = useTranslation();
  // Any running/waiting cache-domain removal (single, bulk, or evicted) disables the
  // select-all toggle so mid-run toggles cannot be silently discarded on settle.
  const isCacheRemovalActive = useCacheRemovalActive();
  const [searchQuery, setSearchQuery] = useState('');
  const [expandedItemId, setExpandedItemId] = useState<string | null>(null);

  const filteredAndSortedItems = useMemo(
    () => filterAndSortItems(items, searchQuery),
    [items, searchQuery, filterAndSortItems]
  );

  // Select-all is scoped to the currently filtered items (matches Remove All semantics).
  const filteredKeys = useMemo(
    () => filteredAndSortedItems.map(getItemKey),
    [filteredAndSortedItems, getItemKey]
  );
  const canSelectAll = Boolean(selection?.allSelected && selection.setMany);
  const allVisibleSelected = selection?.allSelected ? selection.allSelected(filteredKeys) : false;

  const handleSelectAllToggle = useCallback(() => {
    selection?.setMany?.(filteredKeys, !allVisibleSelected);
  }, [selection, filteredKeys, allVisibleSelected]);

  const {
    page: currentPage,
    setPage: setCurrentPage,
    totalPages,
    paginatedItems
  } = usePaginatedList<TItem>({
    items: filteredAndSortedItems,
    pageSize: ITEMS_PER_PAGE,
    resetKey: searchQuery
  });

  const toggleItemDetails = useCallback((itemId: string) => {
    setExpandedItemId((prev) => (prev === itemId ? null : itemId));
  }, []);

  if (items.length === 0) {
    return null;
  }

  return (
    <div>
      <div className="mb-3">
        <SearchInput
          placeholder={searchPlaceholder}
          value={searchQuery}
          onChange={(e) => setSearchQuery(e.target.value)}
          onClear={() => setSearchQuery('')}
          size="sm"
        />
      </div>

      {canSelectAll && filteredAndSortedItems.length > 0 && (
        <div className="game-card-select-all">
          <Checkbox
            checked={allVisibleSelected}
            onChange={handleSelectAllToggle}
            disabled={isCacheRemovalActive}
            label={
              allVisibleSelected
                ? t('management.batchSelect.deselectAll')
                : t('management.batchSelect.selectAll')
            }
          />
        </div>
      )}

      {filteredAndSortedItems.length === 0 && (
        <EmptyState
          icon={Search}
          title={getEmptyMessage(searchQuery)}
          action={
            <Button variant="filled" color="secondary" size="sm" onClick={() => setSearchQuery('')}>
              {t('management.gameDetection.clearSearch')}
            </Button>
          }
        />
      )}

      {filteredAndSortedItems.length > 0 && (
        <>
          {filteredAndSortedItems.length > PAGINATION_TOP_THRESHOLD && totalPages > 1 && (
            <Pagination
              currentPage={currentPage}
              totalPages={totalPages}
              totalItems={filteredAndSortedItems.length}
              itemsPerPage={ITEMS_PER_PAGE}
              onPageChange={setCurrentPage}
              itemLabel={itemLabel}
              showCard={false}
              className="mb-3"
            />
          )}

          <div className="mgmt-list">
            {paginatedItems.map((item) => {
              const itemId = getItemKey(item);
              return (
                <React.Fragment key={itemId}>
                  {renderItem(item, {
                    itemId,
                    isExpanded: expandedItemId === itemId,
                    onToggleDetails: toggleItemDetails,
                    selectable: !!selection,
                    selected: selection ? selection.isSelected(itemId) : false,
                    onSelectToggle: () => selection?.onToggle(itemId)
                  })}
                </React.Fragment>
              );
            })}
          </div>

          <Pagination
            currentPage={currentPage}
            totalPages={totalPages}
            totalItems={filteredAndSortedItems.length}
            itemsPerPage={ITEMS_PER_PAGE}
            onPageChange={setCurrentPage}
            itemLabel={itemLabel}
          />
        </>
      )}
    </div>
  );
}

export default CacheEntityList;
