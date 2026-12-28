// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { useMockMode } from '@contexts/useMockMode';

interface SaveBarProps {
  dirty: boolean;
  saving: boolean;
  /** The caller's own error Alert for the last save, or null. */
  failure: React.ReactNode | null;
  label: string;
  onSave: () => void;
}

/** The footer of a form whose settings save together: the last failure, "Unsaved changes" and Save. */
const SaveBar: React.FC<SaveBarProps> = ({ dirty, saving, failure, label, onSave }) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  return (
    <div className="save-bar">
      {failure}
      <div className="save-bar__row">
        {dirty && (
          <span className="text-sm text-themed-secondary">{t('user.panes.unsavedChanges')}</span>
        )}
        <DisabledActionGate
          disabled={mockMode}
          reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
          label={label}
          className="block"
        >
          <Button
            variant="filled"
            color="primary"
            className="pane-btn"
            loading={saving}
            disabled={!dirty || mockMode}
            onClick={onSave}
          >
            {label}
          </Button>
        </DisabledActionGate>
      </div>
    </div>
  );
};

export default SaveBar;
