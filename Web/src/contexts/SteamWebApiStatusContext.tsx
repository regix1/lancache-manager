// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { type ReactNode } from 'react';
import { useSteamWebApiStatusState } from '@hooks/useSteamWebApiStatus';
import { SteamWebApiStatusContext } from './SteamWebApiStatusContext.types';

interface SteamWebApiStatusProviderProps {
  children: ReactNode;
}

export const SteamWebApiStatusProvider: React.FC<SteamWebApiStatusProviderProps> = ({
  children
}) => {
  const steamWebApiStatus = useSteamWebApiStatusState();

  return (
    <SteamWebApiStatusContext.Provider value={steamWebApiStatus}>
      {children}
    </SteamWebApiStatusContext.Provider>
  );
};
