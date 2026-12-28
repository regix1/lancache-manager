// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface WsusIconProps {
  size?: number;
  className?: string;
  style?: React.CSSProperties;
}

// Path from the simple-icons package, version 12.4.0, slug `windows10`, license CC0-1.0. Version
// 13.0.0 removed it after a notice from Microsoft. Trademark of Microsoft.
export const WsusIcon: React.FC<WsusIconProps> = ({ size = 24, className = '', style = {} }) => (
  <svg
    viewBox="0 0 24 24"
    xmlns="http://www.w3.org/2000/svg"
    width={size}
    height={size}
    className={className}
    style={style}
    fill="currentColor"
  >
    <path d="M0 3.449L9.75 2.1v9.451H0m10.949-9.602L24 0v11.4H10.949M0 12.6h9.75v9.451L0 20.699M10.949 12.6H24V24l-12.9-1.801" />
  </svg>
);
