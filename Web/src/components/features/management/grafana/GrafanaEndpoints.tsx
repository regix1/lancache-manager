// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useCallback, useRef, type SetStateAction } from 'react';
import { Link, Lightbulb, RefreshCw, Clock, Settings, ListOrdered } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { SectionErrorChip, SectionHeaderChip } from '@components/ui/SectionHeaderActions';
import { Button } from '@components/ui/Button';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldControl } from '@components/ui/HeldControl';
import { HeldHeight } from '@components/ui/HeldHeight';
import { HelpPopover, HelpSection, HelpNote, HelpDefinition } from '@components/ui/HelpPopover';
import { EnhancedDropdown, type DropdownOption } from '@components/ui/EnhancedDropdown';
import { AccordionSection } from '@components/ui/AccordionSection';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import LoadingSpinner from '@components/common/LoadingSpinner';
import ApiService from '@services/api.service';
import { assertOk } from '@services/apiError';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useErrorHandler } from '@/hooks/useErrorHandler';
import { useCopyFeedback } from '@/hooks/useCopyFeedback';
import { getErrorMessage, isAbortError, isUnansweredError } from '@utils/error';
import { copyText } from '@utils/clipboard';
import type { MetricsSecurityResponse } from './GrafanaEndpoints.types';
import MetricsAccessSwitch from './MetricsAccessSwitch';
import { METRICS_SOURCE_KEYS } from './metricsSourceKeys';

/**
 * One choice in the exported-game-count dropdown. The cap drives every label on the
 * row, so only the sentence explaining the trade-off is written out per choice.
 */
interface GameCountChoice {
  count: number;
  description: string;
}

/**
 * One choice in a polling-rate dropdown. The seconds value drives every label on the
 * row, so only the sentence explaining the trade-off is written out per choice.
 */
interface IntervalChoice {
  seconds: number;
  description: string;
}

/**
 * One polling dropdown's saves. `confirmed` is the value the server last confirmed, by a read or a
 * save, and `confirmedChange` the pick count that confirmation is not older than; `open` counts the
 * saves still out. A refused pick goes back to `confirmed`, never to what the dropdown showed at the
 * click, which may be another pick that was refused too.
 */
interface SettingSaves {
  confirmed: string;
  confirmedChange: number;
  open: number;
}

/** Keeps a value the server confirmed as of pick `change`, unless a newer pick's is already kept. */
const confirmSetting = (saves: SettingSaves, value: string, change: number): void => {
  if (change < saves.confirmedChange) return;
  saves.confirmed = value;
  saves.confirmedChange = change;
};

/**
 * Shared trigger width for the three dropdowns in the polling-rates section. Their labels are
 * different lengths ("5 seconds" through "60 seconds", "20 games" through "200 games"), so without
 * a floor each control sizes to its own text and the stacked column comes out ragged. Wide enough
 * for the longest label plus the leading icon and the chevron.
 */
const POLLING_DROPDOWN_WIDTH = 'min-w-[150px]';

/**
 * What the hidden access row draws until the rule is read, to hold its height. The row is as high with
 * every rule the server can send.
 */
const UNREAD_SECURITY: MetricsSecurityResponse = {
  requiresAuthentication: false,
  source: 'default',
  canToggle: true,
  envVarValue: false
};

const GrafanaEndpoints: React.FC = () => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const { notifyError } = useErrorHandler();
  const { on, off, isConnected } = useSignalR();

  const dataRefreshOptions = [
    { seconds: 5, description: t('management.grafana.dataRefresh.5secDesc') },
    { seconds: 10, description: t('management.grafana.dataRefresh.10secDesc') },
    { seconds: 15, description: t('management.grafana.dataRefresh.15secDesc') },
    { seconds: 30, description: t('management.grafana.dataRefresh.30secDesc') },
    { seconds: 60, description: t('management.grafana.dataRefresh.60secDesc') }
  ].map(
    ({ seconds, description }: IntervalChoice): DropdownOption => ({
      value: String(seconds),
      label: t('management.grafana.dataRefresh.label', { seconds }),
      shortLabel: `${seconds}s`,
      description,
      rightLabel: `${seconds}s`,
      icon: RefreshCw
    })
  );

  const scrapeIntervalOptions = [
    { seconds: 5, description: t('management.grafana.scrapeInterval.5secDesc') },
    { seconds: 10, description: t('management.grafana.scrapeInterval.10secDesc') },
    { seconds: 15, description: t('management.grafana.scrapeInterval.15secDesc') },
    { seconds: 30, description: t('management.grafana.scrapeInterval.30secDesc') },
    { seconds: 60, description: t('management.grafana.scrapeInterval.60secDesc') }
  ].map(
    ({ seconds, description }: IntervalChoice): DropdownOption => ({
      value: String(seconds),
      label: t('management.grafana.scrapeInterval.label', { seconds }),
      shortLabel: `${seconds}s`,
      description,
      rightLabel: `${seconds}s`,
      icon: Clock
    })
  );

  const topGameOptions = [
    { count: 20, description: t('management.grafana.gameCount.20gamesDesc') },
    { count: 50, description: t('management.grafana.gameCount.50gamesDesc') },
    { count: 100, description: t('management.grafana.gameCount.100gamesDesc') },
    { count: 200, description: t('management.grafana.gameCount.200gamesDesc') }
  ].map(
    ({ count, description }: GameCountChoice): DropdownOption => ({
      value: String(count),
      label: t('management.grafana.gameCount.label', { games: count }),
      shortLabel: String(count),
      description,
      rightLabel: String(count),
      icon: ListOrdered
    })
  );
  const [copiedEndpoint, markCopied] = useCopyFeedback<string | null>(null);
  const [metricsSecurity, setMetricsSecurity] = useState<MetricsSecurityResponse | null>(null);
  const [dataRefreshRate, setDataRefreshRate] = useState<string>('15');
  const [scrapeInterval, setScrapeInterval] = useState<string>('15');
  const [topGames, setTopGames] = useState<string>('50');
  const [loadError, setLoadError] = useState<string | null>(null);
  const [loaded, setLoaded] = useState(false);
  const [statusLoading, setStatusLoading] = useState(false);
  // Mount, reconnect and Retry can overlap; only the newest read writes the card.
  const statusRequestRef = useRef(0);
  // A save, its answer and a pushed update each set the access state after a read already out
  // left, so that read's access answer is older than the card and only its other two settings land.
  const securityChangeRef = useRef(0);
  // Same per-setting guard for the polling-rate dropdowns so an opening or reconnect read cannot
  // paint over a pick the admin made while that read was still on the wire.
  const refreshRateChangeRef = useRef(0);
  const topGamesChangeRef = useRef(0);
  const refreshRateSavesRef = useRef<SettingSaves>({
    confirmed: '15',
    confirmedChange: 0,
    open: 0
  });
  const topGamesSavesRef = useRef<SettingSaves>({ confirmed: '50', confirmedChange: 0, open: 0 });
  const [isConfigExpanded, setIsConfigExpanded] = useState(false);
  const [areRatesExpanded, setAreRatesExpanded] = useState(false);
  const [expanded, setExpanded] = useState(false);
  useAccordionGroupItem('integrations-grafana', expanded, () => setExpanded((prev) => !prev));
  useAccordionGroupItem('integrations-grafana-polling-rates', areRatesExpanded, () =>
    setAreRatesExpanded((prev) => !prev)
  );
  useAccordionGroupItem('integrations-grafana-prometheus-config', isConfigExpanded, () =>
    setIsConfigExpanded((prev) => !prev)
  );

  // The three reads succeed or fail together: every control starts at a default, so a card that
  // loaded only part of its settings could show a default as if it were saved.
  const loadStatus = useCallback(async (signal?: AbortSignal) => {
    const request = ++statusRequestRef.current;
    const securityChange = securityChangeRef.current;
    const refreshRateChange = refreshRateChangeRef.current;
    const topGamesChange = topGamesChangeRef.current;
    setStatusLoading(true);
    try {
      const [security, intervalRes, gameLimitRes] = await Promise.all([
        ApiService.getMetricsSecurity(signal),
        fetch('/api/metrics/interval', ApiService.getFetchOptions({ signal })),
        fetch('/api/metrics/game-limit', ApiService.getFetchOptions({ signal }))
      ]);
      await assertOk(intervalRes);
      await assertOk(gameLimitRes);
      const { interval } = (await intervalRes.json()) as { interval: number };
      const { gameLimit } = (await gameLimitRes.json()) as { gameLimit: number };
      if (request !== statusRequestRef.current) return;
      if (securityChange === securityChangeRef.current) setMetricsSecurity(security);
      confirmSetting(refreshRateSavesRef.current, String(interval), refreshRateChange);
      confirmSetting(topGamesSavesRef.current, String(gameLimit), topGamesChange);
      // A pick made after this read left is newer than its answer; once no save of that setting is
      // out, the dropdown shows what the server last confirmed instead.
      if (refreshRateChange === refreshRateChangeRef.current) setDataRefreshRate(String(interval));
      else if (refreshRateSavesRef.current.open === 0)
        setDataRefreshRate(refreshRateSavesRef.current.confirmed);
      if (topGamesChange === topGamesChangeRef.current) setTopGames(String(gameLimit));
      else if (topGamesSavesRef.current.open === 0) setTopGames(topGamesSavesRef.current.confirmed);
      setLoadError(null);
      setLoaded(true);
    } catch (error: unknown) {
      if (isAbortError(error)) return;
      if (request !== statusRequestRef.current) return;
      setLoadError(getErrorMessage(error));
    } finally {
      if (request === statusRequestRef.current) setStatusLoading(false);
    }
  }, []);

  // Load initial state on mount
  useEffect(() => {
    const controller = new AbortController();
    void loadStatus(controller.signal);
    return () => controller.abort();
  }, [loadStatus]);

  const changeSecurity = useCallback((update: SetStateAction<MetricsSecurityResponse | null>) => {
    ++securityChangeRef.current;
    setMetricsSecurity(update);
  }, []);

  // Subscribe to real-time MetricsSecurityUpdated events via SignalR
  useEffect(() => {
    const handleMetricsSecurityUpdated = (data: MetricsSecurityResponse) => {
      changeSecurity(data);
    };
    on('MetricsSecurityUpdated', handleMetricsSecurityUpdated);
    return () => off('MetricsSecurityUpdated', handleMetricsSecurityUpdated);
  }, [on, off, changeSecurity]);

  // An interval or a game count saved in another window.
  useEffect(() => {
    const handleMetricsSettingsChanged = () => {
      void loadStatus();
    };
    on('MetricsSettingsChanged', handleMetricsSettingsChanged);
    return () => off('MetricsSettingsChanged', handleMetricsSettingsChanged);
  }, [on, off, loadStatus]);

  // Refetch when SignalR reconnects to recover any missed updates
  useReconnectRefetch(isConnected, loadStatus);

  const handleDataRefreshChange = async (value: string) => {
    const saves = refreshRateSavesRef.current;
    const change = ++refreshRateChangeRef.current;
    saves.open += 1;
    const requestBefore = statusRequestRef.current;
    setDataRefreshRate(value);
    try {
      const response = await fetch(
        '/api/metrics/interval',
        ApiService.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ interval: parseInt(value, 10) })
        })
      );
      await assertOk(response);
      confirmSetting(saves, value, change);
      // A read sent while this save was out may have been answered before the save landed, so a
      // read sent now decides instead.
      if (statusRequestRef.current !== requestBefore) void loadStatus();
    } catch (error) {
      // The server kept the interval it last confirmed, so the control shows it again unless a
      // newer pick replaced this one.
      if (change === refreshRateChangeRef.current) setDataRefreshRate(saves.confirmed);
      if (isUnansweredError(error)) {
        notifyError(t('management.grafana.dataRefreshRate'), t('common.errors.changeNoAnswer'));
        void loadStatus();
      } else {
        notifyError(t('management.grafana.errors.updateRefreshRate'), error, {
          logLabel: 'Failed to update data refresh rate'
        });
      }
    } finally {
      saves.open -= 1;
      // An older pick that saved after a newer one was refused is what the server holds now.
      if (saves.open === 0) setDataRefreshRate(saves.confirmed);
    }
  };

  const handleTopGamesChange = async (value: string) => {
    const saves = topGamesSavesRef.current;
    const change = ++topGamesChangeRef.current;
    saves.open += 1;
    const requestBefore = statusRequestRef.current;
    setTopGames(value);
    try {
      const response = await fetch(
        '/api/metrics/game-limit',
        ApiService.getFetchOptions({
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ gameLimit: parseInt(value, 10) })
        })
      );
      await assertOk(response);
      confirmSetting(saves, value, change);
      // Same as the refresh rate save: a read sent meanwhile is followed by a fresh one.
      if (statusRequestRef.current !== requestBefore) void loadStatus();
    } catch (error) {
      // The server kept the cap it last confirmed, so the control shows it again unless a
      // newer pick replaced this one.
      if (change === topGamesChangeRef.current) setTopGames(saves.confirmed);
      if (isUnansweredError(error)) {
        notifyError(t('management.grafana.topGames'), t('common.errors.changeNoAnswer'));
        void loadStatus();
      } else {
        notifyError(t('management.grafana.errors.updateTopGames'), error, {
          logLabel: 'Failed to update exported game count'
        });
      }
    } finally {
      saves.open -= 1;
      // An older pick that saved after a newer one was refused is what the server holds now.
      if (saves.open === 0) setTopGames(saves.confirmed);
    }
  };

  const handleScrapeIntervalChange = (value: string) => {
    setScrapeInterval(value);
  };

  const copyToClipboard = async (text: string, endpoint: string) => {
    if (await copyText(text)) {
      markCopied(endpoint);
      return;
    }

    // Low-stakes UI action with no other visible cue either way, so this stays silent rather than
    // becoming an accidental console.error.
    notifyError(t('management.grafana.errors.copyFailed'), undefined, {
      silent: true,
      logLabel: 'Failed to copy text'
    });
  };

  const apiBaseUrl = window.location.origin;

  const accessBadge =
    metricsSecurity != null ? (
      <SectionHeaderChip variant={metricsSecurity.requiresAuthentication ? 'success' : 'neutral'}>
        {metricsSecurity.requiresAuthentication
          ? t('management.grafana.securedOption')
          : t('management.grafana.publicOption')}
      </SectionHeaderChip>
    ) : (
      <span className="skeleton-shimmer rounded h-[1.0625rem] w-14" aria-hidden="true" />
    );

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.grafana.help.aboutTitle')}>
        {t('management.grafana.summary')}
      </HelpSection>

      <HelpSection title={t('management.grafana.help.metrics.title')} variant="subtle">
        <HelpDefinition
          items={[
            {
              term: t('management.grafana.help.metrics.cache.term'),
              description: t('management.grafana.help.metrics.cache.description')
            },
            {
              term: t('management.grafana.help.metrics.activity.term'),
              description: t('management.grafana.help.metrics.activity.description')
            },
            {
              term: t('management.grafana.help.metrics.events.term'),
              description: t('management.grafana.help.metrics.events.description')
            }
          ]}
        />
      </HelpSection>

      <HelpSection title={t('management.grafana.help.integration.title')} variant="subtle">
        {t('management.grafana.help.integration.description')}
      </HelpSection>

      <HelpNote type="info">{t('management.grafana.help.note')}</HelpNote>
    </HelpPopover>
  );

  const shownSecurity = metricsSecurity ?? UNREAD_SECURITY;
  const accessRow = (
    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
      <div>
        <span className="text-sm font-medium text-themed-primary">
          {t('management.grafana.accessMode')}
        </span>
        <p className="metrics-source-label">{t(METRICS_SOURCE_KEYS[shownSecurity.source])}</p>
      </div>
      <MetricsAccessSwitch security={shownSecurity} setSecurity={changeSecurity} />
    </div>
  );

  const controls = (
    <>
      {/* Until the rule is read, the card names no access mode and only holds the room for it. */}
      <div className="text-themed-muted text-sm mb-4">
        <HeldHeight loading={t('management.grafana.securedDescription')}>
          {metricsSecurity &&
            (metricsSecurity.requiresAuthentication
              ? t('management.grafana.securedDescription')
              : t('management.grafana.publicDescription'))}
        </HeldHeight>
      </div>

      {/* Endpoint access toolbar */}
      <div className="mb-4 p-3 rounded-lg border bg-themed-tertiary border-themed-secondary">
        {metricsSecurity === null ? (
          <HeldHeight loading={accessRow}>
            <LoadingSpinner inline size="sm" />
          </HeldHeight>
        ) : (
          accessRow
        )}
      </div>

      <div className="p-4 rounded-lg bg-themed-tertiary">
        <div className="flex items-center justify-between mb-2">
          <span className="text-sm font-medium text-themed-primary">
            {t('management.grafana.prometheusMetrics')}
          </span>
          <Button
            size="xs"
            variant={copiedEndpoint === 'prometheus' ? 'filled' : 'default'}
            color={copiedEndpoint === 'prometheus' ? 'green' : undefined}
            onClick={() => copyToClipboard(`${apiBaseUrl}/metrics`, 'prometheus')}
          >
            <span className="copy-button-label">
              <span>
                {copiedEndpoint === 'prometheus'
                  ? t('management.grafana.copied')
                  : t('common.copy')}
              </span>
              <span aria-hidden="true">{t('management.grafana.copied')}</span>
            </span>
          </Button>
        </div>
        <code className="text-xs block break-all px-3 py-2 rounded-md mb-2 font-mono bg-themed-secondary text-themed-secondary">
          {apiBaseUrl}/metrics
        </code>
        <p className="text-xs text-themed-muted">{t('management.grafana.prometheusFormat')}</p>
      </div>

      {/* Refresh and scrape rates - secondary tuning, collapsed by default so the
          endpoint access toggle and metrics URL read as the primary controls. */}
      <div className="mt-4">
        <AccordionSection
          title={t('management.grafana.pollingRates')}
          icon={RefreshCw}
          isExpanded={areRatesExpanded}
          onToggle={() => setAreRatesExpanded((prev) => !prev)}
          surface="well"
        >
          {/* Data Refresh Rate - Controls how often the app updates metrics */}
          <div className="p-3 rounded-lg border bg-themed-tertiary border-themed-secondary">
            <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
              <div className="flex items-center gap-2">
                <RefreshCw className="w-4 h-4 flex-shrink-0 text-themed-muted" />
                <div>
                  <span className="text-sm font-medium text-themed-primary">
                    {t('management.grafana.dataRefreshRate')}
                  </span>
                  <p className="text-xs text-themed-muted">
                    {t('management.grafana.dataRefreshRateDesc')}
                  </p>
                </div>
              </div>
              <DisabledActionGate
                disabled={mockMode}
                reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                label={t('management.grafana.dataRefreshRate')}
                className="block"
              >
                <HeldControl ready={loaded} className="flex-1">
                  <EnhancedDropdown
                    variant="button"
                    className={`w-full ${POLLING_DROPDOWN_WIDTH}`}
                    options={dataRefreshOptions}
                    value={dataRefreshRate}
                    onChange={handleDataRefreshChange}
                    disabled={mockMode}
                    placeholder={t('management.grafana.placeholders.selectRate')}
                    dropdownWidth="w-56"
                    alignRight={true}
                    dropdownTitle={t('management.grafana.dataRefreshRate')}
                    footerNote={t('management.grafana.dataRefreshFooter')}
                    footerIcon={Lightbulb}
                    cleanStyle={true}
                  />
                </HeldControl>
              </DisabledActionGate>
            </div>
          </div>

          {/* Prometheus Scrape Interval - Controls how often Prometheus pulls metrics */}
          <div className="mt-2 p-3 rounded-lg border bg-themed-tertiary border-themed-secondary">
            <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
              <div className="flex items-center gap-2">
                <Clock className="w-4 h-4 flex-shrink-0 text-themed-muted" />
                <div>
                  <span className="text-sm font-medium text-themed-primary">
                    {t('management.grafana.scrapeIntervalRate')}
                  </span>
                  <p className="text-xs text-themed-muted">
                    {t('management.grafana.scrapeIntervalRateDesc')}
                  </p>
                </div>
              </div>
              <EnhancedDropdown
                variant="button"
                className={POLLING_DROPDOWN_WIDTH}
                options={scrapeIntervalOptions}
                value={scrapeInterval}
                onChange={handleScrapeIntervalChange}
                placeholder={t('management.grafana.placeholders.selectInterval')}
                dropdownWidth="w-56"
                alignRight={true}
                dropdownTitle={t('management.grafana.scrapeIntervalTitle')}
                footerNote={t('management.grafana.scrapeIntervalRateFooter')}
                footerIcon={Lightbulb}
                cleanStyle={true}
              />
            </div>
          </div>

          {/* Top games exported - caps how many per-game series /metrics emits */}
          <div className="mt-2 p-3 rounded-lg border bg-themed-tertiary border-themed-secondary">
            <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
              <div className="flex items-center gap-2">
                <ListOrdered className="w-4 h-4 flex-shrink-0 text-themed-muted" />
                <div>
                  <span className="text-sm font-medium text-themed-primary">
                    {t('management.grafana.topGames')}
                  </span>
                  <p className="text-xs text-themed-muted">
                    {t('management.grafana.topGamesDesc')}
                  </p>
                </div>
              </div>
              <DisabledActionGate
                disabled={mockMode}
                reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                label={t('management.grafana.topGames')}
                className="block"
              >
                <HeldControl ready={loaded} className="flex-1">
                  <EnhancedDropdown
                    variant="button"
                    className={`w-full ${POLLING_DROPDOWN_WIDTH}`}
                    options={topGameOptions}
                    value={topGames}
                    onChange={handleTopGamesChange}
                    disabled={mockMode}
                    placeholder={t('management.grafana.placeholders.selectGameCount')}
                    dropdownWidth="w-56"
                    alignRight={true}
                    dropdownTitle={t('management.grafana.topGames')}
                    footerNote={t('management.grafana.topGamesFooter')}
                    footerIcon={Lightbulb}
                    cleanStyle={true}
                  />
                </HeldControl>
              </DisabledActionGate>
            </div>
          </div>
        </AccordionSection>
      </div>

      {/* Stale data warning - shown when scrape is faster than refresh */}
      {loaded && parseInt(scrapeInterval) < parseInt(dataRefreshRate) && (
        <p className="text-xs mt-2 px-3 flex items-center gap-1.5 text-themed-warning">
          <Lightbulb className="w-3 h-3 flex-shrink-0 icon-warning" />
          {t('management.grafana.staleDataWarning')}
        </p>
      )}

      {/* Prometheus Config & Query Examples - collapsible */}
      <div className="mt-4">
        <AccordionSection
          title={t('management.grafana.prometheusConfig')}
          icon={Settings}
          isExpanded={isConfigExpanded}
          onToggle={() => setIsConfigExpanded((prev) => !prev)}
          surface="well"
        >
          {/* Prometheus Configuration - shows config based on current auth state */}
          <div className="p-3 rounded-lg border bg-themed-tertiary border-themed-secondary">
            <p
              className={`text-xs text-themed-muted mb-3${metricsSecurity === null ? ' invisible' : ''}`}
            >
              {metricsSecurity?.requiresAuthentication
                ? t('management.grafana.prometheusConfigSecured')
                : t('management.grafana.prometheusConfigPublic')}
            </p>

            {/* Config content based on current auth state */}
            <div className="space-y-3">
              <div>
                <p className="text-xs font-medium text-themed-secondary mb-1.5">prometheus.yml</p>
                <div className="bg-themed-secondary p-2 rounded font-mono text-[10px] text-themed-muted">
                  <div>scrape_configs:</div>
                  <div className="ml-2">- job_name: &apos;lancache-manager&apos;</div>
                  <div className="ml-4">static_configs:</div>
                  <div className="ml-6">- targets: [&apos;lancache-manager:80&apos;]</div>
                  <div className="ml-4">scrape_interval: {scrapeInterval}s</div>
                  <div className="ml-4">metrics_path: &apos;/metrics&apos;</div>
                  {metricsSecurity?.requiresAuthentication && (
                    <>
                      <div className="ml-4 text-themed-success">authorization:</div>
                      <div className="ml-6 text-themed-success">type: Bearer</div>
                      <div className="ml-6 text-themed-success">
                        credentials: &apos;your-api-key-here&apos;
                      </div>
                    </>
                  )}
                </div>
              </div>
              {metricsSecurity?.requiresAuthentication && (
                <p className="text-xs text-themed-muted flex items-center gap-1.5">
                  <Lightbulb className="w-3 h-3 flex-shrink-0 icon-warning" />
                  {t('management.grafana.replaceApiKey')}
                </p>
              )}
              <p className="text-xs text-themed-muted flex items-center gap-1.5">
                <Lightbulb className="w-3 h-3 flex-shrink-0 icon-info" />
                {t('management.grafana.portInfo')}
              </p>
            </div>
          </div>

          {/* Grafana Query Examples */}
          <div className="mt-3 p-3 rounded-lg border bg-themed-tertiary border-themed-secondary">
            <p className="text-sm font-medium text-themed-primary mb-2">
              {t('management.grafana.queryExamples')}
            </p>
            <div className="space-y-2 break-words">
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.hitRate')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  lancache_cache_hit_ratio * 100
                </code>
              </div>
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.bandwidthSaved')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  increase(lancache_cache_hit_bytes_total[24h])
                </code>
              </div>
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.cacheUsage')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  lancache_cache_used_bytes / 1024 / 1024 / 1024
                </code>
              </div>
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.peakHour')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  lancache_peak_hour
                </code>
              </div>
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.hourlyDownloads')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  lancache_hourly_downloads
                </code>
              </div>
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.growthRate')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  lancache_cache_growth_daily_bytes / 1024 / 1024 / 1024
                </code>
              </div>
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.daysUntilFull')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  lancache_cache_days_until_full
                </code>
              </div>
              <div className="bg-themed-secondary p-2 rounded">
                <p className="text-[10px] text-themed-muted mb-1">
                  # {t('management.grafana.queries.eventBytes')}
                </p>
                <code className="text-[10px] font-mono text-themed-secondary">
                  topk(8, lancache_event_bytes)
                </code>
              </div>
            </div>
          </div>
        </AccordionSection>
      </div>
    </>
  );

  return (
    <AccordionSection
      title={t('management.grafana.title')}
      shortTitle={t('management.grafana.titleShort')}
      titleAccessory={helpAccessory}
      icon={Link}
      isExpanded={expanded}
      onToggle={() => setExpanded((prev) => !prev)}
      badge={loadError !== null ? expanded ? undefined : <SectionErrorChip /> : accessBadge}
    >
      {loadError !== null && (
        <ErrorBlock
          title={t('management.grafana.errors.loadMetricsStatus')}
          message={loadError}
          retryLabel={t('common.retry')}
          onRetry={() => loadStatus()}
          retrying={statusLoading}
          className={loaded ? 'mb-4' : undefined}
        />
      )}
      {(loadError === null || loaded) && controls}
    </AccordionSection>
  );
};

export default GrafanaEndpoints;
