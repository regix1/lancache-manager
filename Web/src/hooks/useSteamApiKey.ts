// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { getErrorMessage, isUnansweredError } from '@utils/error';
import { useAuth } from '@contexts/useAuth';
import { useSteamWebApiStatus } from '@contexts/useSteamWebApiStatus';
import { getIntegrationReasonKey } from '../types';
import { useNotifications } from '@contexts/notifications';
import type { NotificationVariant, OperationStatus } from '../types/operations';

/**
 * The key is write-only. There is deliberately no way to seed the field with an existing key: the
 * server never returns one (the status endpoint answers with a boolean), and nothing keeps a copy
 * on the client, so a saved key cannot be read back by anyone, including whoever entered it.
 */
interface UseSteamApiKeyOptions {
  /** Runs after a stored save, unless a newer key was typed meanwhile: that one still needs a save. */
  onSaveSuccess?: () => void;
  /**
   * Surfaces the Test/Save lifecycle (validating/saving/valid/invalid/saved/failed) as one
   * universal-notification card, mirroring the Steam-login `generic` card on the Integrations
   * page. Opt-in because this hook is also used by the setup wizard, where the notification
   * bar is not part of the flow.
   */
  statusNotifications?: boolean;
}

interface UseSteamApiKeyResult {
  canManage: boolean;
  ownershipReason: string | null;
  /** Reads again who may change the key. */
  refresh: () => Promise<void>;
  apiKey: string;
  setApiKey: (key: string) => void;
  testing: boolean;
  saving: boolean;
  /**
   * `title` is the failed action's first line, set only when the request itself failed; a key
   * verdict, the empty-key message and a save that got no answer have none. `keyRefused` is true
   * only when a Test called this key invalid.
   */
  testResult: { valid: boolean; message: string; title?: string; keyRefused?: boolean } | null;
  handleTest: (emptyKeyMessage: string) => Promise<void>;
  handleSave: (emptyKeyMessage: string) => Promise<void>;
  resetTestResult: () => void;
  /**
   * Settles an abandoned Test as a red, auto-dismissing cancel card. Call on modal close/unmount so
   * a card left `running` by a closed modal doesn't spin forever. A running Save goes on, because
   * the server stores the key either way: its answer settles the card and rereads the status.
   */
  cancelWebApiCard: () => void;
}

export function useSteamApiKey(options: UseSteamApiKeyOptions = {}): UseSteamApiKeyResult {
  const { onSaveSuccess, statusNotifications = false } = options;
  const { t } = useTranslation();
  const { authenticationEnabled, authMode, accountId, sessionId, isLoading } = useAuth();
  const { status, loading, error, refresh } = useSteamWebApiStatus();
  const identity = JSON.stringify([authenticationEnabled, authMode, accountId, sessionId]);
  const identityRef = useRef(identity);
  identityRef.current = identity;
  const formIdentityRef = useRef(identity);
  const requestRef = useRef(0);
  const busyRef = useRef<'test' | 'save' | null>(null);
  // True once the form was closed or left during its save. The answer then neither closes nor
  // writes into a form opened since.
  const dismissedRef = useRef(false);
  const canManage =
    !isLoading &&
    formIdentityRef.current === identity &&
    (authenticationEnabled === false || (error === null && status?.canManage === true));
  // While the first read is out nothing is known yet, so no reason is given.
  const ownershipReason =
    canManage || loading
      ? null
      : !isLoading &&
          formIdentityRef.current === identity &&
          error === null &&
          status?.canManage === false
        ? t(getIntegrationReasonKey(status.ownershipReason))
        : t('errors.integration.statusUnavailable');
  const { addNotification, updateNotification, scheduleAutoDismiss } = useNotifications();

  const [apiKey, setApiKey] = useState('');
  // The field stays editable while a save runs, so its end compares the key shown with the one sent.
  const latestKeyRef = useRef(apiKey);
  latestKeyRef.current = apiKey;
  const [testing, setTesting] = useState(false);
  const [saving, setSaving] = useState(false);
  const [testResult, setTestResult] = useState<{
    valid: boolean;
    message: string;
    title?: string;
    keyRefused?: boolean;
  } | null>(null);

  // Id of the Web API key status card while a Test/Save this hook started is still live. Steam
  // Web API key actions are synchronous REST with no backend progress stream to share, so the
  // lifecycle lives in one 'generic' card updated in place; null once settled.
  const webApiCardIdRef = useRef<string | null>(null);

  useEffect(() => {
    formIdentityRef.current = identity;
    requestRef.current += 1;
    // The answer of a running Test or Save is dropped below, so its card ends here. The server may
    // have stored the key of that Save.
    if (busyRef.current === 'test') {
      settleWebApiCard('completed', t('signalr.steamWebApi.canceled'), 'warning', true);
    } else if (busyRef.current === 'save') {
      settleWebApiCard(
        'failed',
        t('modals.steamWebApi.title'),
        'error',
        false,
        t('common.errors.changeNoAnswer')
      );
    }
    busyRef.current = null;
    webApiCardIdRef.current = null;
    setApiKey('');
    setTesting(false);
    setSaving(false);
    setTestResult(null);
    return () => {
      if (busyRef.current === 'save') dismissedRef.current = true;
      else requestRef.current += 1;
    };
    // Only a changed session empties the form.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [identity]);

  const upsertWebApiCard = (message: string): void => {
    if (!statusNotifications) {
      return;
    }
    if (webApiCardIdRef.current) {
      updateNotification(webApiCardIdRef.current, { status: 'running', message });
    } else {
      webApiCardIdRef.current = addNotification({
        type: 'generic',
        status: 'running',
        message,
        details: { serviceKey: 'depotMapping' }
      });
    }
  };

  // status 'completed' + canceled:true == GRAY (cancel); 'failed' == RED;
  // plain 'completed' == green.
  const settleWebApiCard = (
    status: Extract<OperationStatus, 'completed' | 'failed'>,
    message: string,
    variant: NotificationVariant,
    canceled = false,
    error?: string
  ): void => {
    if (!statusNotifications) {
      return;
    }
    const id = webApiCardIdRef.current;
    if (!id) {
      return;
    }
    webApiCardIdRef.current = null;
    updateNotification(id, {
      status,
      message,
      error,
      details: { notificationType: variant, canceled, serviceKey: 'depotMapping' }
    });
    scheduleAutoDismiss(id);
  };

  const cancelWebApiCard = (): void => {
    if (identityRef.current !== identity) return;
    if (busyRef.current === 'save') {
      dismissedRef.current = true;
      return;
    }
    requestRef.current += 1;
    busyRef.current = null;
    setTesting(false);
    settleWebApiCard('completed', t('signalr.steamWebApi.canceled'), 'warning', true);
  };

  const handleTest = async (emptyKeyMessage: string) => {
    if (identityRef.current !== identity || !canManage || busyRef.current) return;
    if (!apiKey.trim()) {
      setTestResult({ valid: false, message: emptyKeyMessage });
      return;
    }

    setTesting(true);
    busyRef.current = 'test';
    const request = ++requestRef.current;
    const current = () => identityRef.current === identity && requestRef.current === request;
    upsertWebApiCard(t('signalr.steamWebApi.validating'));

    try {
      const data = await ApiService.testSteamApiKey(apiKey.trim());
      if (!current()) return;
      const verdict = data.valid
        ? t('management.steamWebApi.test.valid')
        : t('management.steamWebApi.test.invalid');
      setTestResult({ valid: data.valid, message: verdict, keyRefused: !data.valid });
      if (data.valid) {
        settleWebApiCard('completed', t('signalr.steamWebApi.keyValid'), 'success');
      } else {
        settleWebApiCard('failed', t('management.steamWebApi.test.invalid'), 'error');
      }
    } catch (error: unknown) {
      if (!current()) return;
      const message = getErrorMessage(error);
      setTestResult({ valid: false, title: t('signalr.steamWebApi.testFailed'), message });
      settleWebApiCard('failed', t('signalr.steamWebApi.testFailed'), 'error', false, message);
    } finally {
      if (current()) {
        busyRef.current = null;
        setTesting(false);
      }
    }
  };

  const handleSave = async (emptyKeyMessage: string) => {
    if (identityRef.current !== identity || !canManage || busyRef.current) return;
    if (!apiKey.trim()) {
      setTestResult({ valid: false, message: emptyKeyMessage });
      return;
    }

    setSaving(true);
    busyRef.current = 'save';
    dismissedRef.current = false;
    const request = ++requestRef.current;
    const current = () => identityRef.current === identity && requestRef.current === request;
    upsertWebApiCard(t('signalr.steamWebApi.saving'));

    const sentKey = apiKey.trim();
    try {
      await ApiService.saveSteamApiKey(sentKey);
      if (!current()) return;
      settleWebApiCard('completed', t('signalr.steamWebApi.keySaved'), 'success');
      if (!dismissedRef.current && latestKeyRef.current.trim() === sentKey) onSaveSuccess?.();
    } catch (error: unknown) {
      if (!current()) return;
      const noAnswer = isUnansweredError(error);
      const message = noAnswer ? t('common.errors.changeNoAnswer') : getErrorMessage(error);
      if (!dismissedRef.current) {
        setTestResult({
          valid: false,
          title: noAnswer ? undefined : t('signalr.steamWebApi.keySaveFailed'),
          message
        });
      }
      settleWebApiCard(
        'failed',
        noAnswer ? t('modals.steamWebApi.title') : t('signalr.steamWebApi.keySaveFailed'),
        'error',
        false,
        message
      );
    } finally {
      if (current()) {
        busyRef.current = null;
        setSaving(false);
        void refresh();
      }
    }
  };

  // An edit while a Test runs ends that Test: its answer is for a key no longer in the field.
  const resetTestResult = () => {
    if (testing) cancelWebApiCard();
    setTestResult(null);
  };

  return {
    canManage,
    ownershipReason,
    refresh,
    apiKey: formIdentityRef.current === identity ? apiKey : '',
    setApiKey,
    testing: formIdentityRef.current === identity && testing,
    saving: formIdentityRef.current === identity && saving,
    testResult: formIdentityRef.current === identity ? testResult : null,
    handleTest,
    handleSave,
    resetTestResult,
    cancelWebApiCard
  };
}
