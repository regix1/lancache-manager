// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContextHook } from '../createContextHook';
import { SpeedContext } from './SpeedContext.types';

export const useSpeed = createContextHook(SpeedContext, 'useSpeed');
