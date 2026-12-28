// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';

interface StartupErrorCardProps {
  title: string;
  message: string;
  onRetry: () => void;
  /** A retry is running: the card stays drawn and only its Retry shows busy. */
  retrying?: boolean;
  children?: React.ReactNode;
}

/**
 * The full-screen card for a startup read that failed before the app can render (configuration,
 * setup status). It uses the shared red Alert, not ErrorBlock: the configuration screen renders
 * above AuthProvider, and neither screen has the connection banner above it.
 */
const StartupErrorCard: React.FC<StartupErrorCardProps> = ({
  title,
  message,
  onRetry,
  retrying = false,
  children
}) => {
  const { t } = useTranslation();
  return (
    <div className="config-error-screen">
      <div className="config-error-card">
        <Alert
          color="error"
          title={title}
          className="w-full text-left"
          action={
            <Button size="sm" className="pointer-target-44" onClick={onRetry} loading={retrying}>
              {t('common.retry')}
            </Button>
          }
        >
          <p className="text-sm">{message}</p>
        </Alert>
        {children}
      </div>
    </div>
  );
};

export default StartupErrorCard;
