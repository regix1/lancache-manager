// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { TabPanel } from '@components/features/management/TabPanel';
import ThemeManager from '../theme/ThemeManager';

interface PreferencesSectionProps {
  isAdmin: boolean;
}

const PreferencesSection: React.FC<PreferencesSectionProps> = ({ isAdmin }) => {
  return (
    <TabPanel tabId="preferences">
      <ThemeManager isAdmin={isAdmin} />
    </TabPanel>
  );
};

export default PreferencesSection;
