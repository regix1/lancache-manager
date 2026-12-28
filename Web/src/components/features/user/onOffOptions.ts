// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { ComponentProps } from 'react';
import type { TFunction } from 'i18next';
import type { ToggleSwitch } from '@components/ui/ToggleSwitch';

export const getOnOffOptions = (t: TFunction): ComponentProps<typeof ToggleSwitch>['options'] => [
  { value: 'off', label: t('common.off') },
  { value: 'on', label: t('common.on'), activeColor: 'success' }
];
