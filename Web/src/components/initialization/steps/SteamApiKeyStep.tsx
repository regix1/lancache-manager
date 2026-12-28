// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { Key, ExternalLink, CheckCircle, XCircle, Shield } from 'lucide-react';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import FormField from '@components/ui/FormField';
import { StepHeader } from '@components/initialization/StepHeader';
import { SignInReason } from '@components/initialization/SignInReason';
import { storage } from '@utils/storage';
import { useSteamApiKey } from '@hooks/useSteamApiKey';

interface SteamApiKeyStepProps {
  onComplete: () => void;
}

export const SteamApiKeyStep: React.FC<SteamApiKeyStepProps> = ({ onComplete }) => {
  const { t } = useTranslation();

  const {
    canManage,
    ownershipReason,
    refresh,
    apiKey,
    setApiKey,
    testing,
    saving,
    testResult,
    handleTest,
    handleSave,
    resetTestResult
  } = useSteamApiKey({
    onSaveSuccess: onComplete
  });

  // The key lives only in this component's state until it is saved, and the server never sends it
  // back: the status endpoint answers with a boolean. Earlier versions kept it in browser storage
  // to refill the field, which left it readable in plaintext by anything with page or profile
  // access long after setup finished, so clear whatever those versions left behind.
  useEffect(() => {
    storage.removeItem('steamApiKey');
  }, []);

  return (
    <div className="space-y-5">
      {ownershipReason && <SignInReason reason={ownershipReason} onRetry={() => refresh()} />}
      <StepHeader
        icon={<Key className="w-7 h-7 icon-primary" />}
        iconBackground="bg-themed-primary-subtle"
        title={t('initialization.steamWebApiKey.title')}
        description={t('initialization.steamWebApiKey.subtitle')}
      />

      {/* Instructions */}
      <div className="p-4 rounded-lg bg-themed-tertiary">
        <p className="text-sm font-medium text-themed-primary mb-2">
          {t('initialization.steamWebApiKey.howToGet')}
        </p>
        <ol className="text-sm text-themed-secondary space-y-1.5 list-decimal list-inside">
          <li>
            {t('initialization.steamWebApiKey.step1')}{' '}
            <a
              href="https://steamcommunity.com/dev/apikey"
              target="_blank"
              rel="noopener noreferrer"
              className="inline-flex items-center gap-1 text-themed-accent hover:underline"
            >
              steamcommunity.com/dev/apikey
              <ExternalLink className="w-3 h-3" />
            </a>
          </li>
          <li>{t('initialization.steamWebApiKey.step2')}</li>
          <li>{t('initialization.steamWebApiKey.step3')}</li>
          <li>{t('initialization.steamWebApiKey.step4')}</li>
        </ol>
      </div>

      {/* API Key Input */}
      <div>
        <FormField label={t('initialization.steamWebApiKey.label')}>
          {(field) => (
            <input
              {...noAutofill}
              {...field}
              type="password"
              value={apiKey}
              onChange={(e) => {
                setApiKey(e.target.value);
                resetTestResult();
              }}
              placeholder={t('initialization.steamWebApiKey.placeholder')}
              className="themed-input setup-input"
              disabled={!canManage}
            />
          )}
        </FormField>
      </div>

      {/* Test Result */}
      {testResult && (
        <Alert
          color={testResult.valid ? 'success' : 'error'}
          icon={
            testResult.valid ? <CheckCircle className="w-4 h-4" /> : <XCircle className="w-4 h-4" />
          }
          title={testResult.title}
        >
          {testResult.message}
        </Alert>
      )}

      {/* Security Note */}
      <div className="flex items-start gap-2 text-xs text-themed-muted">
        <Shield className="w-4 h-4 flex-shrink-0 mt-0.5 icon-success" />
        <p>{t('initialization.steamWebApiKey.securityNote')}</p>
      </div>

      {/* Action Buttons */}
      <div className="setup-actions pt-2">
        <Button
          variant="default"
          onClick={() => handleTest(t('initialization.steamWebApiKey.pleaseEnter'))}
          loading={testing}
          disabled={!canManage || !apiKey.trim() || saving}
          className="flex-1"
        >
          {t('initialization.steamWebApiKey.testConnection')}
        </Button>

        <Button
          variant="filled"
          color="primary"
          onClick={() => handleSave(t('initialization.steamWebApiKey.pleaseEnter'))}
          loading={saving}
          disabled={!canManage || !apiKey.trim() || testing || !testResult?.valid}
          className="flex-1"
        >
          {t('initialization.steamWebApiKey.saveAndContinue')}
        </Button>
      </div>
    </div>
  );
};
