// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useEffect, useMemo, useRef } from 'react';
import { Key, Lock, ExternalLink, CheckCircle, XCircle } from 'lucide-react';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import FormField from '@components/ui/FormField';
import { Modal } from '@components/ui/Modal';
import { ModalScrollLayout } from '@components/ui/ModalScrollLayout';
import { useTranslation } from 'react-i18next';
import { useHeldValue } from '@hooks/useHeldValue';
import { useSteamApiKey } from '@hooks/useSteamApiKey';

interface SteamWebApiKeyModalProps {
  isOpen: boolean;
  onClose: () => void;
  onSuccess?: () => void;
  /**
   * Surfaces Test/Save as a universal-notification card (Integrations management surface
   * only). Omitted by the setup wizard so it stays notification-free.
   */
  statusNotifications?: boolean;
}

const SteamWebApiKeyModal: React.FC<SteamWebApiKeyModalProps> = ({
  isOpen,
  onClose,
  onSuccess,
  statusNotifications
}) => {
  const { t } = useTranslation();

  const {
    canManage,
    ownershipReason,
    apiKey,
    setApiKey,
    testing,
    saving,
    testResult,
    handleTest,
    handleSave,
    resetTestResult,
    cancelWebApiCard
  } = useSteamApiKey({
    statusNotifications,
    onSaveSuccess: () => {
      setApiKey('');
      resetTestResult();
      onSuccess?.();
      onClose();
    }
  });
  // Closing empties the form for the next opening; the box keeps drawing what it held until it has
  // faded out. It keeps the keyboard focus that long, so its controls do nothing in that time.
  const live = useMemo(() => ({ apiKey, testResult }), [apiKey, testResult]);
  const shown = useHeldValue(isOpen ? live : null) ?? live;

  const resultRef = useRef<HTMLDivElement>(null);

  // Unmount with a Test still live (e.g. tab switched away mid-request): settle its card as
  // canceled so it doesn't spin forever. A Save goes on and settles its own card.
  useEffect(() => {
    return () => {
      cancelWebApiCard();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    if (testResult) {
      resultRef.current?.scrollIntoView({ block: 'nearest' });
    }
  }, [testResult]);

  const handleClose = () => {
    cancelWebApiCard();
    setApiKey('');
    resetTestResult();
    onClose();
  };

  return (
    <Modal
      opened={isOpen}
      onClose={handleClose}
      bodyFlexLayout
      title={
        <div className="flex items-center gap-3">
          <div className="p-2 rounded-lg bg-info">
            <Key className="w-6 h-6 text-info" />
          </div>
          <span>{t('modals.steamWebApi.title')}</span>
        </div>
      }
      size="lg"
    >
      <ModalScrollLayout
        contentClassName="space-y-4"
        actions={
          /* Action Buttons */
          <div className="flex flex-col sm:flex-row gap-3 pt-2">
            <Button onClick={handleClose} variant="default" disabled={testing || saving}>
              {t('common.cancel')}
            </Button>

            <Button
              onClick={() => isOpen && handleTest(t('modals.steamWebApi.errors.enterKey'))}
              variant="default"
              disabled={!canManage || !shown.apiKey.trim() || saving}
              loading={testing}
              className="flex-1"
            >
              {t('modals.steamWebApi.actions.testConnection')}
            </Button>

            <Button
              onClick={() => isOpen && handleSave(t('modals.steamWebApi.errors.enterKey'))}
              variant="filled"
              color="primary"
              disabled={
                !canManage ||
                !shown.apiKey.trim() ||
                testing ||
                shown.testResult?.keyRefused === true
              }
              loading={saving}
              className="flex-1"
            >
              {t('modals.steamWebApi.actions.saveApiKey')}
            </Button>
          </div>
        }
      >
        {ownershipReason && (
          <p className="text-sm text-themed-muted" role="status">
            {ownershipReason}
          </p>
        )}
        {/* Info Section */}
        <div className="rounded-lg p-4 border bg-info border-info">
          <p className="text-sm text-themed-secondary mb-3">
            {t('modals.steamWebApi.info.description')}
          </p>

          <div className="space-y-2 text-sm text-themed-secondary">
            <p className="font-medium text-info-text">{t('modals.steamWebApi.info.stepsTitle')}</p>
            <ol className="list-decimal list-inside space-y-1 ml-2 break-words">
              <li>
                {t('modals.steamWebApi.info.step1')}{' '}
                <a
                  href="https://steamcommunity.com/dev/apikey"
                  target="_blank"
                  rel="noopener noreferrer"
                  className="inline-flex items-center gap-1 font-medium hover:underline text-info-text"
                >
                  steamcommunity.com/dev/apikey
                  <ExternalLink className="w-3 h-3" />
                </a>
              </li>
              <li>{t('modals.steamWebApi.info.step2')}</li>
              <li>
                {t('modals.steamWebApi.info.step3')}
                <ul className="list-disc list-inside ml-4 mt-1 space-y-0.5">
                  <li>{t('modals.steamWebApi.info.step3a')}</li>
                  <li>{t('modals.steamWebApi.info.step3b')}</li>
                  <li>{t('modals.steamWebApi.info.step3c')}</li>
                </ul>
              </li>
              <li>{t('modals.steamWebApi.info.step4')}</li>
            </ol>
          </div>
        </div>

        {/* API Key Input */}
        <div>
          <FormField label={t('modals.steamWebApi.labels.apiKey')}>
            {(field) => (
              <input
                {...noAutofill}
                {...field}
                type="password"
                disabled={!canManage}
                value={shown.apiKey}
                onChange={(e) => {
                  if (!isOpen) return;
                  setApiKey(e.target.value);
                  resetTestResult();
                }}
                placeholder={t('modals.steamWebApi.placeholder')}
                className="w-full px-4 py-2 rounded-lg themed-input"
              />
            )}
          </FormField>
        </div>

        {/* Security Notice */}
        <div className="flex items-start gap-2 text-xs text-themed-muted">
          <Lock className="w-4 h-4 flex-shrink-0 mt-0.5" />
          <p>{t('modals.steamWebApi.security.description')}</p>
        </div>

        {/* Test Result */}
        {shown.testResult && (
          <div ref={resultRef}>
            <Alert
              color={shown.testResult.valid ? 'success' : 'error'}
              icon={
                shown.testResult.valid ? (
                  <CheckCircle className="w-4 h-4" />
                ) : (
                  <XCircle className="w-4 h-4" />
                )
              }
              title={shown.testResult.title}
            >
              {shown.testResult.message}
            </Alert>
          </div>
        )}
      </ModalScrollLayout>
    </Modal>
  );
};

export default SteamWebApiKeyModal;
