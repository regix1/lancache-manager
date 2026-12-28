// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { ConfigContext } from './ConfigContext.types';
import { createContextHook } from './createContextHook';

export const useConfig = createContextHook(ConfigContext, 'useConfig');
