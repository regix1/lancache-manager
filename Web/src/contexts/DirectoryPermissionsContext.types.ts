// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

export interface DirectoryPermissions {
  logsReadOnly: boolean;
  cacheReadOnly: boolean;
  logsDiskFull: boolean;
  cacheDiskFull: boolean;
  logsExist: boolean;
  cacheExist: boolean;
  cacheWritable: boolean;
  logsWritable: boolean;
  cachePath: string;
  logsPath: string;
  dockerSocketAvailable: boolean;
  checkingPermissions: boolean;
  timedOut: boolean;
  error: string | null;
  reload: () => Promise<void>;
}

export const DirectoryPermissionsContext = createContext<DirectoryPermissions | undefined>(
  undefined
);
