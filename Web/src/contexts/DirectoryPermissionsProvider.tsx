// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { type ReactNode } from 'react';
import { useDirectoryPermissions } from '@/hooks/useDirectoryPermissions';
import { DirectoryPermissionsContext } from './DirectoryPermissionsContext.types';

interface DirectoryPermissionsProviderProps {
  children: ReactNode;
}

export const DirectoryPermissionsProvider: React.FC<DirectoryPermissionsProviderProps> = ({
  children
}) => {
  const permissions = useDirectoryPermissions();

  return (
    <DirectoryPermissionsContext.Provider value={permissions}>
      {children}
    </DirectoryPermissionsContext.Provider>
  );
};
