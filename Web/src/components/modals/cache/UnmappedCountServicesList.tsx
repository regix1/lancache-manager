// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import Badge from '@components/ui/Badge';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { formatBytes, formatCount } from '@utils/formatters';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import type { UnmappedService } from '../../../types';

interface UnmappedCountServicesListProps {
  services: UnmappedService[];
}

const UnmappedCountServicesList: React.FC<UnmappedCountServicesListProps> = ({ services }) => {
  const { t } = useTranslation();

  return (
    <CustomScrollbar
      maxHeight="none"
      paddingMode="none"
      radius="none"
      className="unmapped-removal-count__list"
    >
      <ul>
        {services.map((service) => (
          <li
            key={service.service}
            className="flex flex-wrap items-center justify-between gap-2 py-2 text-sm"
          >
            <span className="text-themed-secondary truncate">
              {formatServiceLabel(service.service)}
            </span>
            <span className="flex flex-wrap items-center justify-end gap-2">
              <Badge variant="neutral" className="badge-count badge-count-warning tabular-nums">
                {t('management.gameDetection.unmappedFileCount', {
                  count: service.file_count,
                  formattedCount: formatCount(service.file_count)
                })}
              </Badge>
              <span className="text-themed-muted tabular-nums">
                {formatBytes(service.total_bytes)}
              </span>
            </span>
          </li>
        ))}
      </ul>
    </CustomScrollbar>
  );
};

export default UnmappedCountServicesList;
