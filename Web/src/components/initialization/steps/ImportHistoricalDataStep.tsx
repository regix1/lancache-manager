// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { HardDrive } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { DatabaseImportForm } from '@components/features/management/data/DatabaseImportForm';
import { StepHeader } from '@components/initialization/StepHeader';
import { IMPORT_CANCELED_STAGE_KEY, type ImportResult } from '@/types/migration';

interface ImportHistoricalDataStepProps {
  onComplete: () => void;
  onSkip: () => void;
}

export const ImportHistoricalDataStep: React.FC<ImportHistoricalDataStepProps> = ({
  onComplete,
  onSkip
}) => {
  const { t } = useTranslation();

  const handleImportComplete = (result: ImportResult) => {
    // A canceled import can be tried again here.
    if (result.stageKey === IMPORT_CANCELED_STAGE_KEY) return;
    setTimeout(() => onComplete(), 2000);
  };

  return (
    <div className="space-y-4">
      <StepHeader
        icon={<HardDrive className="w-7 h-7 icon-info" />}
        iconBackground="bg-themed-info"
        title={t('initialization.importHistorical.title')}
        description={t('initialization.importHistorical.subtitle')}
      />

      <DatabaseImportForm
        onImportComplete={handleImportComplete}
        onSkip={onSkip}
        showSkipButton={true}
      />
    </div>
  );
};
