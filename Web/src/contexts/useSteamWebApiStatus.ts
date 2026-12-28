// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { SteamWebApiStatusContext } from './SteamWebApiStatusContext.types';
import { createContextHook } from './createContextHook';

export const useSteamWebApiStatus = createContextHook(
  SteamWebApiStatusContext,
  'useSteamWebApiStatus'
);
