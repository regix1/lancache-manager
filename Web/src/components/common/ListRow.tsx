// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { ChevronRight } from 'lucide-react';
import { Tooltip } from '@components/ui/Tooltip';
import { useIsDesktop } from '@hooks/useMediaQuery';

interface ListRowProps {
  /** A StatusDot, or a muted 16 px icon for the pinned entries. */
  lead: React.ReactNode;
  title: string;
  /** Muted word after the title, such as "you". */
  aside?: string;
  /** A rule or value word at the right end of the title line. */
  trailing?: string;
  /** One muted line under the title; null renders no line element. */
  line: React.ReactNode | null;
  selected: boolean;
  /** The pinned settings entries, which read quieter than the people below them. */
  quiet?: boolean;
  /** A disabled account, drawn grayed out and still pickable so it can be enabled again. */
  dimmed?: boolean;
  /**
   * A control drawn over the row's lead column, outside the row button so its click does not pick
   * the row. A row with one passes `lead={null}`, which leaves that column empty for it.
   */
  check?: React.ReactNode;
  onSelect: () => void;
}

/** One pickable row of a split-view list: the whole row is the button. */
const ListRow: React.FC<ListRowProps> = ({
  lead,
  title,
  aside,
  trailing,
  line,
  selected,
  quiet = false,
  dimmed = false,
  check,
  onSelect
}) => {
  const isDesktop = useIsDesktop();
  return (
    <li>
      {check !== undefined && <span className="list-row-check">{check}</span>}
      <button
        type="button"
        className={`list-row${quiet ? ' list-row--quiet' : ''}${dimmed ? ' list-row--dimmed' : ''}`}
        aria-current={selected ? 'true' : undefined}
        onClick={onSelect}
      >
        <span className="list-row__lead">{lead}</span>
        <span className="list-row__body">
          <span className="list-row__title-line">
            {/* Under 1024 px a tap on the row also opens the pane and hides the list, so a tap
                tooltip would stay over the pane; the pane header prints the full name there. */}
            {isDesktop ? (
              <Tooltip content={title} className="block min-w-0">
                <span className={quiet ? 'list-row__title--quiet' : 'mgmt-row__title'}>
                  {title}
                </span>
              </Tooltip>
            ) : (
              <span className={quiet ? 'list-row__title--quiet' : 'mgmt-row__title'}>{title}</span>
            )}
            {aside !== undefined && <span className="list-row__aside">{aside}</span>}
            {trailing !== undefined && (
              <span className="ml-auto text-themed-secondary">{trailing}</span>
            )}
          </span>
          {line !== null && <span className="list-row__line">{line}</span>}
        </span>
        <ChevronRight className="list-row__chevron" aria-hidden="true" />
      </button>
    </li>
  );
};

export default ListRow;
