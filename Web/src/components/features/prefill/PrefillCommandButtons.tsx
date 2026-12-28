// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useTranslation } from 'react-i18next';
import { Button } from '../../ui/Button';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { MultiSelectDropdown } from '@components/ui/MultiSelectDropdown';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { HeldControl } from '@components/ui/HeldControl';
import { HelpPopover } from '@components/ui/HelpPopover';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import { ActionMenuDangerItem } from '@components/ui/ActionMenu';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { formatBytes } from '@utils/formatters';
import { resolveDisplayLocale } from '@utils/dateTimeFormat';
import type { GameServiceId } from '@/types/gameService';
import { Database } from 'lucide-react';
import { isSizeUnread, partialEstimateText } from './estimateText';
import {
  type CommandButton,
  type CommandType,
  type EstimatedSize,
  PREFILL_COMMANDS,
  UTILITY_COMMANDS,
  OS_OPTIONS,
  ALL_LANGUAGES,
  RIOT_LANGUAGES,
  getThreadOptions,
  shownLanguageName
} from './types';

interface PrefillCommandButtonsProps {
  serviceId: GameServiceId;
  canStart?: boolean;
  activeRunCount?: number;
  maxConcurrentRuns?: number;
  isLoggedIn: boolean;
  isExecuting: boolean;
  isPrefillActive: boolean;
  isSessionActive: boolean;
  isUserAuthenticated: boolean;
  selectedAppIds: string[];
  selectedOS: string[];
  maxConcurrency: string;
  maxThreadLimit?: number | null;
  /**
   * Server Auto request budget; null until the first defaults read answers. The settings hold no
   * saved value until then, so their fields are bars and no run can start.
   */
  autoMaxConcurrency: number | null;
  /** Steam download mode, `full` or `incremental`; null hides the row (other services, guests). */
  mode: string | null;
  /** Riot languages every run downloads; null hides the row (other services, guests). */
  languages: string[] | null;
  /**
   * Prefill presets this service's daemon actually supports (prefillServiceConfig.prefillCommands).
   * PREFILL_COMMANDS is the full catalog; daemons differ (e.g. Battle.net/Riot are all-only),
   * so unsupported preset tiles are not rendered rather than shown dead.
   */
  supportedCommands: readonly CommandType[];
  /**
   * Target-platform (OS) values this service's daemon actually honors
   * (prefillServiceConfig.supportedOperatingSystems). Only Steam's socket reads an `os` filter;
   * the other daemons silently ignore it, so the Platforms row is hidden entirely
   * (not just emptied) when this is an empty array.
   */
  supportedOperatingSystems: readonly string[];
  /** App IDs already present in cache, used for the "N cached" part of the Games row. */
  cachedAppIds: string[];
  /** Prefetched download-size estimate for the current selection, shown beside Prefill. */
  estimatedSize: EstimatedSize;
  onCommandClick: (commandType: CommandType) => void;
  onSelectedOSChange: (values: string[]) => void;
  onMaxConcurrencyChange: (value: string) => void;
  onModeChange: (value: string) => void;
  onLanguagesChange: (values: string[]) => void;
}

export function PrefillCommandButtons({
  serviceId,
  isLoggedIn,
  isExecuting,
  isPrefillActive,
  canStart = !isPrefillActive,
  activeRunCount = 0,
  maxConcurrentRuns,
  isSessionActive,
  isUserAuthenticated,
  selectedAppIds,
  selectedOS,
  maxConcurrency,
  maxThreadLimit,
  autoMaxConcurrency,
  mode,
  languages,
  supportedCommands,
  supportedOperatingSystems,
  cachedAppIds,
  estimatedSize,
  onCommandClick,
  onSelectedOSChange,
  onMaxConcurrencyChange,
  onModeChange,
  onLanguagesChange
}: PrefillCommandButtonsProps) {
  const { t } = useTranslation();

  const availablePrefillCommands = PREFILL_COMMANDS.filter((cmd: CommandButton) =>
    supportedCommands.includes(cmd.id)
  );

  // Clear Cache DB sits in the Utilities section menu instead of the tile row. It is an
  // auth-only command, and isUserAuthenticated is true only for an admin (not a guest or a
  // user-role account), so anyone else gets neither the tile nor the menu.
  const clearCacheDbCommand = UTILITY_COMMANDS.find(
    (cmd: CommandButton) => cmd.id === 'clear-cache-data'
  );
  const showClearCacheDb =
    !!clearCacheDbCommand && (!clearCacheDbCommand.authOnly || isUserAuthenticated);
  const utilityTileCommands = UTILITY_COMMANDS.filter(
    (cmd: CommandButton) => cmd.id !== 'clear-cache-data'
  );

  const hasTargetPlatforms = supportedOperatingSystems.length > 0;

  // The card ends on one primary Prefill button. Steam uses the per-selection `prefill`; all-only
  // daemons (Battle.net/Riot) have no `prefill`, so the first supported preset (e.g. prefill-all)
  // becomes the primary and drops out of the presets below.
  const prefillPrimaryCommand =
    availablePrefillCommands.find((cmd: CommandButton) => cmd.id === 'prefill') ??
    availablePrefillCommands[0];
  const presetCommands = availablePrefillCommands.filter(
    (cmd: CommandButton) => cmd.id !== prefillPrimaryCommand.id
  );

  const cachedIdSet = new Set(cachedAppIds);
  const cachedSelectedCount = selectedAppIds.filter((id) => cachedIdSet.has(id)).length;
  const hasSelection = selectedAppIds.length > 0;

  const isGlobalDisabled = isExecuting || !isSessionActive || !isLoggedIn;
  const settingsRead = autoMaxConcurrency !== null;

  const getCommandDisabled = (id: CommandType): boolean => {
    const isPrefillCommand = id.startsWith('prefill');
    return (
      isGlobalDisabled ||
      (id === 'prefill' && !hasSelection) ||
      (isPrefillCommand && (!canStart || !settingsRead)) ||
      (id.startsWith('clear-') && isPrefillActive)
    );
  };

  // The size beside Prefill. While a run is going its card gives the total it downloads, so the
  // estimate steps aside and the size shows once.
  const getEstimateLine = (): string | null => {
    if (prefillPrimaryCommand.id !== 'prefill' || !hasSelection || isPrefillActive) return null;
    if (estimatedSize.loading) return t('prefill.commands.calculatingSize');
    if (estimatedSize.error) return estimatedSize.error;
    if (isSizeUnread(estimatedSize.bytes, estimatedSize.apps))
      return t('prefill.confirm.sizeFailed');
    const partialLine = partialEstimateText(estimatedSize, t);
    if (partialLine) return partialLine;
    return t('prefill.commands.estimatedSizeValue', { size: formatBytes(estimatedSize.bytes) });
  };
  const estimateLine = getEstimateLine();

  const renderCommandTile = (cmd: CommandButton) => (
    <Button
      key={cmd.id}
      type="button"
      variant="transparent"
      className={`focus-ring cmd-tile cmd-tile-enter ${cmd.color === 'red' ? 'cmd-tile--destructive' : ''}`}
      onClick={() => onCommandClick(cmd.id)}
      disabled={getCommandDisabled(cmd.id)}
    >
      <div className="flex items-start gap-3 w-full">
        <span
          className={`icon-box icon-box--sm cmd-tile-icon ${
            cmd.color === 'red' ? 'icon-bg-red' : 'prefill-command-icon-bg-default'
          }`}
        >
          {isExecuting && cmd.id.startsWith('prefill') ? (
            <LoadingSpinner inline size="sm" className="text-themed-muted" />
          ) : (
            <span className={cmd.color === 'red' ? 'icon-error' : 'text-themed-secondary'}>
              <cmd.icon className="h-4 w-4" />
            </span>
          )}
        </span>
        <div className="flex flex-col">
          <span className="font-medium text-sm text-themed-primary">
            {t(`prefill.commands.${cmd.id}.label`)}
          </span>
          <span className="text-xs text-themed-muted">
            {/* The Xbox daemon takes the games played last, whatever their date, so its Recent
                Played has its own words. */}
            {t(`prefill.commands.${cmd.id}.description`, { context: serviceId })}
          </span>
        </div>
      </div>
    </Button>
  );

  return (
    <div className="cmd-center flex flex-col gap-8">
      <div className={`flex flex-col gap-4 ${isGlobalDisabled ? 'cmd-disabled' : ''}`}>
        {isUserAuthenticated && maxConcurrentRuns !== undefined && (
          <div className="space-y-1">
            <p className="text-sm text-themed-muted">
              {t('prefill.runs.capacity', { count: activeRunCount, limit: maxConcurrentRuns })}
            </p>
            <p className="text-xs text-themed-muted">{t('prefill.runs.capacityHelp')}</p>
          </div>
        )}
        {/* What the next run downloads, one setting per row, each with its own control. */}
        <div className="well-surface flex flex-col gap-3 p-3">
          <div className="stat-pair stat-pair--wrap">
            <span className="stat-pair__label">{t('prefill.gameSelection.games')}</span>
            <span className="stat-pair__value flex flex-wrap items-center justify-end gap-x-3 gap-y-2 text-sm">
              {hasSelection ? (
                <span>
                  {t('prefill.commands.gamesSelectedLabel', { count: selectedAppIds.length })}
                  {cachedSelectedCount > 0 && (
                    <span className="text-themed-muted">
                      {' · '}
                      {t('prefill.commands.cachedSelectedLabel', { count: cachedSelectedCount })}
                    </span>
                  )}
                </span>
              ) : (
                <span className="text-themed-muted">{t('prefill.commands.selectGamesFirst')}</span>
              )}
              <Button
                type="button"
                size="sm"
                variant="default"
                onClick={() => onCommandClick('select-apps')}
                disabled={getCommandDisabled('select-apps')}
              >
                {t('prefill.commands.select-apps.label')}
              </Button>
            </span>
          </div>
          {hasTargetPlatforms && (
            <div className="stat-pair">
              <span className="stat-pair__label">{t('prefill.runs.platformsLabel')}</span>
              <div className="stat-pair__value w-48">
                <HeldControl ready={settingsRead}>
                  <MultiSelectDropdown
                    options={OS_OPTIONS.filter((opt) =>
                      supportedOperatingSystems.includes(opt.value)
                    ).map((opt) => ({
                      ...opt,
                      label: t(`prefill.settings.os.${opt.value}.label`),
                      description: t(`prefill.settings.os.${opt.value}.description`)
                    }))}
                    values={selectedOS}
                    onChange={onSelectedOSChange}
                    disabled={isGlobalDisabled}
                    minSelections={1}
                    placeholder={t('prefill.placeholders.selectPlatforms')}
                  />
                </HeldControl>
              </div>
            </div>
          )}
          <div className="stat-pair">
            <span className="stat-pair__label">{t('prefill.settings.downloadThreads')}</span>
            <div className="stat-pair__value w-48">
              <HeldControl ready={settingsRead}>
                <EnhancedDropdown
                  options={getThreadOptions(maxThreadLimit).map((opt) => ({
                    ...opt,
                    label:
                      opt.value === 'auto' && autoMaxConcurrency === null
                        ? t('prefill.settings.threads.autoPlain')
                        : t(`prefill.settings.threads.${opt.value}.label`, {
                            value: autoMaxConcurrency
                          }),
                    description: t(`prefill.settings.threads.${opt.value}.description`)
                  }))}
                  value={maxConcurrency}
                  onChange={onMaxConcurrencyChange}
                  disabled={isGlobalDisabled}
                />
              </HeldControl>
            </div>
          </div>
          {mode !== null && (
            <div className="stat-pair">
              <span className="stat-pair__label flex items-center gap-2">
                {t('prefill.mode.label')}
                <HelpPopover aria-label={t('prefill.mode.label')}>
                  {t('prefill.mode.help')}
                </HelpPopover>
              </span>
              <div className="stat-pair__value w-48">
                <HeldControl ready={settingsRead}>
                  <SegmentedControl
                    fullWidth
                    showLabels
                    size="sm"
                    value={mode}
                    onChange={onModeChange}
                    options={[
                      {
                        value: 'full',
                        label: t('prefill.mode.full'),
                        disabled: isGlobalDisabled
                      },
                      {
                        value: 'incremental',
                        label: t('prefill.mode.incremental'),
                        disabled: isGlobalDisabled
                      }
                    ]}
                  />
                </HeldControl>
              </div>
            </div>
          )}
          {languages !== null && (
            <div className="stat-pair">
              <span className="stat-pair__label flex items-center gap-2">
                {t('prefill.languages.label')}
                <HelpPopover aria-label={t('prefill.languages.label')}>
                  {t('prefill.languages.help')}
                </HelpPopover>
              </span>
              <div className="stat-pair__value w-48">
                <HeldControl ready={settingsRead}>
                  <MultiSelectDropdown
                    options={[
                      { value: ALL_LANGUAGES, label: shownLanguageName(ALL_LANGUAGES) },
                      ...RIOT_LANGUAGES.map((language) => ({
                        value: language,
                        label: shownLanguageName(language)
                      })).sort((a, b) => a.label.localeCompare(b.label, resolveDisplayLocale()))
                    ]}
                    values={languages}
                    onChange={onLanguagesChange}
                    disabled={isGlobalDisabled}
                    minSelections={1}
                    searchable
                    placeholder={t('prefill.languages.label')}
                  />
                </HeldControl>
              </div>
            </div>
          )}
        </div>
        <div className="flex flex-wrap items-center justify-end gap-3">
          {estimateLine && (
            <span className="text-sm text-themed-muted tabular-nums">{estimateLine}</span>
          )}
          <Button
            type="button"
            variant="filled"
            color="run"
            loading={isExecuting}
            onClick={() => onCommandClick(prefillPrimaryCommand.id)}
            disabled={getCommandDisabled(prefillPrimaryCommand.id)}
          >
            {t(`prefill.commands.${prefillPrimaryCommand.id}.label`)}
          </Button>
        </div>
      </div>

      {/* Presets */}
      {presetCommands.length > 0 && (
        <div className={isGlobalDisabled ? 'cmd-disabled' : ''}>
          <h3 className="caps-label mb-3">{t('prefill.sections.prefillOptions')}</h3>
          <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 gap-2">
            {presetCommands.map(renderCommandTile)}
          </div>
        </div>
      )}

      {/* Utilities */}
      <div className={isGlobalDisabled ? 'cmd-disabled' : ''}>
        <div className="flex items-center justify-between gap-2 mb-3">
          <h3 className="caps-label">{t('prefill.sections.utilities')}</h3>
          {showClearCacheDb && !isGlobalDisabled && (
            <SectionActionsMenu label={t('prefill.sections.utilitiesActions')}>
              {(close) => (
                <ActionMenuDangerItem
                  disabled={isPrefillActive}
                  onClick={() => {
                    close();
                    if (isPrefillActive) return;
                    onCommandClick('clear-cache-data');
                  }}
                  icon={<Database className="w-4 h-4" />}
                >
                  {t('prefill.commands.clear-cache-data.label')}
                </ActionMenuDangerItem>
              )}
            </SectionActionsMenu>
          )}
        </div>
        <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 gap-2">
          {utilityTileCommands.map(renderCommandTile)}
        </div>
      </div>
    </div>
  );
}
