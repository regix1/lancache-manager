// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useTranslation } from 'react-i18next';
import Badge from '@components/ui/Badge';

interface EvictedBadgeProps {
  className?: string;
}

export default function EvictedBadge({ className }: EvictedBadgeProps) {
  const { t } = useTranslation();
  return (
    <Badge variant="error" className={className}>
      {t('common.evicted')}
    </Badge>
  );
}
