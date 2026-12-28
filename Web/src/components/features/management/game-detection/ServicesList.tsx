// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import ServiceCard from './ServiceCard';
import CacheEntityList from './CacheEntityList';
import type { ServiceCacheInfo, CacheEntityVariant, DatasourceInfo } from '../../../../types';
import type { SelectionAdapter } from '@hooks/useSelectionSet';

interface ServicesListProps {
  services: ServiceCacheInfo[];
  isAdmin: boolean;
  diskActionBlocked: boolean;
  datasourceConfigs: readonly DatasourceInfo[];
  onRemoveService: (service: ServiceCacheInfo) => void;
  variant?: CacheEntityVariant;
  /**
   * Optional client-only multi-select surface, forwarded straight to
   * CacheEntityList. Keyed on `service_name` (the list's item key). Absent =
   * no checkboxes / no select-all (behavior identical to today).
   */
  selection?: SelectionAdapter;
}

const filterAndSortServices = (services: ServiceCacheInfo[], searchQuery: string) => {
  const query = searchQuery.toLowerCase();
  const filtered = services.filter((service) => service.service_name.toLowerCase().includes(query));

  filtered.sort((a, b) =>
    a.service_name.localeCompare(b.service_name, undefined, { sensitivity: 'base' })
  );

  return filtered;
};

const ServicesList: React.FC<ServicesListProps> = ({
  services,
  isAdmin,
  diskActionBlocked,
  datasourceConfigs,
  onRemoveService,
  variant = 'active',
  selection
}) => {
  const { t } = useTranslation();
  return (
    <CacheEntityList
      items={services}
      searchPlaceholder={t('management.gameDetection.placeholders.searchServices')}
      getEmptyMessage={(query) => t('management.gameDetection.noServicesMatching', { query })}
      itemLabel={t('management.gameDetection.servicesLabel')}
      getItemKey={(service) => service.service_name}
      filterAndSortItems={filterAndSortServices}
      selection={selection}
      renderItem={(service, state) => (
        <ServiceCard
          service={service}
          isExpanded={state.isExpanded}
          isAdmin={isAdmin}
          diskActionBlocked={diskActionBlocked}
          datasourceConfigs={datasourceConfigs}
          onToggleDetails={state.onToggleDetails}
          onRemove={onRemoveService}
          variant={variant}
          selectable={state.selectable}
          selected={state.selected}
          onSelectToggle={state.onSelectToggle}
        />
      )}
    />
  );
};

export default ServicesList;
