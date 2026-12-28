// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { useConfig } from '@contexts/useConfig';
import type { DatasourceInfo } from '../types';

interface DiskObjectCapability {
  available: boolean;
  /** The text a disabled disk-object action shows for why it is unavailable. */
  denialMessage: string;
}

/**
 * Fleet-wide availability of disk-level logical-object operations: per-game and per-service
 * cache removal, corruption detection/removal, and eviction removal. Every enabled datasource
 * must have one resolved cache-key scheme because cross-datasource mutations must not partially
 * succeed. Whole-cache clear never depends on this capability.
 */
export function useDiskObjectCapability(): DiskObjectCapability {
  const { config } = useConfig();
  const { t } = useTranslation();
  return useMemo<DiskObjectCapability>(() => {
    const enabled = config.dataSources.filter((datasource: DatasourceInfo) => datasource.enabled);
    const available =
      enabled.length > 0 &&
      enabled.every((datasource: DatasourceInfo) => datasource.canMapLogicalObjects === true);
    const blockedDatasource = enabled.find(
      (datasource: DatasourceInfo) => datasource.canMapLogicalObjects !== true
    );

    return {
      available,
      // With no enabled datasource there is no datasource to name. Otherwise a datasource whose
      // log folder did not answer uses the not-answering message, and any other datasource that
      // cannot map objects carries the server's reason; when all can, no message is shown.
      denialMessage:
        enabled.length === 0
          ? t('management.capability.diskObjectsUnavailable')
          : blockedDatasource?.logsNotAnswering
            ? t('management.datasources.logsNotAnswering', { datasource: blockedDatasource.name })
            : (blockedDatasource?.capabilityDenialReason ?? '')
    };
  }, [config.dataSources, t]);
}
