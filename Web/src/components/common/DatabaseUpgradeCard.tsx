// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import Badge from '@components/ui/Badge';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';

interface DatabaseUpgradeCardProps {
  status: 'running' | 'failed';
  message?: string;
}

/**
 * Full-screen card shown while the server runs or stops on a startup database upgrade. Shares
 * StartupErrorCard's outer layout classes without Retry or password recovery, because an upgrade
 * either finishes on its own or waits for a container restart.
 */
const DatabaseUpgradeCard: React.FC<DatabaseUpgradeCardProps> = ({ status, message }) => {
  const { t } = useTranslation();
  const statusLabel = status === 'running' ? t('status.words.running') : t('status.words.failed');

  return (
    <div className="config-error-screen">
      <div className="config-error-card">
        <div className="flex flex-col items-center gap-2 w-full">
          <h1 className="text-lg font-semibold text-themed-primary">
            {t('app.databaseUpgrade.title')}
          </h1>
          <Badge variant={VARIANT_BY_STATUS[status]}>{statusLabel}</Badge>
        </div>
        {status === 'running' ? (
          <div role="status" className="flex flex-col items-center gap-3 w-full">
            <LoadingSpinner size="lg" inline className="text-themed-accent shrink-0" />
            <p className="text-sm text-themed-secondary">{t('app.databaseUpgrade.running')}</p>
          </div>
        ) : (
          <Alert color={VARIANT_BY_STATUS.failed} className="w-full text-left">
            <p className="text-sm">{message}</p>
          </Alert>
        )}
      </div>
    </div>
  );
};

export default DatabaseUpgradeCard;
