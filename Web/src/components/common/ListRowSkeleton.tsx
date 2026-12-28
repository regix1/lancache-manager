// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useIsDesktop } from '@hooks/useMediaQuery';

/**
 * A split-view list row that is still loading: the box of a `ListRow` with a title and one line,
 * drawn with bars, so the row that replaces it takes the same place. Not a button, so it cannot be
 * picked.
 */
const ListRowSkeleton: React.FC = () => {
  const isDesktop = useIsDesktop();
  const title = (
    <span className="mgmt-row__title">
      <span className="text-skeleton skeleton-shimmer w-32" />
    </span>
  );
  return (
    <li aria-hidden="true">
      <div className="list-row">
        <span className="list-row__lead" />
        <span className="list-row__body">
          <span className="list-row__title-line">
            {/* At 1024 px and up `ListRow` wraps its title in its tooltip's block, whose line
                height sets the title line's height. */}
            {isDesktop ? <span className="block min-w-0">{title}</span> : title}
          </span>
          <span className="list-row__line">
            <span className="text-skeleton skeleton-shimmer w-48" />
          </span>
        </span>
        <span className="list-row__chevron" />
      </div>
    </li>
  );
};

export default ListRowSkeleton;
