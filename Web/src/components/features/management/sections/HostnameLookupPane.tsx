// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import PaneHeader from '@components/common/PaneHeader';
import PaneSection from '@components/common/PaneSection';
import PaneSettingRow from '@components/common/PaneSettingRow';
import SaveBar from '@components/common/SaveBar';
import { Alert } from '@components/ui/Alert';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { HelpPopover } from '@components/ui/HelpPopover';
import { LoadingState } from '@components/ui/ManagerCard';
import { TextInput } from '@components/ui/TextInput';
import { ToggleSwitch } from '@components/ui/ToggleSwitch';
import { withoutSent } from '@components/features/user/draftEdits';
import { getOnOffOptions } from '@components/features/user/onOffOptions';
import { useClientHostnames } from '@contexts/useClientHostnames';
import { useSaveFailure } from '@hooks/useSaveFailure';
import { noAutofill } from '@utils/autofill';
import { getClientHostnameReasonKey } from '@utils/clientHostnameReason';
import { getChangeErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith } from '@utils/failureAttempt';

// Everything in the pane is written by its one Save button, so the controls hold their own state
// until then and the bar is the single place a save is reported.
interface HostnameForm {
  enabled: boolean;
  guestAccess: boolean;
  routerLookup: boolean;
  dockerLookup: boolean;
  resolver: string;
}

// The form field each switch writes, and the key prefix of the strings that name it on screen.
const HOSTNAME_SWITCHES = [
  { key: 'enabled', label: 'toggle' },
  { key: 'guestAccess', label: 'guestAccess' },
  { key: 'routerLookup', label: 'routerLookup' },
  { key: 'dockerLookup', label: 'dockerLookup' }
] as const;

interface HostnameLookupPaneProps {
  mockMode: boolean;
  /** The addresses could not be read, so nobody knows the two numbers below. */
  addressesUnread: boolean;
  /** Addresses without a nickname, and how many of them a lookup has named. */
  unnamedCount: number;
  namedCount: number;
  onSuccess: (message: string) => void;
}

/** Hostname lookup for the whole install: on or off, where to look, and who sees the names. */
const HostnameLookupPane: React.FC<HostnameLookupPaneProps> = ({
  mockMode,
  addressesUnread,
  unnamedCount,
  namedCount,
  onSuccess
}) => {
  const { t } = useTranslation();
  const {
    enabled: hostnamesEnabled,
    loading: hostnamesLoading,
    loaded: hostnamesLoaded,
    error: hostnamesError,
    refreshHostnames,
    setEnabled: setHostnamesEnabled,
    reason: hostnamesReason,
    settings: hostnameSettings,
    setSettings: setHostnameSettings
  } = useClientHostnames();
  const hostnamesReasonKey = getClientHostnameReasonKey(hostnamesReason);

  const [savingHostnames, setSavingHostnames] = useState(false);
  const savingHostnamesRef = useRef(false);
  // The i18n key of the part the last save did not write, or null. An `unanswered` save may still be
  // stored, so its box does not show the key.
  const [saveFailure, setSaveFailure] = useSaveFailure<{
    key: string;
    detail: string | null;
    unanswered: boolean;
    attempt: number;
  }>((failed: { key: string; detail: string | null; unanswered: boolean }) => ({
    title: t(failed.unanswered ? 'management.sections.clients.list.hostnameLookup' : failed.key),
    reason: failed.detail
  }));
  const stored = useMemo<HostnameForm>(
    () => ({
      enabled: hostnamesEnabled,
      guestAccess: hostnameSettings.guestAccess,
      routerLookup: hostnameSettings.routerLookup,
      dockerLookup: hostnameSettings.dockerLookup,
      resolver: hostnameSettings.resolver ?? ''
    }),
    [hostnamesEnabled, hostnameSettings]
  );
  // Only the fields the user edited wait here, drawn on top of the stored values. Typing survives a
  // change from another browser, and an untouched field takes the new value instead of Save writing
  // the old one back, since Save sends every field.
  const [draft, setDraft] = useState<Partial<HostnameForm>>({});
  const hostnameForm = useMemo<HostnameForm>(() => ({ ...stored, ...draft }), [stored, draft]);

  // An edit that equals the stored value is no change, so it leaves the draft. While Save runs it
  // stays: a value put back meanwhile must still differ from the sent one once that is stored.
  // Runs again when the save ends.
  useEffect(() => {
    if (savingHostnames) return;
    setDraft((previous: Partial<HostnameForm>) => {
      const keys = Object.keys(previous) as (keyof HostnameForm)[];
      const matched = keys.filter((key: keyof HostnameForm) => previous[key] === stored[key]);
      if (matched.length === 0) return previous;
      const rest = { ...previous };
      for (const key of matched) delete rest[key];
      return rest;
    });
  }, [stored, draft, savingHostnames]);

  // Nothing is written until Save, so the pane needs to know whether anything is waiting.
  const hostnamesChanged =
    hostnameForm.enabled !== stored.enabled ||
    hostnameForm.guestAccess !== stored.guestAccess ||
    hostnameForm.routerLookup !== stored.routerLookup ||
    hostnameForm.dockerLookup !== stored.dockerLookup ||
    hostnameForm.resolver.trim() !== stored.resolver;

  // The server's push showed the change as stored, so the failure has nothing left to say.
  if (saveFailure?.unanswered && !hostnamesChanged) setSaveFailure(null);

  // Written on demand rather than on every keystroke: the address is only usable once it is whole,
  // and each save clears every remembered name and re-asks the network.
  const handleHostnamesSave = useCallback(async () => {
    if (mockMode || savingHostnamesRef.current) return;
    savingHostnamesRef.current = true;
    setSavingHostnames(true);
    let settingsWritten = false;
    // A field edited again while the save runs stays a change.
    const dropSent = (keys: readonly (keyof HostnameForm)[]): void =>
      setDraft((previous: Partial<HostnameForm>) =>
        keys.reduce(
          (rest: Partial<HostnameForm>, key: keyof HostnameForm) =>
            withoutSent(rest, key, hostnameForm[key]),
          previous
        )
      );
    try {
      // The servers to ask are written before the lookup is switched on, so the first queries the
      // toggle sets off already go where the admin just said they should.
      settingsWritten = await setHostnameSettings({
        resolver: hostnameForm.resolver.trim(),
        guestAccess: hostnameForm.guestAccess,
        routerLookup: hostnameForm.routerLookup,
        dockerLookup: hostnameForm.dockerLookup
      });
      if (settingsWritten) dropSent(['resolver', 'guestAccess', 'routerLookup', 'dockerLookup']);
      // Mock mode turned on while the save ran refuses the write still to come, so the form is not
      // all saved and the save says which part was not.
      let saved = settingsWritten;
      if (saved && hostnameForm.enabled !== hostnamesEnabled) {
        saved = await setHostnamesEnabled(hostnameForm.enabled);
      }
      if (saved) {
        dropSent(['enabled']);
        // The last failure stayed on screen until this save answered.
        setSaveFailure(null);
        onSuccess(t('management.sections.clients.hostnames.settingsSaved'));
      } else if (settingsWritten) {
        setSaveFailure(
          failedWith({
            key: 'management.sections.clients.hostnames.switchNotSaved',
            detail: null,
            unanswered: false
          })
        );
      } else {
        setSaveFailure(
          failedWith({
            key: 'management.sections.clients.hostnames.saveFailed',
            detail: null,
            unanswered: false
          })
        );
      }
    } catch (err: unknown) {
      setSaveFailure(
        failedWith({
          key: settingsWritten
            ? 'management.sections.clients.hostnames.switchNotSaved'
            : 'management.sections.clients.hostnames.saveFailed',
          detail: getChangeErrorMessage(err),
          unanswered: isUnansweredError(err)
        })
      );
    } finally {
      savingHostnamesRef.current = false;
      setSavingHostnames(false);
    }
  }, [
    mockMode,
    setHostnameSettings,
    setHostnamesEnabled,
    setSaveFailure,
    hostnameForm,
    hostnamesEnabled,
    onSuccess,
    t
  ]);

  const form = (
    <>
      <p
        className={`flex items-center gap-2 text-sm text-themed-secondary${
          addressesUnread ? ' invisible' : ''
        }`}
      >
        <span>
          {t('management.sections.clients.hostnames.status', {
            count: namedCount,
            total: unnamedCount
          })}
        </span>
        <HelpPopover
          position="left"
          width={320}
          aria-label={t('management.sections.clients.hostnames.statusHelpLabel')}
        >
          <p>{t('management.sections.clients.hostnames.statusHelp')}</p>
        </HelpPopover>
      </p>
      {hostnamesReasonKey ? (
        <Alert color="warning" className="max-w-md">
          {t(hostnamesReasonKey)}
        </Alert>
      ) : null}
      <PaneSection title={t('management.sections.clients.hostnames.lookupTitle')}>
        {HOSTNAME_SWITCHES.map(({ key, label }) => (
          <div key={key}>
            <PaneSettingRow
              label={t(`management.sections.clients.hostnames.${label}Label`)}
              help={
                <HelpPopover
                  position="left"
                  width={320}
                  aria-label={t(`management.sections.clients.hostnames.${label}Label`)}
                >
                  <p>{t(`management.sections.clients.hostnames.${label}Help`)}</p>
                </HelpPopover>
              }
            >
              <ToggleSwitch
                size="md"
                options={getOnOffOptions(t)}
                value={hostnameForm[key] ? 'on' : 'off'}
                onChange={(value: string) =>
                  setDraft((previous) => ({ ...previous, [key]: value === 'on' }))
                }
              />
            </PaneSettingRow>
            <p className="mt-2 text-sm text-themed-muted">
              {t(`management.sections.clients.hostnames.${label}Description`)}
            </p>
          </div>
        ))}
        <div>
          <PaneSettingRow
            label={t('management.sections.clients.hostnames.resolverLabel')}
            help={
              <HelpPopover
                position="left"
                width={320}
                aria-label={t('management.sections.clients.hostnames.resolverLabel')}
              >
                <p>{t('management.sections.clients.hostnames.resolverHelp')}</p>
              </HelpPopover>
            }
          >
            <TextInput
              {...noAutofill}
              size="md"
              className="clients-field max-w-md"
              value={hostnameForm.resolver}
              onChange={(event: React.ChangeEvent<HTMLInputElement>) =>
                setDraft((previous) => ({
                  ...previous,
                  resolver: event.target.value
                }))
              }
              placeholder={t('management.sections.clients.hostnames.resolverPlaceholderShort')}
              aria-label={t('management.sections.clients.hostnames.resolverLabel')}
            />
          </PaneSettingRow>
          <p className="mt-2 text-sm text-themed-muted">
            {t('management.sections.clients.hostnames.resolverDescription')}
          </p>
        </div>
      </PaneSection>
    </>
  );

  return (
    <>
      <PaneHeader
        title={t('management.sections.clients.list.hostnameLookup')}
        lines={[t('management.sections.clients.hostnames.subtitle')]}
      />
      <div className="pane-body">
        {hostnamesError !== null && (
          // Before the first good read the form holds default values, so the box stands alone
          // rather than sitting above switches that may not match the server.
          <ErrorBlock
            title={t('management.sections.clients.hostnames.loadFailed')}
            message={hostnamesError}
            retryLabel={t('common.retry')}
            onRetry={() => refreshHostnames()}
            retrying={hostnamesLoading}
          />
        )}
        {mockMode || hostnamesLoaded
          ? form
          : hostnamesError === null && (
              <HeldHeight loading={<div className="flex flex-col gap-6">{form}</div>}>
                <div className="mb-auto">
                  <LoadingState shape="fields" rows={4} />
                </div>
              </HeldHeight>
            )}

        <SaveBar
          dirty={(hostnamesChanged || saveFailure !== null) && !mockMode}
          saving={savingHostnames}
          failure={
            saveFailure === null ? null : (
              <Alert
                color="error"
                title={saveFailure.unanswered ? undefined : t(saveFailure.key)}
                key={saveFailure.attempt}
              >
                {saveFailure.detail !== null && <p className="text-sm">{saveFailure.detail}</p>}
              </Alert>
            )
          }
          label={saveFailure === null ? t('common.save') : t('common.retry')}
          onSave={() => void handleHostnamesSave()}
        />
      </div>
    </>
  );
};

export default HostnameLookupPane;
