// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import PaneHeader from '@components/common/PaneHeader';
import { LoadingState } from '@components/ui/ManagerCard';

interface PaneSkeletonProps {
  /** How many lines the header of the pane that replaces it shows under its title. */
  lines: number;
}

/**
 * A detail pane that is still loading: its header band drawn with bars, so the loaded pane's name
 * and lines land where the bars were, then placeholder fields.
 */
const PaneSkeleton: React.FC<PaneSkeletonProps> = ({ lines }) => (
  <>
    <PaneHeader
      title={<span className="text-skeleton skeleton-shimmer w-48" aria-hidden="true" />}
      lines={Array.from({ length: lines }, (_, index: number) => (
        <span
          key={index}
          className={`text-skeleton skeleton-shimmer ${index === 0 ? 'w-64' : 'w-40'}`}
          aria-hidden="true"
        />
      ))}
    />
    <div className="pane-body">
      <LoadingState shape="fields" />
    </div>
  </>
);

export default PaneSkeleton;
