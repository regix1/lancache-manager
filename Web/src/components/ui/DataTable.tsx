// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, {
  useState,
  useRef,
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  forwardRef,
  useImperativeHandle
} from 'react';
import { flushSync } from 'react-dom';
import { useTranslation } from 'react-i18next';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { storage } from '@utils/storage';

// --- Constants ---

const RESIZE_MIN_WIDTH_DEFAULT = 60;
// Step in pixels when resizing a focused column edge with an arrow key.
const RESIZE_KEY_STEP = 8;
const GRID_PADDING = 32; // pl-4 + pr-4 = 16px each side
const COLUMN_FIT_FLOOR = 40;

// --- Types ---

export interface DataTableColumn<T> {
  key: string;
  header: string;
  /** The name of the column's resize edge for a screen reader, for a column without a header text. */
  edgeName?: string;
  /** CSS grid value for static mode (e.g. '1fr', 'minmax(100px, 2fr)') */
  width?: string;
  /** Default pixel width when resizable (default: 150) */
  defaultWidth?: number;
  /** Minimum pixel width during drag resize (default: 60) */
  minWidth?: number;
  /** When resizable, this column absorbs the remaining width instead of the last column */
  flexible?: boolean;
  align?: 'left' | 'center' | 'right';
  cellClassName?: string;
  render: (item: T) => React.ReactNode;
}

interface DataTableProps<T> {
  columns: DataTableColumn<T>[];
  data: T[];
  keyExtractor: (item: T) => string;
  emptyMessage?: string;
  emptyState?: React.ReactNode;
  maxHeight?: string;
  accentColor?: (item: T) => string | undefined;
  className?: string;
  scrollClassName?: string;
  stickyHeader?: boolean;
  striped?: boolean;
  compact?: boolean;
  onRowClick?: (item: T) => void;
  /** Enable column drag-resizing with handles */
  resizable?: boolean;
  /** localStorage key for persisting column widths (requires resizable) */
  storageKey?: string;
}

interface DataTableHandle {
  /** Reset all column widths to fit container without horizontal scrolling */
  resetWidths: () => void;
}

// --- Resize Handle (matches RetroView design) ---

const ResizeHandle: React.FC<{
  label: string;
  width: number;
  minWidth: number;
  onMouseDown: (e: React.MouseEvent) => void;
  onDoubleClick: (e: React.MouseEvent) => void;
  onKeyDown: (e: React.KeyboardEvent<HTMLDivElement>) => void;
  onFocus: (e: React.FocusEvent<HTMLDivElement>) => void;
}> = ({ label, width, minWidth, onMouseDown, onDoubleClick, onKeyDown, onFocus }) => {
  const handleRef = useRef<HTMLDivElement>(null);
  const [measuredWidth, setMeasuredWidth] = useState<number | null>(null);

  useLayoutEffect(() => {
    const cell = handleRef.current?.parentElement;
    if (!cell) return;
    const measure = () => {
      setMeasuredWidth(Math.round(cell.getBoundingClientRect().width));
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(cell);
    return () => observer.disconnect();
  }, []);

  return (
    <div
      ref={handleRef}
      className="data-table-resize-handle"
      role="separator"
      aria-orientation="vertical"
      aria-label={label}
      aria-valuenow={measuredWidth ?? Math.round(width)}
      aria-valuemin={minWidth}
      tabIndex={0}
      onMouseDown={onMouseDown}
      onDoubleClick={onDoubleClick}
      onKeyDown={onKeyDown}
      onFocus={onFocus}
    >
      {/* Subtle divider - always visible */}
      <div className="data-table-resize-line" />
      {/* Brighter line on hover */}
      <div className="data-table-resize-line-hover" />
    </div>
  );
};

// --- Helpers ---

// Written out in full rather than built from a prefix. These rules live in `@layer components`, so
// Tailwind keeps them only if it finds the class name in the source: a name assembled at runtime is
// never seen by the content scan and the rule is dropped from the build, which left every centered
// column rendering its cells left-aligned while its header looked correct.
function getAlignClass(
  align: 'left' | 'center' | 'right' | undefined,
  kind: 'cell' | 'header'
): string {
  if (kind === 'header') {
    if (align === 'center') return 'data-table-header-cell-center';
    if (align === 'right') return 'data-table-header-cell-right';
    return '';
  }
  if (align === 'center') return 'data-table-cell-center';
  if (align === 'right') return 'data-table-cell-right';
  return '';
}

function buildStaticGridTemplate<T>(columns: DataTableColumn<T>[]): string {
  return columns
    .map((col: DataTableColumn<T>) => {
      if (col.width) return col.width;
      if (col.minWidth) return `minmax(${col.minWidth}px, 1fr)`;
      return '1fr';
    })
    .join(' ');
}

function buildResizableGridTemplate<T>(
  columns: DataTableColumn<T>[],
  widths: Record<string, number>
): string {
  // A column marked `flexible` absorbs remaining space; otherwise the last column does (like RetroView)
  const flexibleIndex = columns.findIndex((col: DataTableColumn<T>) => col.flexible);
  const fillIndex = flexibleIndex >= 0 ? flexibleIndex : columns.length - 1;
  return columns
    .map((col: DataTableColumn<T>, index: number) => {
      const w = widths[col.key] || col.defaultWidth || 150;
      if (index === fillIndex) {
        return `minmax(${w}px, 1fr)`;
      }
      return `${w}px`;
    })
    .join(' ');
}

function initColumnWidths<T>(
  columns: DataTableColumn<T>[],
  storageKey?: string
): Record<string, number> {
  if (storageKey) {
    try {
      const saved = storage.getItem(storageKey);
      if (saved) {
        const parsed = JSON.parse(saved) as Record<string, number>;
        const merged: Record<string, number> = {};
        for (const col of columns) {
          merged[col.key] = parsed[col.key] ?? col.defaultWidth ?? 150;
        }
        return merged;
      }
    } catch {
      // Ignore localStorage errors
    }
  }

  const widths: Record<string, number> = {};
  for (const col of columns) {
    widths[col.key] = col.defaultWidth ?? 150;
  }
  return widths;
}

/**
 * Fit column widths to container so there's no horizontal scrolling.
 * Uses the same proportional distribution algorithm as RetroView.
 */
function fitToContainer<T>(
  columns: DataTableColumn<T>[],
  containerWidth: number
): Record<string, number> {
  const availableWidth = containerWidth - GRID_PADDING;
  if (availableWidth <= 0) {
    const widths: Record<string, number> = {};
    for (const col of columns) {
      widths[col.key] = col.defaultWidth ?? 150;
    }
    return widths;
  }

  const mins: Record<string, number> = {};
  const defaults: Record<string, number> = {};
  let totalMin = 0;

  for (const col of columns) {
    const min = col.minWidth ?? RESIZE_MIN_WIDTH_DEFAULT;
    const def = col.defaultWidth ?? 150;
    mins[col.key] = min;
    defaults[col.key] = def;
    totalMin += min;
  }

  // If all minimums exceed available width, scale down proportionally
  if (totalMin >= availableWidth) {
    const scale = availableWidth / totalMin;
    const widths: Record<string, number> = {};
    for (const col of columns) {
      widths[col.key] = Math.max(COLUMN_FIT_FLOOR, Math.floor(mins[col.key] * scale));
    }
    return widths;
  }

  // Distribute: start at minimums, then distribute extra proportionally
  const extra = availableWidth - totalMin;
  const flexTotal = columns.reduce(
    (sum: number, col: DataTableColumn<T>) => sum + Math.max(0, defaults[col.key] - mins[col.key]),
    0
  );

  const widths: Record<string, number> = {};
  for (const col of columns) {
    const flex = Math.max(0, defaults[col.key] - mins[col.key]);
    const share = flexTotal > 0 ? (flex / flexTotal) * extra : extra / columns.length;
    widths[col.key] = Math.floor(mins[col.key] + share);
  }

  return widths;
}

// --- Component ---

function DataTableInner<T>(
  {
    columns,
    data,
    keyExtractor,
    emptyMessage,
    emptyState,
    maxHeight,
    accentColor,
    className = '',
    scrollClassName,
    stickyHeader = true,
    striped = false,
    compact = false,
    onRowClick,
    resizable = false,
    storageKey
  }: DataTableProps<T>,
  ref: React.ForwardedRef<DataTableHandle>
) {
  const { t } = useTranslation();
  const containerRef = useRef<HTMLDivElement>(null);
  const headerRef = useRef<HTMLDivElement>(null);
  const bodyScrollRef = useRef<HTMLDivElement>(null);

  // --- Column width state (resizable mode only) ---
  const [columnWidths, setColumnWidths] = useState<Record<string, number>>(() =>
    resizable ? initColumnWidths(columns, storageKey) : {}
  );

  // Persist widths when they change
  useEffect(() => {
    if (resizable && storageKey) {
      storage.setJSON(storageKey, columnWidths);
    }
  }, [resizable, storageKey, columnWidths]);

  // --- Grid template ---
  const gridTemplate = useMemo(() => {
    if (resizable) {
      return buildResizableGridTemplate(columns, columnWidths);
    }
    return buildStaticGridTemplate(columns);
  }, [columns, columnWidths, resizable]);

  const syncHeaderScroll = useCallback((scrollLeft: number) => {
    if (!headerRef.current) return;
    headerRef.current.style.transform = scrollLeft !== 0 ? `translateX(${-scrollLeft}px)` : '';
  }, []);

  // With maxHeight, the header sits outside bodyScrollRef; keep the clipping container at 0 and
  // scroll the body wrapper instead so the header and rows stay aligned.
  const showEdge = useCallback(
    (edge: HTMLElement) => {
      const container = containerRef.current;
      const scrollBox = bodyScrollRef.current;
      if (!container || !scrollBox) return;
      container.scrollLeft = 0;
      const containerRect = container.getBoundingClientRect();
      const edgeRect = edge.getBoundingClientRect();
      if (edgeRect.right > containerRect.right) {
        scrollBox.scrollLeft += edgeRect.right - containerRect.right;
      } else if (edgeRect.left < containerRect.left) {
        scrollBox.scrollLeft -= containerRect.left - edgeRect.left;
      }
      syncHeaderScroll(scrollBox.scrollLeft);
    },
    [syncHeaderScroll]
  );

  useLayoutEffect(() => {
    if (!maxHeight) return;
    syncHeaderScroll(bodyScrollRef.current?.scrollLeft ?? 0);
  }, [maxHeight, gridTemplate, data.length, syncHeaderScroll]);

  useEffect(() => {
    if (!maxHeight) return;
    const scrollBox = bodyScrollRef.current;
    if (!scrollBox) return;
    const observer = new ResizeObserver(() => {
      syncHeaderScroll(scrollBox.scrollLeft);
    });
    observer.observe(scrollBox);
    return () => observer.disconnect();
  }, [maxHeight, syncHeaderScroll]);

  // --- Drag handling (same technique as RetroView) ---
  const handleMouseDown = useCallback(
    (columnKey: string, e: React.MouseEvent) => {
      if (!resizable) return;
      e.preventDefault();
      e.stopPropagation();

      const startX = e.clientX;
      const cell = e.currentTarget.parentElement;
      const startWidth = cell
        ? Math.round(cell.getBoundingClientRect().width)
        : columnWidths[columnKey] || 150;
      const col = columns.find((c: DataTableColumn<T>) => c.key === columnKey);
      const minWidth = col?.minWidth ?? RESIZE_MIN_WIDTH_DEFAULT;

      const handleMouseMove = (moveEvent: MouseEvent) => {
        const diff = moveEvent.clientX - startX;
        const newWidth = Math.max(minWidth, startWidth + diff);
        setColumnWidths((prev: Record<string, number>) => ({ ...prev, [columnKey]: newWidth }));
      };

      const handleMouseUp = () => {
        document.removeEventListener('mousemove', handleMouseMove);
        document.removeEventListener('mouseup', handleMouseUp);
        document.body.style.cursor = '';
        document.body.style.userSelect = '';
      };

      document.addEventListener('mousemove', handleMouseMove);
      document.addEventListener('mouseup', handleMouseUp);
      document.body.style.cursor = 'col-resize';
      document.body.style.userSelect = 'none';
    },
    [resizable, columnWidths, columns]
  );

  // Double-click resize handle → reset that column to its defaultWidth
  const handleDoubleClick = useCallback(
    (columnKey: string) => {
      if (!resizable) return;
      const col = columns.find((c: DataTableColumn<T>) => c.key === columnKey);
      if (col) {
        setColumnWidths((prev: Record<string, number>) => ({
          ...prev,
          [columnKey]: col.defaultWidth ?? 150
        }));
      }
    },
    [resizable, columns]
  );

  const handleResizeKeyDown = useCallback(
    (col: DataTableColumn<T>, e: React.KeyboardEvent<HTMLDivElement>) => {
      if (!resizable) return;
      const edge = e.currentTarget;
      if (e.key === 'Enter') {
        e.preventDefault();
        flushSync(() => handleDoubleClick(col.key));
        showEdge(edge);
        return;
      }
      const step =
        e.key === 'ArrowLeft' ? -RESIZE_KEY_STEP : e.key === 'ArrowRight' ? RESIZE_KEY_STEP : 0;
      if (step === 0) return;
      e.preventDefault();
      const cell = edge.parentElement;
      if (!cell) return;
      const drawn = Math.round(cell.getBoundingClientRect().width);
      const minWidth = col.minWidth ?? RESIZE_MIN_WIDTH_DEFAULT;
      const nextWidth = Math.max(minWidth, drawn + step);
      flushSync(() => {
        setColumnWidths((prev: Record<string, number>) => ({ ...prev, [col.key]: nextWidth }));
      });
      showEdge(edge);
    },
    [resizable, handleDoubleClick, showEdge]
  );

  // --- Reset widths: fit all columns to container (no horizontal scrolling) ---
  const handleResetWidths = useCallback(() => {
    if (!resizable) return;

    if (storageKey) {
      storage.removeItem(storageKey);
    }

    const containerWidth = containerRef.current?.clientWidth;
    if (containerWidth) {
      setColumnWidths(fitToContainer(columns, containerWidth));
    } else {
      // Fallback to defaults
      const widths: Record<string, number> = {};
      for (const col of columns) {
        widths[col.key] = col.defaultWidth ?? 150;
      }
      setColumnWidths(widths);
    }
  }, [resizable, storageKey, columns]);

  // Expose resetWidths via ref (like RetroView's RetroViewHandle)
  useImperativeHandle(ref, () => ({ resetWidths: handleResetWidths }), [handleResetWidths]);

  // --- CSS classes ---
  const containerClasses = [
    'data-table',
    striped ? 'data-table-striped' : '',
    compact ? 'data-table-compact' : '',
    resizable ? 'data-table-resizable' : '',
    className
  ]
    .filter(Boolean)
    .join(' ');

  // A body that scrolls under the header keeps a rail gutter on its right; the header takes the
  // same room so its columns stay over the body's.
  const headerClasses = [
    'data-table-header',
    !stickyHeader ? 'data-table-header-non-sticky' : '',
    maxHeight ? 'data-table-header--scrolled-body' : ''
  ]
    .filter(Boolean)
    .join(' ');

  // --- Render header ---
  const renderHeader = () => (
    <div
      ref={maxHeight ? headerRef : undefined}
      className={headerClasses}
      style={{ gridTemplateColumns: gridTemplate }}
      role="row"
    >
      {columns.map((col: DataTableColumn<T>, index: number) => {
        const isLastColumn = index === columns.length - 1;
        const alignClass = getAlignClass(col.align, 'header');
        const cellClasses = [
          'data-table-header-cell',
          resizable && !isLastColumn ? 'data-table-header-cell-resizable' : '',
          alignClass
        ]
          .filter(Boolean)
          .join(' ');

        return (
          <div key={col.key} className={cellClasses} role="columnheader">
            <span className="data-table-header-label">{col.header}</span>
            {resizable && !isLastColumn && (
              <ResizeHandle
                label={col.edgeName ?? col.header}
                width={columnWidths[col.key] || col.defaultWidth || 150}
                minWidth={col.minWidth ?? RESIZE_MIN_WIDTH_DEFAULT}
                onMouseDown={(e: React.MouseEvent) => handleMouseDown(col.key, e)}
                onDoubleClick={() => handleDoubleClick(col.key)}
                onKeyDown={(e: React.KeyboardEvent<HTMLDivElement>) => handleResizeKeyDown(col, e)}
                onFocus={(e: React.FocusEvent<HTMLDivElement>) => showEdge(e.currentTarget)}
              />
            )}
          </div>
        );
      })}
    </div>
  );

  // --- Render row ---
  const renderRow = (item: T) => {
    const key = keyExtractor(item);
    const accent = accentColor ? accentColor(item) : undefined;

    const rowClasses = ['data-table-row', onRowClick ? 'data-table-row-clickable' : '']
      .filter(Boolean)
      .join(' ');

    const handleRowClick = onRowClick ? () => onRowClick(item) : undefined;
    const handleRowKeyDown = onRowClick
      ? (e: React.KeyboardEvent<HTMLDivElement>) => {
          if (e.key === 'Enter' || e.key === ' ') {
            e.preventDefault();
            onRowClick(item);
          }
        }
      : undefined;

    return (
      <div
        key={key}
        className={rowClasses}
        onClick={handleRowClick}
        onKeyDown={handleRowKeyDown}
        role="row"
        tabIndex={onRowClick ? 0 : undefined}
      >
        {accent && <div className="data-table-row-accent" style={{ backgroundColor: accent }} />}
        <div className="data-table-row-grid" style={{ gridTemplateColumns: gridTemplate }}>
          {columns.map((col: DataTableColumn<T>) => {
            const alignClass = getAlignClass(col.align, 'cell');
            const cellClasses = ['data-table-cell', alignClass, col.cellClassName || '']
              .filter(Boolean)
              .join(' ');

            return (
              <div key={col.key} className={cellClasses} role="cell">
                {col.render(item)}
              </div>
            );
          })}
        </div>
      </div>
    );
  };

  // --- Render body ---
  const renderBody = () => {
    if (data.length === 0) {
      if (emptyState) return emptyState;
      return (
        <div className="data-table-empty" role="row">
          <span role="cell">{emptyMessage ?? t('ui.dataTable.noData')}</span>
        </div>
      );
    }

    return (
      <div className="data-table-body" role="rowgroup">
        {data.map((item: T) => renderRow(item))}
      </div>
    );
  };

  // When maxHeight is specified, only the body scrolls - header stays fixed above
  if (maxHeight) {
    return (
      <div
        ref={containerRef}
        className={containerClasses}
        role="table"
        onScroll={(e: React.UIEvent<HTMLDivElement>) => {
          const container = e.currentTarget;
          if (container.scrollLeft === 0) return;
          const active = document.activeElement;
          if (
            active instanceof HTMLElement &&
            active.classList.contains('data-table-resize-handle') &&
            container.contains(active)
          ) {
            showEdge(active);
          }
        }}
      >
        {renderHeader()}
        <CustomScrollbar maxHeight={maxHeight} paddingMode="none" className={scrollClassName}>
          <div
            ref={bodyScrollRef}
            className="data-table-scroll-wrapper"
            onScroll={(e: React.UIEvent<HTMLDivElement>) =>
              syncHeaderScroll(e.currentTarget.scrollLeft)
            }
          >
            {renderBody()}
          </div>
        </CustomScrollbar>
      </div>
    );
  }

  return (
    <div ref={containerRef} className={containerClasses} role="table">
      <div className="data-table-scroll-wrapper">
        {renderHeader()}
        {renderBody()}
      </div>
    </div>
  );
}

// forwardRef wrapper that preserves generic type parameter
export const DataTable = forwardRef(DataTableInner) as <T>(
  props: DataTableProps<T> & { ref?: React.Ref<DataTableHandle> }
) => React.ReactElement | null;
