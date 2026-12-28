// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { formatBytes, formatPercent } from '@utils/formatters';
import type { ChartLegendProps } from './types';

const ChartLegend: React.FC<ChartLegendProps> = React.memo(({ items }) => {
  return (
    <div className="data-side">
      <CustomScrollbar
        maxHeight="100%"
        paddingMode="none"
        radius="none"
        className="legend-scroll csb--flow"
      >
        <div className="legend-list divided-list">
          {/* Two games can share a title, so a row is keyed by its place in the list, never its label. */}
          {items.map((item, index) => (
            <div key={index} className={`legend-item ${item.colorClassName ?? ''}`}>
              <div className="legend-row">
                <div className="legend-label">
                  <span className="legend-dot" />
                  <span className="legend-name">{item.label}</span>
                </div>
                <div className="legend-figures">
                  <span className="legend-bytes">{item.valueLabel ?? formatBytes(item.value)}</span>
                  <span className="legend-value">{formatPercent(item.percentage)}</span>
                </div>
              </div>
              {/* The row's share of the whole, drawn under it; the percent beside it says the same
                  number, so the bar is hidden from screen readers. A row that measured something
                  keeps a sliver, so a fraction of a percent still draws. */}
              <div className="legend-meter" aria-hidden="true">
                <div
                  className="legend-meter-fill"
                  style={
                    {
                      '--progress-width': `${item.percentage > 0 ? Math.max(item.percentage, 0.5) : 0}%`
                    } as React.CSSProperties
                  }
                />
              </div>
            </div>
          ))}
        </div>
      </CustomScrollbar>
    </div>
  );
});

ChartLegend.displayName = 'ChartLegend';

export default ChartLegend;
