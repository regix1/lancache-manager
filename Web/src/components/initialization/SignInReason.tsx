// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';
import { useRetry } from '@hooks/useRetry';

interface SignInReasonProps {
  reason: string;
  /** Reads the sign-in status again; set while the reason keeps the sign-in controls disabled. */
  onRetry?: () => void | Promise<unknown>;
}

// Why nobody can sign in on a setup step or a card. A status read that failed while the connection
// stayed up brings no event that would read it again, so the person can.
export const SignInReason: React.FC<SignInReasonProps> = ({ reason, onRetry }) => {
  const { t } = useTranslation();
  const { running, retry } = useRetry(() => onRetry?.());
  return (
    <div className="flex items-center justify-between gap-3">
      <p className="text-sm text-themed-muted" role="status">
        {reason}
      </p>
      {onRetry && (
        <Button variant="default" size="sm" loading={running} onClick={retry}>
          {t('common.retry')}
        </Button>
      )}
    </div>
  );
};
