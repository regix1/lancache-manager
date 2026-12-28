// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useContext } from 'react';
import { DirectoryPermissionsContext } from './DirectoryPermissionsContext.types';
import { createContextHook } from './createContextHook';

export const useDirectoryPermissionsContext = createContextHook(
  DirectoryPermissionsContext,
  'useDirectoryPermissionsContext'
);

/** Returns undefined outside DirectoryPermissionsProvider (e.g. Button with awaitPermissions). */
export const useOptionalDirectoryPermissionsContext = () => useContext(DirectoryPermissionsContext);
