// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface EAIconProps {
  size?: number;
  className?: string;
  style?: React.CSSProperties;
}

// Letters from the simple-icons package, version 16.42.0, slug `ea`, license CC0-1.0, scaled into a
// plain circle. Trademark of Electronic Arts.
export const EAIcon: React.FC<EAIconProps> = ({ size = 24, className = '', style = {} }) => (
  <svg
    viewBox="0 0 24 24"
    xmlns="http://www.w3.org/2000/svg"
    width={size}
    height={size}
    className={className}
    style={style}
    fill="currentColor"
  >
    <path
      fillRule="evenodd"
      d="M12 0a12 12 0 1 0 0 24 12 12 0 0 0 0-24zM15.415 7.263l-4.212 6.663H6.608l1.072 -1.634h2.859l1.047 -1.659H5.204L4.156 12.292h1.532L3.595 15.561h8.578l3.242 -5.158 1.174 1.89h-0.996l-1.047 1.634h3.089l1.047 1.634H20.649zm-8.144 0.076L6.224 8.998l6.765 -0.025 1.047 -1.634z"
    />
  </svg>
);
