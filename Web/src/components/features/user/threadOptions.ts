// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { TFunction } from 'i18next';
import type { DropdownOption } from '@components/ui/EnhancedDropdown';
import { STATIC_THREAD_VALUES } from '@components/features/prefill/hooks/prefillConstants';

export const getThreadOptions = (t: TFunction): DropdownOption[] => [
  { value: '', label: t('user.guest.prefill.maxThreads.noLimit') },
  ...STATIC_THREAD_VALUES.map((count: number) => ({
    value: String(count),
    label: t('user.guest.prefill.maxThreads.threadsCount', { count })
  }))
];
