// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface UnknownServiceIconProps {
  size?: number;
  className?: string;
  style?: React.CSSProperties;
}

// Question mark from Lucide, version 0.542.0, `circle-question-mark`, license ISC, without its
// circle.
export const UnknownServiceIcon: React.FC<UnknownServiceIconProps> = ({
  size = 48,
  className = '',
  style = {}
}) => (
  <svg
    viewBox="6 6 12 12"
    xmlns="http://www.w3.org/2000/svg"
    width={size}
    height={size}
    className={className}
    style={style}
    fill="none"
    stroke="currentColor"
    strokeWidth={2}
    strokeLinecap="round"
    strokeLinejoin="round"
  >
    <path d="M9.09 9a3 3 0 0 1 5.83 1c0 2-3 3-3 3" />
    <path d="M12 17h.01" />
  </svg>
);
