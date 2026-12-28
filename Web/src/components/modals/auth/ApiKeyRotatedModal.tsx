// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Key } from 'lucide-react';
import { Modal } from '@components/ui/Modal';
import { Button } from '@components/ui/Button';
import { Alert } from '@components/ui/Alert';
import { useCopyFeedback } from '@hooks/useCopyFeedback';
import { copyText } from '@utils/clipboard';

interface ApiKeyRotatedModalProps {
  opened: boolean;
  /**
   * Held by the caller from the rotation's answer and shown straight from there. Nothing can ask for
   * it again: the request that produced it ended every session it could, the caller's own included,
   * so this dialog is the only place the new key ever appears.
   */
  apiKey: string;
  /**
   * i18n key from the rotation's answer when saved logins, other accounts or sessions were kept,
   * else null.
   */
  stageKey: string | null;
  onClose: () => void;
}

/**
 * The one showing of a freshly rotated API key. Closing it is the point of no return for whoever did
 * not copy the key, which is why the copy control sits next to it and the warning sits above it.
 */
export const ApiKeyRotatedModal: React.FC<ApiKeyRotatedModalProps> = ({
  opened,
  apiKey,
  stageKey,
  onClose
}) => {
  const { t } = useTranslation();
  const [copied, markCopied] = useCopyFeedback(false);
  const [copyFailed, setCopyFailed] = useState(false);

  const handleCopy = async () => {
    // Says which of the two happened. A button that reports nothing on a page where the clipboard
    // API is absent, which is every phone reaching this over plain http, reads as a dead control
    // and this is the one showing of the key.
    const ok = await copyText(apiKey);
    setCopyFailed(!ok);
    if (ok) {
      markCopied(true);
    }
  };

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      title={
        <div className="flex items-center space-x-3">
          <Key className="w-6 h-6 text-themed-warning" />
          <span>{t('management.auth.rotatedModal.title')}</span>
        </div>
      }
    >
      <div className="space-y-4">
        <Alert color="warning">
          {t(
            stageKey === 'management.auth.rotatedModal.sessionsKept'
              ? 'management.auth.rotatedModal.messageSessionsKept'
              : 'management.auth.rotatedModal.message'
          )}
        </Alert>

        {stageKey && <Alert color="error">{t(stageKey)}</Alert>}

        <code className="well-surface rotated-api-key">{apiKey}</code>

        {copyFailed && <Alert color="error">{t('management.auth.rotatedModal.copyFailed')}</Alert>}

        <div className="flex flex-col-reverse sm:flex-row justify-end gap-3 pt-2">
          <Button variant="default" onClick={onClose} className="w-full sm:w-auto">
            {t('common.close')}
          </Button>
          <Button
            variant="filled"
            color="secondary"
            onClick={handleCopy}
            className="w-full sm:w-auto"
          >
            <span className="copy-button-label">
              <span>{copied ? t('management.auth.rotatedModal.copied') : t('common.copy')}</span>
              <span aria-hidden="true">{t('management.auth.rotatedModal.copied')}</span>
            </span>
          </Button>
        </div>
      </div>
    </Modal>
  );
};
