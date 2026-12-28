// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface UnknownServiceIconProps {
  size?: number;
  className?: string;
  style?: React.CSSProperties;
}

export const UnknownServiceIcon: React.FC<UnknownServiceIconProps> = ({
  size = 48,
  className = '',
  style = {}
}) => (
  <svg
    viewBox="0 0 512 512"
    width={size}
    height={size}
    className={className}
    style={style}
    xmlns="http://www.w3.org/2000/svg"
  >
    <g fill="currentColor">
      <path d="m256.004 382.75c-23.99 0-43.438-19.448-43.438-43.438v-18.425c0-42.876 26.999-81.228 67.185-95.436 30.227-10.688 49.705-40.581 47.364-72.693-2.564-35.163-31.033-63.417-66.222-65.721-37.221-2.459-70.382 24.422-75.507 61.148-.458 3.283-.69 6.648-.69 10.001 0 23.99-19.448 43.438-43.438 43.438s-43.438-19.448-43.438-43.438c0-7.354.513-14.758 1.524-22.006 11.38-81.566 84.834-141.243 167.224-135.835 78.216 5.122 141.496 67.93 147.194 146.096 5.178 71.044-38.02 137.215-105.051 160.917-5.544 1.96-9.269 7.397-9.269 13.529v18.425c0 23.99-19.448 43.438-43.438 43.438z" />
      <path d="m256.004 512c-23.99 0-43.438-19.448-43.438-43.438v-.36c0-23.99 19.448-43.438 43.438-43.438s43.438 19.448 43.438 43.438v.36c0 23.99-19.448 43.438-43.438 43.438z" />
    </g>
  </svg>
);
