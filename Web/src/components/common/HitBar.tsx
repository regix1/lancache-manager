// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

interface HitBarProps {
  /** Share of the download served from cache, 0 to 100. */
  hitPercent: number;
  /** The percent text beside the bar, already translated by the caller. */
  label: string;
}

/**
 * A download's cache-hit share: a thin track filled to `hitPercent`, with the caller's percent text
 * beside it. A hit share is not progress, so it carries no progressbar role.
 */
export function HitBar({ hitPercent, label }: HitBarProps) {
  return (
    <div className="flex items-center gap-2 min-w-0">
      <div className="hit-bar">
        <div
          className="hit-bar__fill"
          style={{ '--progress-width': `${hitPercent}%` } as React.CSSProperties}
        />
      </div>
      <span className="text-themed-primary tabular-nums">{label}</span>
    </div>
  );
}
