// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useLayoutEffect, useCallback, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Brush, Bell, Database } from 'lucide-react';
import { SettingRow } from '@components/ui/SettingRow';
import { SettingSection } from '@components/ui/SettingSection';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import preferencesService, { type SaveAnswer } from '@services/preferences.service';
import themeService from '@services/theme.service';
import { useSessionPreferences } from '@contexts/useSessionPreferences';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { APP_EVENTS } from '@utils/constants';
import {
  dropPendingPreference,
  getPendingValue,
  setPendingPreference
} from '@utils/pendingPreferences';
import type { OptimisticToggleKey } from '@/types/userPreferences';

/** One switch's write: what it is called, what it shows now, and how to put a new value up. */
interface DisplayPreferenceWrite {
  key: OptimisticToggleKey;
  labelKey: string;
  previous: boolean;
  setLocal: (value: boolean) => void;
  save: (value: boolean) => Promise<SaveAnswer>;
}

const DisplayPreferences: React.FC = () => {
  const { t } = useTranslation();
  const { currentPreferences, unread, setOptimisticPreference, error, resyncPreferences } =
    useSessionPreferences();
  const { notifyError } = useErrorHandler();

  // Visual preferences
  const [sharpCorners, setSharpCorners] = useState(false);
  const [disableTooltips, setDisableTooltips] = useState(false);

  // Notification preferences
  const [disableStickyNotifications, setDisableStickyNotifications] = useState(false);
  const [picsAlwaysVisible, setPicsAlwaysVisible] = useState(false);

  // Downloads preferences
  const [showDatasourceLabels, setShowDatasourceLabels] = useState(true);

  // Initialize from SessionPreferencesContext when preferences are loaded. Before the paint, so no
  // switch shows its start value in the frame the loading bars go.
  useLayoutEffect(() => {
    if (currentPreferences) {
      setSharpCorners(currentPreferences.sharpCorners);
      setDisableTooltips(currentPreferences.disableTooltips);
      setDisableStickyNotifications(currentPreferences.disableStickyNotifications);
      setPicsAlwaysVisible(currentPreferences.picsAlwaysVisible);
      setShowDatasourceLabels(currentPreferences.showDatasourceLabels);
    }
  }, [currentPreferences]);

  // Listen for preference changes from SignalR
  useEffect(() => {
    const handlePreferenceChange = (event: Event) => {
      const { key, value } = (event as CustomEvent<{ key: string; value: boolean }>).detail;

      switch (key) {
        case 'sharpCorners':
          setSharpCorners(value);
          break;
        case 'disableTooltips':
          setDisableTooltips(value);
          break;
        case 'disableStickyNotifications':
          setDisableStickyNotifications(value);
          break;
        case 'picsAlwaysVisible':
          setPicsAlwaysVisible(value);
          break;
        case 'showDatasourceLabels':
          setShowDatasourceLabels(value);
          break;
      }
    };

    window.addEventListener(APP_EVENTS.PREFERENCE_CHANGED, handlePreferenceChange);
    return () => window.removeEventListener(APP_EVENTS.PREFERENCE_CHANGED, handlePreferenceChange);
  }, []);

  // The value each switch's server row holds as of its newest answered save; see writePreference.
  const confirmedRef = useRef(new Map<OptimisticToggleKey, { value: boolean }>());

  // Handlers for each preference.
  //
  // Each one tells the context the new value as well as its own state. Without that the two
  // disagree for the whole server round-trip, and the mirror effect above reads all five fields
  // while depending on the whole `currentPreferences` object: a broadcast about ANY one preference
  // rewrites the other four from whatever the server last knew. Flipping two toggles quickly was
  // enough to make the second visibly bounce back.
  //
  // The picked value is also held in the pending store for the length of the save, because the
  // context's own state is not what a broadcast overwrites - the broadcast rebuilds the whole row
  // from the server, and only a key the store is holding survives that. It is released either way
  // once the save answers, so a real server change is never ignored for longer than one round trip.
  //
  // A refused newest click goes back to the value the server last took for that switch, not to the
  // click before it, which may have been refused too. Saves of one key answer in order, so that
  // value is the one held before the saves still out, moved by each save they take.
  const writePreference = useCallback(
    async (write: DisplayPreferenceWrite, checked: boolean) => {
      // No hold on the key means none of its saves is out, so this click starts a new run.
      const running = confirmedRef.current.get(write.key);
      const confirmed =
        running !== undefined && getPendingValue(write.key) !== null
          ? running
          : { value: write.previous };
      confirmedRef.current.set(write.key, confirmed);
      write.setLocal(checked);
      setOptimisticPreference(write.key, checked);
      const click = setPendingPreference(write.key, checked);

      try {
        const answer = await write.save(checked);
        if (answer === 'saved') {
          confirmed.value = checked;
          return;
        }

        // A save with no answer may still be stored, so the switch keeps the pick and the card reads
        // the server row, which settles it either way.
        if (answer === 'noAnswer') {
          if (dropPendingPreference(write.key, click)) void resyncPreferences();
          notifyError(t(write.labelKey), t('common.errors.changeNoAnswer'));
          return;
        }

        // The save was refused, so put the switch back unless a newer click already superseded it.
        if (dropPendingPreference(write.key, click)) {
          write.setLocal(confirmed.value);
          setOptimisticPreference(write.key, confirmed.value);
          // Another session may have saved this switch while the save was out; its broadcast was
          // held back by the pending pick, so the card reads the server row again.
          void resyncPreferences();
        }
        notifyError(t('management.sections.displayPreferences.saveFailed'));
      } finally {
        dropPendingPreference(write.key, click);
      }
    },
    [setOptimisticPreference, notifyError, t, resyncPreferences]
  );

  const handleSharpCornersChange = useCallback(
    (checked: boolean) =>
      writePreference(
        {
          key: 'sharpCorners',
          labelKey: 'management.sections.displayPreferences.sharpCorners',
          previous: sharpCorners,
          setLocal: setSharpCorners,
          save: (value) => themeService.setSharpCorners(value)
        },
        checked
      ),
    [writePreference, sharpCorners]
  );

  const handleTooltipsChange = useCallback(
    (checked: boolean) =>
      writePreference(
        {
          key: 'disableTooltips',
          labelKey: 'activeSessions.preferencesModal.tooltips',
          previous: disableTooltips,
          setLocal: setDisableTooltips,
          save: (value) => themeService.setDisableTooltips(value)
        },
        checked
      ),
    [writePreference, disableTooltips]
  );

  const handleStickyNotificationsChange = useCallback(
    (checked: boolean) =>
      writePreference(
        {
          key: 'disableStickyNotifications',
          labelKey: 'activeSessions.preferencesModal.stickyNotifications.title',
          previous: disableStickyNotifications,
          setLocal: setDisableStickyNotifications,
          save: (value) => themeService.setDisableStickyNotifications(value)
        },
        checked
      ),
    [writePreference, disableStickyNotifications]
  );

  const handlePicsVisibleChange = useCallback(
    (checked: boolean) =>
      writePreference(
        {
          key: 'picsAlwaysVisible',
          labelKey: 'management.sections.displayPreferences.keepNotificationsVisible',
          previous: picsAlwaysVisible,
          setLocal: setPicsAlwaysVisible,
          save: (value) => themeService.setPicsAlwaysVisible(value)
        },
        checked
      ),
    [writePreference, picsAlwaysVisible]
  );

  const handleDatasourceLabelsChange = useCallback(
    (checked: boolean) =>
      writePreference(
        {
          key: 'showDatasourceLabels',
          labelKey: 'management.sections.displayPreferences.showDatasourceLabels',
          previous: showDatasourceLabels,
          setLocal: setShowDatasourceLabels,
          save: (value) => preferencesService.setPreference('showDatasourceLabels', value)
        },
        checked
      ),
    [writePreference, showDatasourceLabels]
  );

  const switches = (
    <div className="grid grid-cols-1 md:grid-cols-2 gap-4">
      {/* Visual Settings */}
      <SettingSection icon={Brush} title={t('management.sections.displayPreferences.visual')}>
        <SettingRow
          label={t('management.sections.displayPreferences.sharpCorners')}
          description={t('management.sections.displayPreferences.sharpCornersDesc')}
          checked={unread ? null : sharpCorners}
          onChange={handleSharpCornersChange}
        />
        <SettingRow
          label={t('activeSessions.preferencesModal.tooltips')}
          description={t('management.sections.displayPreferences.disableTooltipsDesc')}
          checked={unread ? null : !disableTooltips}
          onChange={(shown: boolean) => handleTooltipsChange(!shown)}
        />
      </SettingSection>

      {/* Notification Settings */}
      <SettingSection icon={Bell} title={t('management.sections.displayPreferences.notifications')}>
        <SettingRow
          label={t('activeSessions.preferencesModal.stickyNotifications.title')}
          description={t('management.sections.displayPreferences.disableStickyNotificationsDesc')}
          checked={unread ? null : !disableStickyNotifications}
          onChange={(sticky: boolean) => handleStickyNotificationsChange(!sticky)}
        />
        <SettingRow
          label={t('management.sections.displayPreferences.keepNotificationsVisible')}
          description={t('management.sections.displayPreferences.keepNotificationsVisibleDesc')}
          checked={unread ? null : picsAlwaysVisible}
          onChange={handlePicsVisibleChange}
        />
      </SettingSection>

      {/* Downloads Settings */}
      <SettingSection icon={Database} title={t('management.sections.displayPreferences.downloads')}>
        <SettingRow
          label={t('management.sections.displayPreferences.showDatasourceLabels')}
          description={t('management.sections.displayPreferences.showDatasourceLabelsDesc')}
          checked={unread ? null : showDatasourceLabels}
          onChange={handleDatasourceLabelsChange}
        />
      </SettingSection>
    </div>
  );

  if (error === null) {
    return switches;
  }

  const errorBlock = (
    <ErrorBlock
      title={t('activeSessions.errors.loadPreferences')}
      message={error}
      retryLabel={t('common.retry')}
      onRetry={resyncPreferences}
    />
  );

  // The switches start at defaults, so before any preferences were read they would show a default
  // as if it were saved; the box stands in for them until a read answers.
  if (unread || currentPreferences === null) {
    return <HeldHeight loading={switches}>{errorBlock}</HeldHeight>;
  }

  return (
    <div className="space-y-4">
      {errorBlock}
      {switches}
    </div>
  );
};

export default DisplayPreferences;
