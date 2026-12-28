// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { ReactNode, Ref } from 'react';

interface StepHeaderProps {
  /** Icon element, already sized and colored by the caller, e.g. `<CheckCircle className="w-7 h-7 icon-success" />`. */
  icon: ReactNode;
  /** Circle fill class, e.g. `bg-themed-info`. Six real values across the setup steps. */
  iconBackground: string;
  title: string;
  description: string;
  /**
   * Lets a caller that swaps steps inside one dialog move keyboard focus to the new heading, so a
   * screen reader announces where the person landed. The heading only joins the focus sequence
   * programmatically; it is never a tab stop.
   */
  headingRef?: Ref<HTMLHeadingElement>;
}

/**
 * Centered icon-circle + heading + description block that opens every setup wizard step.
 */
export const StepHeader: React.FC<StepHeaderProps> = ({
  icon,
  iconBackground,
  title,
  description,
  headingRef
}) => (
  <div className="flex flex-col items-center text-center">
    <div
      className={`w-14 h-14 rounded-full flex items-center justify-center mb-3 ${iconBackground}`}
    >
      {icon}
    </div>
    <h3
      ref={headingRef}
      tabIndex={headingRef ? -1 : undefined}
      className="text-lg font-semibold text-themed-primary mb-1"
    >
      {title}
    </h3>
    <p className="text-sm text-themed-secondary max-w-md">{description}</p>
  </div>
);
