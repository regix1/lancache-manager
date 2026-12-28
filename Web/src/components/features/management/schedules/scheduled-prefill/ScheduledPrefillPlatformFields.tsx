// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { HelpPopover, HelpSection, HelpDefinition, HelpNote } from '@components/ui/HelpPopover';
import { MultiSelectDropdown, type MultiSelectOption } from '@components/ui/MultiSelectDropdown';
import { NumberInput } from '@components/ui/NumberInput';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { ToggleSwitch } from '@components/ui/ToggleSwitch';
import ScheduleIntervalPicker from '../ScheduleIntervalPicker';
import { isNotificationDisplayMode, isNotificationMode } from '../types';
import {
  SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS,
  SCHEDULED_PREFILL_OS_OPTIONS,
  SCHEDULED_PREFILL_PRESET_OPTIONS,
  SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS,
  SCHEDULED_PREFILL_SUPPORTED_PRESETS,
  SCHEDULED_PREFILL_TOP_COUNT_MAX
} from './constants';
import type {
  ScheduledPrefillMaxConcurrencyMode,
  ScheduledPrefillOperatingSystem,
  ScheduledPrefillPreset,
  ScheduledPrefillSchedule,
  ScheduledPrefillServiceKey
} from './types';

/**
 * The four field groups below split one platform's settings by the question they answer -
 * when it runs, which games it downloads, how it downloads them, and how it reports itself -
 * so each renders into its own section of the editor. They share this prop shape because each one patches the same
 * per-service config object.
 */
interface ScheduledPrefillPlatformFieldsProps {
  serviceKey: ScheduledPrefillServiceKey;
  config: ScheduledPrefillSchedule;
  disabled?: boolean;
  onChange: (config: ScheduledPrefillSchedule) => void;
}

const baseKey = 'management.schedules.services.scheduledPrefill.config';

const isScheduledPrefillPreset = (value: string): value is ScheduledPrefillPreset =>
  SCHEDULED_PREFILL_PRESET_OPTIONS.some((option) => option.value === value);

const isScheduledPrefillOperatingSystem = (
  value: string
): value is ScheduledPrefillOperatingSystem =>
  SCHEDULED_PREFILL_OS_OPTIONS.some((option) => option.value === value);

const isScheduledPrefillMaxConcurrencyMode = (
  value: string
): value is ScheduledPrefillMaxConcurrencyMode => value === 'Auto' || value === 'Fixed';

/** When this platform runs, and what survives a manager restart between runs. */
export function ScheduledPrefillScheduleFields({
  serviceKey,
  config,
  disabled = false,
  onChange
}: ScheduledPrefillPlatformFieldsProps) {
  const { t } = useTranslation();

  const updateConfig = (patch: Partial<ScheduledPrefillSchedule>) => {
    onChange({ ...config, ...patch });
  };

  const intervalLabelId = `scheduled-prefill-interval-label-${serviceKey}`;

  return (
    <>
      <div
        className="scheduled-prefill-config-modal__setting-row"
        role="group"
        aria-labelledby={intervalLabelId}
      >
        <div className="scheduled-prefill-config-modal__setting-copy">
          <span id={intervalLabelId} className="scheduled-prefill-config-modal__global-label">
            {t(`${baseKey}.fields.interval`)}
          </span>
          <p className="scheduled-prefill-config-modal__global-help">
            {t(`${baseKey}.fields.intervalHelp`)}
          </p>
        </div>
        <div className="scheduled-prefill-config-modal__setting-actions">
          <ScheduleIntervalPicker
            intervalHours={config.intervalHours}
            isDisabled={disabled}
            /* Clearing the schedule travels in the same patch as the interval. A second
               updateConfig call in this tick would read the same stale config and undo the
               first, and the backend runs a saved schedule in preference to the interval, so
               a schedule left behind would swallow the interval the user just picked. */
            onChange={(hours) => updateConfig({ intervalHours: hours, customSchedule: null })}
            customSchedule={config.customSchedule ?? null}
            onCustomScheduleChange={async (schedule) => {
              updateConfig({ customSchedule: schedule });
              return { status: 'saved', saved: undefined };
            }}
          />
        </div>
      </div>
    </>
  );
}

/**
 * Which games a run downloads: the platform builds, then the preset list. Top count stays
 * immediately under the preset control that reveals it, since separating a child input from its
 * parent control would confuse more.
 */
export function ScheduledPrefillGameFields({
  serviceKey,
  config,
  disabled = false,
  onChange
}: ScheduledPrefillPlatformFieldsProps) {
  const { t } = useTranslation();

  const presetOptions = useMemo(
    () =>
      SCHEDULED_PREFILL_PRESET_OPTIONS.filter((option) =>
        SCHEDULED_PREFILL_SUPPORTED_PRESETS[serviceKey].includes(option.value)
      ).map((option) => ({
        value: option.value,
        label: t(option.labelKey)
      })),
    [t, serviceKey]
  );

  const presetHelpItems = useMemo(
    () =>
      SCHEDULED_PREFILL_PRESET_OPTIONS.filter((option) =>
        SCHEDULED_PREFILL_SUPPORTED_PRESETS[serviceKey].includes(option.value)
      ).map((option) => ({
        term: t(option.labelKey),
        description: t(option.helpKey)
      })),
    [t, serviceKey]
  );

  const operatingSystemOptions = useMemo<MultiSelectOption[]>(
    () =>
      SCHEDULED_PREFILL_OS_OPTIONS.filter((option) =>
        SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS[serviceKey].includes(option.value)
      ).map((option) => ({
        value: option.value,
        label: t(option.labelKey)
      })),
    [t, serviceKey]
  );

  const updateConfig = (patch: Partial<ScheduledPrefillSchedule>) => {
    onChange({ ...config, ...patch });
  };

  const presetOverridden = config.selectedAppIds.length > 0;

  const presetLabelId = `scheduled-prefill-preset-label-${serviceKey}`;
  const osLabelId = `scheduled-prefill-os-label-${serviceKey}`;
  const presetOverrideId = `scheduled-prefill-preset-override-${serviceKey}`;

  return (
    <>
      {SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS[serviceKey].length > 0 && (
        <div
          className="scheduled-prefill-config-modal__setting-row"
          role="group"
          aria-labelledby={osLabelId}
        >
          <div className="scheduled-prefill-config-modal__setting-copy">
            <span id={osLabelId} className="scheduled-prefill-config-modal__global-label">
              {t(`${baseKey}.fields.operatingSystems`)}
            </span>
          </div>
          <div className="scheduled-prefill-config-modal__setting-actions">
            <MultiSelectDropdown
              className="scheduled-prefill-setting-fill"
              options={operatingSystemOptions}
              values={config.operatingSystems}
              onChange={(values) =>
                updateConfig({ operatingSystems: values.filter(isScheduledPrefillOperatingSystem) })
              }
              disabled={disabled}
              minSelections={0}
              placeholder={t(`${baseKey}.fields.operatingSystems`)}
            />
          </div>
        </div>
      )}

      <div
        className="scheduled-prefill-config-modal__setting-row"
        role="group"
        aria-labelledby={presetLabelId}
        aria-describedby={presetOverridden ? presetOverrideId : undefined}
      >
        <div className="scheduled-prefill-config-modal__setting-copy">
          <div className="scheduled-prefill-field-label-with-help flex items-center gap-1.5">
            <span id={presetLabelId} className="scheduled-prefill-config-modal__global-label">
              {t(`${baseKey}.fields.preset`)}
            </span>
            <HelpPopover
              position="left"
              width={320}
              disabled={disabled}
              aria-label={t('common.help')}
            >
              <HelpSection title={t(`${baseKey}.presetHelp.title`)} variant="subtle">
                <HelpDefinition items={presetHelpItems} />
                <HelpNote type="warning">{t(`${baseKey}.presetHelp.overrideNote`)}</HelpNote>
              </HelpSection>
            </HelpPopover>
          </div>
        </div>
        <div className="scheduled-prefill-config-modal__setting-actions">
          <SegmentedControl
            className="scheduled-prefill-segment-uniform"
            options={presetOptions.map((option) => ({
              ...option,
              disabled: disabled || presetOverridden
            }))}
            activeColor={presetOverridden ? 'warning' : 'primary'}
            value={config.preset}
            onChange={(value) => {
              if (!isScheduledPrefillPreset(value)) return;
              updateConfig({
                preset: value,
                topCount: value === 'Top' ? (config.topCount ?? 50) : null
              });
            }}
            showLabels
          />
        </div>
      </div>

      {/* Below the platform and preset pair, spanning both columns, so the note never pushes the
          preset control out of line with the dropdown beside it. */}
      {presetOverridden && (
        <p
          id={presetOverrideId}
          className="scheduled-prefill-schedule-fields__override col-span-full"
        >
          {t(`${baseKey}.selectedGames.overridePreset`)}
        </p>
      )}

      {config.preset === 'Top' &&
        SCHEDULED_PREFILL_SUPPORTED_PRESETS[serviceKey].includes('Top') && (
          <div className="scheduled-prefill-config-modal__setting-row">
            <div className="scheduled-prefill-config-modal__setting-copy">
              <label
                className="scheduled-prefill-config-modal__global-label"
                htmlFor={`scheduled-prefill-top-count-${serviceKey}`}
              >
                {t(`${baseKey}.fields.topCount`)}
              </label>
            </div>
            <div className="scheduled-prefill-config-modal__setting-actions">
              <NumberInput
                id={`scheduled-prefill-top-count-${serviceKey}`}
                className="scheduled-prefill-number-cap scheduled-prefill-number-cap--full"
                min={1}
                max={SCHEDULED_PREFILL_TOP_COUNT_MAX[serviceKey]}
                step={1}
                value={config.topCount ?? 50}
                disabled={disabled || presetOverridden}
                aria-label={t(`${baseKey}.fields.topCount`)}
                onChange={(value) => updateConfig({ topCount: Math.max(1, value) })}
              />
            </div>
          </div>
        )}
    </>
  );
}

/**
 * How hard a run pulls, and whether it downloads again what the cache already holds. Rows are
 * ordered by control shape - segmented control, then the toggle pill - and the Fixed connection
 * count stays immediately under the segmented control that reveals it.
 */
export function ScheduledPrefillDownloadFields({
  serviceKey,
  config,
  disabled = false,
  onChange
}: ScheduledPrefillPlatformFieldsProps) {
  const { t } = useTranslation();
  const fixedConcurrency =
    config.maxConcurrency.mode === 'Fixed'
      ? config.maxConcurrency.value
      : SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.min;

  const updateConfig = (patch: Partial<ScheduledPrefillSchedule>) => {
    onChange({ ...config, ...patch });
  };

  const forceLabelId = `scheduled-prefill-force-label-${serviceKey}`;
  const concurrencyModeLabelId = `scheduled-prefill-concurrency-mode-label-${serviceKey}`;

  return (
    <>
      <div
        className="scheduled-prefill-config-modal__setting-row"
        role="group"
        aria-labelledby={concurrencyModeLabelId}
      >
        <div className="scheduled-prefill-config-modal__setting-copy">
          <span
            id={concurrencyModeLabelId}
            className="scheduled-prefill-config-modal__global-label"
          >
            {t(`${baseKey}.fields.maxConcurrency`)}
          </span>
        </div>
        <div className="scheduled-prefill-config-modal__setting-actions">
          <SegmentedControl
            className="scheduled-prefill-segment-uniform"
            options={[
              { value: 'Auto', label: t(`${baseKey}.maxConcurrency.auto`), disabled },
              { value: 'Fixed', label: t(`${baseKey}.maxConcurrency.fixed`), disabled }
            ]}
            value={config.maxConcurrency.mode}
            onChange={(value) => {
              if (!isScheduledPrefillMaxConcurrencyMode(value)) return;
              updateConfig({
                maxConcurrency:
                  value === 'Auto'
                    ? { mode: 'Auto', value: null }
                    : { mode: 'Fixed', value: fixedConcurrency }
              });
            }}
            showLabels
          />
        </div>
      </div>

      {config.maxConcurrency.mode === 'Fixed' && (
        <div className="scheduled-prefill-config-modal__setting-row">
          <div className="scheduled-prefill-config-modal__setting-copy">
            <label
              className="scheduled-prefill-config-modal__global-label"
              htmlFor={`scheduled-prefill-concurrency-${serviceKey}`}
            >
              {t(`${baseKey}.fields.maxConcurrencyValue`)}
            </label>
          </div>
          <div className="scheduled-prefill-config-modal__setting-actions">
            <NumberInput
              id={`scheduled-prefill-concurrency-${serviceKey}`}
              className="scheduled-prefill-number-cap scheduled-prefill-number-cap--full"
              min={SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.min}
              max={SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.max}
              step={1}
              value={fixedConcurrency}
              disabled={disabled}
              aria-label={t(`${baseKey}.fields.maxConcurrencyValue`)}
              onChange={(value) =>
                updateConfig({
                  maxConcurrency: {
                    mode: 'Fixed',
                    value: Math.min(
                      SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.max,
                      Math.max(SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.min, value)
                    )
                  }
                })
              }
            />
          </div>
        </div>
      )}

      <div
        className="scheduled-prefill-config-modal__setting-row"
        role="group"
        aria-labelledby={forceLabelId}
      >
        <div className="scheduled-prefill-config-modal__setting-copy">
          <span id={forceLabelId} className="scheduled-prefill-config-modal__global-label">
            {t(`${baseKey}.fields.force`)}
          </span>
          <p className="scheduled-prefill-config-modal__global-help">
            {t(`${baseKey}.actions.forceDownload`)}
          </p>
        </div>
        <div className="scheduled-prefill-config-modal__setting-actions">
          <ToggleSwitch
            size="md"
            options={[
              { value: 'false', label: t(`${baseKey}.fields.toggleOff`), activeColor: 'default' },
              { value: 'true', label: t(`${baseKey}.fields.toggleOn`), activeColor: 'warning' }
            ]}
            value={config.force ? 'true' : 'false'}
            onChange={(value) => updateConfig({ force: value === 'true' })}
            disabled={disabled}
          />
        </div>
      </div>
    </>
  );
}

/** Whether this platform's run shows up in the notification bar, and what it looks like there. */
export function ScheduledPrefillNotificationFields({
  serviceKey,
  config,
  disabled = false,
  onChange
}: ScheduledPrefillPlatformFieldsProps) {
  const { t } = useTranslation();

  const updateConfig = (patch: Partial<ScheduledPrefillSchedule>) => {
    onChange({ ...config, ...patch });
  };

  const notificationsLabelId = `scheduled-prefill-notifications-label-${serviceKey}`;
  const notificationStyleLabelId = `scheduled-prefill-notification-style-label-${serviceKey}`;

  return (
    <>
      <div
        className="scheduled-prefill-config-modal__setting-row"
        role="group"
        aria-labelledby={notificationsLabelId}
      >
        <div className="scheduled-prefill-config-modal__setting-copy">
          <span id={notificationsLabelId} className="scheduled-prefill-config-modal__global-label">
            {t(`${baseKey}.fields.notifications`)}
          </span>
          <p className="scheduled-prefill-config-modal__global-help">
            {t(`${baseKey}.fields.notificationsHelp`)}
          </p>
        </div>
        <div className="scheduled-prefill-config-modal__setting-actions">
          <SegmentedControl
            className="scheduled-prefill-segment-uniform"
            options={[
              {
                value: 'all',
                label: t('management.schedules.notificationMode.all'),
                tooltip: t('management.schedules.notificationMode.allDescription'),
                disabled
              },
              {
                value: 'manual',
                label: t('management.schedules.notificationMode.manual'),
                tooltip: t('management.schedules.notificationMode.manualDescription'),
                disabled
              },
              {
                value: 'silent',
                label: t('management.schedules.notificationMode.silent'),
                tooltip: t('management.schedules.notificationMode.silentDescription'),
                disabled
              },
              {
                value: 'hidden',
                label: t('management.schedules.notificationMode.hidden'),
                tooltip: t('management.schedules.notificationMode.hiddenDescription'),
                disabled
              }
            ]}
            value={config.notificationMode ?? 'all'}
            onChange={(value) => {
              if (!isNotificationMode(value)) return;
              updateConfig({ notificationMode: value });
            }}
            showLabels
          />
        </div>
      </div>

      {/* Silent always uses the background strip, while Hidden renders nothing. Neither uses the
          full/compact card style below. */}
      <div
        className="scheduled-prefill-config-modal__setting-row"
        role="group"
        aria-labelledby={notificationStyleLabelId}
      >
        <div className="scheduled-prefill-config-modal__setting-copy">
          <span
            id={notificationStyleLabelId}
            className="scheduled-prefill-config-modal__global-label"
          >
            {t(`${baseKey}.fields.notificationStyle`)}
          </span>
          <p className="scheduled-prefill-config-modal__global-help">
            {t(`${baseKey}.fields.notificationStyleHelp`)}
          </p>
        </div>
        <div className="scheduled-prefill-config-modal__setting-actions">
          <SegmentedControl
            className="scheduled-prefill-segment-uniform"
            options={[
              {
                value: 'full',
                label: t('management.schedules.notificationStyle.full'),
                tooltip: t('management.schedules.notificationStyle.fullDescription'),
                disabled:
                  disabled ||
                  config.notificationMode === 'silent' ||
                  config.notificationMode === 'hidden'
              },
              {
                value: 'condensed',
                label: t('management.schedules.notificationStyle.condensed'),
                tooltip: t('management.schedules.notificationStyle.condensedDescription'),
                disabled:
                  disabled ||
                  config.notificationMode === 'silent' ||
                  config.notificationMode === 'hidden'
              }
            ]}
            value={config.notificationDisplayMode ?? 'full'}
            onChange={(value) => {
              if (!isNotificationDisplayMode(value)) return;
              updateConfig({ notificationDisplayMode: value });
            }}
            showLabels
          />
        </div>
      </div>
    </>
  );
}
