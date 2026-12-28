// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useMemo, useEffect, useLayoutEffect, useCallback, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { ChevronLeft, Download, Network } from 'lucide-react';
import { GroupHeading } from '@components/ui/GroupHeading';
import { TabPanel } from '@components/features/management/TabPanel';
import { Card } from '@components/ui/Card';
import { Button } from '@components/ui/Button';
import Badge from '@components/ui/Badge';
import { Alert } from '@components/ui/Alert';
import { Checkbox } from '@components/ui/Checkbox';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { SearchInput } from '@components/ui/SearchInput';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { EmptyState } from '@components/ui/ManagerCard';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import ListRow from '@components/common/ListRow';
import ListRowSkeleton from '@components/common/ListRowSkeleton';
import PaneSkeleton from '@components/common/PaneSkeleton';
import { useIsDesktop } from '@hooks/useMediaQuery';
import { useHeldValue } from '@hooks/useHeldValue';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useSelectionSet } from '@hooks/useSelectionSet';
import { useTimeoutCallback } from '@hooks/useTimeoutCallback';
import { useClientGroups } from '@contexts/useClientGroups';
import { useClientHostnames } from '@contexts/useClientHostnames';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useStats, useDownloads } from '@contexts/DashboardDataContext/hooks';
import ApiService from '@services/api.service';
import { ApiError } from '@services/apiError';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import { useKnownClientIps } from '@/hooks/useKnownClientIps';
import ClientPane from './ClientPane';
import HostnameLookupPane from './HostnameLookupPane';
import PrefillTrafficPane from './PrefillTrafficPane';
import { MODE_LABEL_KEYS, buildRuleList, serializeRules } from './clientsSave';
import type { SignalREventName } from '@contexts/SignalRContext/types';
import type { PersistentPrefillServiceId } from '@components/features/prefill/persistentPrefillTypes';
import type { ClientEntry, ClientsFilter, ClientsPick, RuleChange, SaveRules } from './types';
import type { ClientExclusionRule, ClientGroup, StatsExclusionsResponse } from '../../../../types';
import '../managementSectionContent.css';
import './ClientsSection.css';

// A saved rule change raises DownloadsRefresh, and so does a log processing run, the end-of-activity
// edge and an eviction reset. Each daemon's prefill history event fires when one of its runs ends,
// which can change which service's last run recorded no address. The reload is one small request,
// so it answers the name rather than filtering on a reason.
const CLIENT_EXCLUSION_EVENTS: readonly SignalREventName[] = [
  'DownloadsRefresh',
  'PrefillHistoryUpdated',
  'EpicPrefillHistoryUpdated',
  'BattleNetPrefillHistoryUpdated',
  'RiotPrefillHistoryUpdated',
  'XboxPrefillHistoryUpdated'
];

// The events above can land within a moment of each other, so the burst collapses into one load.
const REFRESH_DEBOUNCE_MS = 1000;

const LIST_FILTERS: readonly ClientsFilter[] = ['all', 'named', 'unnamed', 'notCounted'];

const pickKey = (pick: ClientsPick): string => {
  switch (pick.kind) {
    case 'group':
      return `group:${pick.id}`;
    case 'address':
      return `ip:${pick.ip}`;
    case 'new':
      return pick.key;
    case 'prefill':
    case 'hostnames':
      return pick.kind;
  }
};

interface ClientsSectionProps {
  isAdmin: boolean;
  authMode: string;
  mockMode: boolean;
  onError: (message: string, error?: unknown) => void;
  onSuccess: (message: string) => void;
}

const ClientsSection: React.FC<ClientsSectionProps> = ({
  isAdmin,
  mockMode,
  onError,
  onSuccess
}) => {
  const { t } = useTranslation();
  const isDesktop = useIsDesktop();
  const { clientGroups, loading, error, loaded, deleteClientGroup, refreshGroups } =
    useClientGroups();
  const {
    enabled: hostnamesEnabled,
    loading: hostnamesLoading,
    loaded: hostnamesLoaded,
    getHostnameForIp
  } = useClientHostnames();
  const { refreshStats } = useStats();
  const { refreshDownloads } = useDownloads();
  const { on, off, isConnected } = useSignalR();
  const scheduleReload = useTimeoutCallback(REFRESH_DEBOUNCE_MS);

  // ALL client IPs without time filtering - management sections should not be affected by time
  // filters - kept current as client groups change.
  const {
    clientIps: allClientIps,
    loading: loadingClients,
    loaded: addressesLoaded,
    error: addressesError,
    refresh: refreshAddresses
  } = useKnownClientIps();

  // The rule list as the server last answered it, with the version naming it. Every pane's PUT is
  // built from this plus only that pane's change, never from another pane's draft, and sends this
  // version so a list another session saved since is refused rather than overwritten.
  const [savedExcludedRules, setSavedExcludedRules] = useState<ClientExclusionRule[]>([]);
  const savedRulesRef = useRef<{ rules: ClientExclusionRule[]; version: string }>({
    rules: [],
    version: ''
  });
  // Only a read carries it; a save's answer leaves it empty, so a save never replaces it.
  const [unmeasuredPrefillPlatforms, setUnmeasuredPrefillPlatforms] = useState<
    PersistentPrefillServiceId[]
  >([]);
  // Only a read carries it, like the list above.
  const [lastRunBeforeAddressesUtc, setLastRunBeforeAddressesUtc] = useState<string>();
  // Keeps Retry busy until the newest read ends.
  const [loadingExcluded, setLoadingExcluded] = useState(false);
  const [excludedLoadError, setExcludedLoadError] = useState<string | null>(null);
  // Mount, reconnect, the exclusion event and Retry can each start a read; only the newest writes.
  const excludedRequestRef = useRef(0);
  // A read that lands while a save runs, or that began before one, holds a list older than the
  // save's answer, so it never replaces it.
  const savingExcludedRef = useRef(false);
  const savesStartedRef = useRef(0);
  // The lists this page sent since the server last answered a save, serialized. A save refused while
  // the server holds one of them was refused over this page's own save, whose answer was lost.
  const sentRulesRef = useRef<string[]>([]);
  // The server replaces the whole list and refuses a version older than its own, so the panes'
  // PUTs run one at a time, each built from the list and version the previous answer left.
  const ruleChainRef = useRef<Promise<void>>(Promise.resolve());

  const loadExcludedIps = useCallback(
    async (showLoading: boolean) => {
      if (!isAdmin) return;
      // Mock mode has no stored exclusion rules behind it, so the list stays as the state default
      // rather than showing a real machine's hidden clients.
      if (mockMode) return;
      const request = ++excludedRequestRef.current;
      const savesAtStart = savesStartedRef.current;
      if (showLoading) setLoadingExcluded(true);
      try {
        const response = await ApiService.getStatsExclusions();
        if (request !== excludedRequestRef.current) return;
        setExcludedLoadError(null);
        // No save writes this list, so a save in flight does not make it older.
        setUnmeasuredPrefillPlatforms(response.unmeasuredPrefillPlatforms);
        setLastRunBeforeAddressesUtc(response.lastRunBeforeAddressesUtc);
        if (savingExcludedRef.current || savesStartedRef.current !== savesAtStart) return;
        // Replaces the list even while a pane holds a draft: the panes keep their own edits, and a
        // Save built from an older list would erase what another session saved since.
        savedRulesRef.current = { rules: response.rules, version: response.version };
        setSavedExcludedRules(response.rules);
      } catch (err) {
        if (request !== excludedRequestRef.current) return;
        setExcludedLoadError(getErrorMessage(err));
      } finally {
        // Not gated on showLoading: a background read that supersedes the mount read has to end
        // the loading state the mount read started.
        if (request === excludedRequestRef.current) setLoadingExcluded(false);
      }
    },
    [isAdmin, mockMode]
  );

  useEffect(() => {
    loadExcludedIps(true);
  }, [loadExcludedIps]);

  // Another session saving the list changes what this page shows. A background reload never raises
  // the loading flag, so it neither blanks the list nor disables the controls the user is holding.
  const reloadExclusions = useCallback(() => {
    if (savingExcludedRef.current) return;
    void loadExcludedIps(false);
  }, [loadExcludedIps]);

  // Events raised while the socket was down are never delivered, so a genuine reconnect reloads.
  useReconnectRefetch(isConnected, reloadExclusions);

  useEffect(() => {
    const handleExclusionsChanged = () => {
      scheduleReload(reloadExclusions);
    };

    CLIENT_EXCLUSION_EVENTS.forEach((eventName) => on(eventName, handleExclusionsChanged));

    return () => {
      CLIENT_EXCLUSION_EVENTS.forEach((eventName) => off(eventName, handleExclusionsChanged));
    };
  }, [on, off, reloadExclusions, scheduleReload]);

  const sendRuleChanges: SaveRules = useCallback(
    (changes: RuleChange[]) => {
      const run = async (): Promise<ClientExclusionRule[] | null> => {
        // Mock mode shows generated data, so nothing done on it reaches the real server.
        if (mockMode) return null;
        savingExcludedRef.current = true;
        ++savesStartedRef.current;
        const send = (): Promise<StatsExclusionsResponse> => {
          const list = buildRuleList(savedRulesRef.current.rules, changes);
          sentRulesRef.current.push(serializeRules(list));
          return ApiService.updateStatsExclusionRules(list, savedRulesRef.current.version);
        };
        try {
          let response: StatsExclusionsResponse;
          try {
            response = await send();
          } catch (err: unknown) {
            if (!(err instanceof ApiError) || err.kind !== 'conflict') throw err;
            const current = await ApiService.getStatsExclusions(
              AbortSignal.timeout(SAVE_TIMEOUT_MS)
            );
            if (!sentRulesRef.current.includes(serializeRules(current.rules))) throw err;
            savedRulesRef.current = { rules: current.rules, version: current.version };
            response = await send();
          }
          // The answer's version, not the last load's: a save queued behind this one starts before
          // the reload below can answer, so only this answer names the list it is built from.
          savedRulesRef.current = { rules: response.rules, version: response.version };
          sentRulesRef.current = [];
          setSavedExcludedRules(response.rules);
          void refreshStats(true);
          void refreshDownloads();
          return response.rules;
        } catch (err: unknown) {
          // A refusal is an answer too: none of the lists sent so far can still land.
          if (err instanceof ApiError && err.kind === 'conflict') sentRulesRef.current = [];
          throw err;
        } finally {
          savingExcludedRef.current = false;
          // Reloads were held off while the save ran.
          reloadExclusions();
        }
      };
      const next = ruleChainRef.current.then(run, run);
      ruleChainRef.current = next.then(
        () => undefined,
        () => undefined
      );
      return next;
    },
    [mockMode, refreshStats, refreshDownloads, reloadExclusions]
  );

  // ---- The list ----

  const groupedIps = useMemo(() => {
    const ips = new Set<string>();
    clientGroups.forEach((g) => g.memberIps.forEach((ip) => ips.add(ip)));
    return ips;
  }, [clientGroups]);

  // Every address without a nickname, including one that has a rule and has sent no traffic yet.
  const unnamedIps = useMemo(() => {
    const ips = new Set(allClientIps.filter((ip: string) => !groupedIps.has(ip)));
    savedExcludedRules.forEach((rule: ClientExclusionRule) => {
      if (rule.ip !== '' && !groupedIps.has(rule.ip)) ips.add(rule.ip);
    });
    return [...ips].sort((a, b) => a.localeCompare(b));
  }, [allClientIps, groupedIps, savedExcludedRules]);

  // The picker offers every address the install knows about, named or not.
  const allKnownIps = useMemo(() => {
    const ips = new Set([...allClientIps, ...groupedIps, ...unnamedIps]);
    return [...ips].sort((a, b) => a.localeCompare(b));
  }, [allClientIps, groupedIps, unnamedIps]);

  const entries: ClientEntry[] = useMemo(
    () => [
      ...[...clientGroups]
        .sort((a: ClientGroup, b: ClientGroup) => a.nickname.localeCompare(b.nickname))
        .map(
          (group: ClientGroup): ClientEntry => ({
            pick: { kind: 'group', id: group.id },
            key: `group:${group.id}`,
            group,
            ips: group.memberIps
          })
        ),
      ...unnamedIps.map(
        (ip: string): ClientEntry => ({
          pick: { kind: 'address', ip },
          key: `ip:${ip}`,
          group: null,
          ips: [ip]
        })
      )
    ],
    [clientGroups, unnamedIps]
  );

  // The right-hand word of a row: what its all-traffic rules do. Prefill traffic is one setting for
  // every address, on its own pinned row, so no client row speaks for it.
  const ruleWord = (ips: string[]): string | undefined => {
    const ruled = savedExcludedRules.filter(
      (rule: ClientExclusionRule) => rule.traffic === 'all' && ips.includes(rule.ip)
    );
    if (ruled.length === 0) return undefined;
    const modes = [...new Set(ruled.map((rule: ClientExclusionRule) => rule.mode))];
    const everyAddress = ips.every((ip: string) =>
      ruled.some((rule: ClientExclusionRule) => rule.ip === ip)
    );
    return modes.length === 1 && everyAddress
      ? t(MODE_LABEL_KEYS[modes[0]])
      : t('management.sections.clients.list.mixed');
  };

  const matchesFilter = (entry: ClientEntry, filter: ClientsFilter): boolean => {
    switch (filter) {
      case 'all':
        return true;
      case 'named':
        return entry.group !== null;
      case 'unnamed':
        return entry.group === null;
      case 'notCounted':
        return savedExcludedRules.some(
          (rule: ClientExclusionRule) => rule.traffic === 'all' && entry.ips.includes(rule.ip)
        );
    }
  };

  const [filter, setFilter] = useState<ClientsFilter>('all');
  const [query, setQuery] = useState('');
  const needle = query.trim().toLowerCase();
  const matchesSearch = (entry: ClientEntry): boolean =>
    needle === '' ||
    [
      entry.group?.nickname ?? '',
      entry.group?.description ?? '',
      ...entry.ips,
      ...entry.ips.map((ip: string) => getHostnameForIp(ip) ?? '')
    ].some((text: string) => text.toLowerCase().includes(needle));
  const shownEntries = entries.filter(
    (entry: ClientEntry) => matchesFilter(entry, filter) && matchesSearch(entry)
  );

  // Keys are addresses rather than positions, so a selection survives a filter change.
  const unnamedSelection = useSelectionSet<string>();
  // An address that gains a nickname leaves the unnamed rows; reading the selection back through
  // the current list keeps a stale key out of the count and out of the new pane.
  const selectedUnnamedIps = unnamedIps.filter((ip: string) => unnamedSelection.isSelected(ip));

  // ---- The pick ----

  const [pick, setPick] = useState<ClientsPick | null>(null);
  const [phoneView, setPhoneView] = useState<'list' | 'detail'>('list');
  const newEntriesRef = useRef(0);
  // Counts the panes left for another row. A save can answer after its pane was left, and it must
  // not take the person away from the row picked since.
  const panesLeftRef = useRef(0);
  // The server's version is never empty, so an empty one means no read has answered yet.
  const rulesLoaded = mockMode || savedRulesRef.current.version !== '';
  const loadingLists = loading || loadingClients || !rulesLoaded;
  const nicknamesUnread = error !== null && !loaded;
  const rulesUnread = excludedLoadError !== null && !rulesLoaded;
  const addressesUnread = addressesError !== null && !addressesLoaded;
  // Without the addresses nobody knows how many clients have no nickname.
  const countUnread = (key: ClientsFilter): boolean =>
    addressesUnread && (key === 'all' || key === 'unnamed');
  const namesRead = mockMode || hostnamesLoaded;
  // Desktop opens on the first client, or on the Prefill traffic pane when there is none; a phone
  // opens on the list with nothing picked. Unknown while the lists load, so no row is drawn
  // selected and then moved when they land.
  const defaultPick: ClientsPick | null = useMemo(
    () =>
      isDesktop && !loadingLists && !nicknamesUnread
        ? (entries[0]?.pick ?? { kind: 'prefill' })
        : null,
    [isDesktop, loadingLists, nicknamesUnread, entries]
  );
  const shownPick = pick ?? defaultPick;
  const shownKey = shownPick === null ? null : pickKey(shownPick);
  // Stored once known: a rename or a new nickname can put another client first in the list, and the
  // open pane must not move to it.
  useLayoutEffect(() => {
    if (pick === null && defaultPick !== null) setPick(defaultPick);
  }, [pick, defaultPick]);

  // The checked addresses seeded the new-entry pane, so they stay checked while it is open and
  // clear once it is left, by its save or by another pick.
  const movePick = (next: ClientsPick): void => {
    if (pick?.kind === 'new' && next.kind !== 'new') unnamedSelection.clear();
    setPick(next);
  };

  const choose = (next: ClientsPick): void => {
    if (pickKey(next) !== shownKey) panesLeftRef.current += 1;
    movePick(next);
    setPhoneView('detail');
  };

  const openNewEntry = (): void => {
    newEntriesRef.current += 1;
    choose({ kind: 'new', key: `new:${newEntriesRef.current}`, ips: selectedUnnamedIps });
  };

  // A nickname deleted or cleared from another session closes its pane, and the first row takes
  // its place. Before paint, so the pane never draws a frame for a client that is gone.
  const deletedHereRef = useRef<number | null>(null);
  const shownGroupId = shownPick?.kind === 'group' ? shownPick.id : null;
  useLayoutEffect(() => {
    if (shownGroupId === null || loading || error !== null) return;
    if (clientGroups.some((group: ClientGroup) => group.id === shownGroupId)) return;
    setPick(null);
    setPhoneView('list');
    if (deletedHereRef.current === shownGroupId) return;
    onError(t('management.sections.clients.errors.nicknameDeletedWhileEditing'));
  }, [shownGroupId, loading, error, clientGroups, onError, t]);

  // ---- Delete nickname ----

  const [deleteConfirmGroup, setDeleteConfirmGroup] = useState<ClientGroup | null>(null);
  const shownDeleteGroup = useHeldValue(deleteConfirmGroup);
  const [deletingGroup, setDeletingGroup] = useState(false);
  const [deleteGroupError, setDeleteGroupError] = useState<ChangeFailure | null>(null);

  const askDeleteGroup = (group: ClientGroup): void => {
    setDeleteGroupError(null);
    setDeleteConfirmGroup(group);
  };

  const confirmDeleteGroup = async (): Promise<void> => {
    if (deleteConfirmGroup === null || deletingGroup) return;
    setDeletingGroup(true);
    deletedHereRef.current = deleteConfirmGroup.id;
    try {
      await deleteClientGroup(deleteConfirmGroup.id);
      onSuccess(
        t('management.sections.clients.deletedNickname', { nickname: deleteConfirmGroup.nickname })
      );
      setDeleteConfirmGroup(null);
    } catch (err) {
      // A delete that got no answer may still land, and it is this page's own then, so its mark stays.
      if (!isUnansweredError(err)) deletedHereRef.current = null;
      setDeleteGroupError(
        failedWith(changeFailure(t('management.sections.clients.errors.deleteNicknameFailed'), err))
      );
    } finally {
      setDeletingGroup(false);
    }
  };

  // ---- Pinned rows ----

  const prefillRule = savedExcludedRules.find(
    (rule: ClientExclusionRule) => rule.ip === '' && rule.traffic === 'prefill'
  );
  // No stored rule is Count.
  const prefillSummary = t(
    prefillRule === undefined ? MODE_LABEL_KEYS.count : MODE_LABEL_KEYS[prefillRule.mode]
  );
  const namedByLookup = unnamedIps.filter((ip: string) => getHostnameForIp(ip) !== null).length;

  // ---- Rows ----

  // The line of an address without a name. Until the names are read nobody knows that it has none,
  // so the line only keeps its room.
  const noNameLine: React.ReactNode = namesRead ? (
    t('management.sections.clients.list.noName')
  ) : hostnamesLoading ? (
    <span className="text-skeleton skeleton-shimmer w-16" />
  ) : (
    '\u00a0'
  );

  const entryLine = (entry: ClientEntry): React.ReactNode => {
    if (entry.group !== null) {
      return entry.ips.length > 2
        ? t('management.sections.clients.list.addressCount', { count: entry.ips.length })
        : entry.ips.length === 0
          ? t('management.sections.clients.noAddressesYet')
          : entry.ips.join(', ');
    }
    return getHostnameForIp(entry.ips[0]) === null
      ? noNameLine
      : t('management.sections.clients.list.nameFromDns', { address: entry.ips[0] });
  };

  const counts: Record<ClientsFilter, number> = {
    all: entries.length,
    named: entries.filter((entry: ClientEntry) => matchesFilter(entry, 'named')).length,
    unnamed: entries.filter((entry: ClientEntry) => matchesFilter(entry, 'unnamed')).length,
    notCounted: entries.filter((entry: ClientEntry) => matchesFilter(entry, 'notCounted')).length
  };

  const detailContent = (): React.ReactNode => {
    if (shownPick === null) return null;
    const panesLeft = panesLeftRef.current;
    switch (shownPick.kind) {
      case 'prefill':
        return (
          <PrefillTrafficPane
            rules={savedExcludedRules}
            unmeasuredPrefillPlatforms={unmeasuredPrefillPlatforms}
            lastRunBeforeAddressesUtc={lastRunBeforeAddressesUtc}
            mockMode={mockMode}
            saveRules={sendRuleChanges}
          />
        );
      case 'hostnames':
        return (
          <HostnameLookupPane
            mockMode={mockMode}
            addressesUnread={addressesUnread}
            unnamedCount={unnamedIps.length}
            namedCount={namedByLookup}
            onSuccess={onSuccess}
          />
        );
      case 'group':
      case 'address':
      case 'new':
        // A nickname created here whose reload failed: its pane waits for the list that holds it.
        if (
          shownPick.kind === 'group' &&
          !clientGroups.some((group: ClientGroup) => group.id === shownPick.id)
        ) {
          return <PaneSkeleton lines={1} />;
        }
        return (
          <ClientPane
            // Keyed by the client it shows, so picking another row drops an unsaved draft and a
            // new entry keeps its pane through both writes of its save.
            key={pickKey(shownPick)}
            groupId={shownPick.kind === 'group' ? shownPick.id : null}
            initialIps={
              shownPick.kind === 'address'
                ? [shownPick.ip]
                : shownPick.kind === 'new'
                  ? shownPick.ips
                  : []
            }
            isNew={shownPick.kind === 'new'}
            rules={savedExcludedRules}
            knownIps={allKnownIps}
            addressesUnread={addressesUnread}
            noNameLine={noNameLine}
            mockMode={mockMode}
            saveRules={sendRuleChanges}
            onSaved={(next: ClientsPick) => {
              if (panesLeftRef.current === panesLeft) movePick(next);
            }}
            onDelete={askDeleteGroup}
          />
        );
    }
  };

  // The context stores the reason sentence, so it goes to the box as it is.
  const nicknamesErrorBox = error !== null && (
    <ErrorBlock
      title={t('management.sections.clients.errors.failedToLoadNicknames')}
      message={error}
      retryLabel={t('common.retry')}
      onRetry={() => refreshGroups()}
      className={nicknamesUnread ? undefined : 'mb-4'}
    />
  );
  const rulesErrorBox = excludedLoadError !== null && (
    <ErrorBlock
      title={t('management.sections.clients.errors.failedToLoadExcluded')}
      message={excludedLoadError}
      retryLabel={t('common.retry')}
      onRetry={() => loadExcludedIps(true)}
      retrying={loadingExcluded}
      className={rulesUnread ? undefined : 'mb-4'}
    />
  );
  const addressesErrorBox = addressesError !== null && (
    <ErrorBlock
      title={t('management.sections.clients.errors.failedToLoadIps')}
      message={addressesError}
      retryLabel={t('common.retry')}
      onRetry={() => refreshAddresses()}
      className="mb-4"
    />
  );

  const cardBody = (): React.ReactNode => {
    if (!isAdmin) {
      return (
        <div className="pane-body">
          <Alert color="warning">
            <span className="text-sm">{t('management.sections.clients.authenticateToManage')}</span>
          </Alert>
        </div>
      );
    }
    // Without the nickname list the picker cannot tell which addresses another client holds, so
    // nothing else is drawn until it has been read once.
    if (nicknamesUnread) return <div className="pane-body">{nicknamesErrorBox}</div>;
    // A rule PUT replaces the whole list, so no pane may save on top of a list that never loaded.
    if (rulesUnread) return <div className="pane-body">{rulesErrorBox}</div>;
    // While the lists are read the split view is drawn as it will be, with placeholders where the
    // words, counts, rows and pane go, so the card and its controls hold still when they land.
    const paneKey = loadingLists ? 'loading' : (shownKey ?? 'none');
    return (
      <div className="split-view clients-split" data-phone-view={phoneView}>
        <section className="split-view-list" aria-label={t('management.sections.clients.title')}>
          <div className="split-view-list-inner">
            {/* Page-wide settings sit above the search, which filters only the clients below it. */}
            <ul className="list-rows list-rows--settings">
              <ListRow
                quiet
                lead={<Download className="list-row__icon" aria-hidden="true" />}
                title={t('management.sections.clients.list.prefillTraffic')}
                trailing={loadingLists ? undefined : prefillSummary}
                line={null}
                selected={shownKey === 'prefill'}
                onSelect={() => choose({ kind: 'prefill' })}
              />
              <ListRow
                quiet
                lead={<Network className="list-row__icon" aria-hidden="true" />}
                title={t('management.sections.clients.list.hostnameLookup')}
                trailing={
                  loadingLists || !namesRead
                    ? undefined
                    : !hostnamesEnabled
                      ? t('management.sections.clients.hostnames.disabled')
                      : addressesUnread
                        ? t('management.sections.clients.hostnames.enabled')
                        : t('management.sections.clients.list.hostnameSummary', {
                            count: namedByLookup
                          })
                }
                line={null}
                selected={shownKey === 'hostnames'}
                onSelect={() => choose({ kind: 'hostnames' })}
              />
            </ul>
            <div className="split-view-tools">
              <SearchInput
                value={query}
                onChange={(event: React.ChangeEvent<HTMLInputElement>) =>
                  setQuery(event.target.value)
                }
                onClear={() => setQuery('')}
                placeholder={t('management.sections.clients.searchPlaceholder')}
                aria-label={t('management.sections.clients.searchPlaceholder')}
              />
              <SegmentedControl
                showLabels
                fullWidth
                size="md"
                value={filter}
                onChange={(value: string) => {
                  const next = LIST_FILTERS.find((candidate: ClientsFilter) => candidate === value);
                  if (next !== undefined) setFilter(next);
                }}
                options={LIST_FILTERS.map((key: ClientsFilter) => ({
                  value: key,
                  label: (
                    <>
                      {t(`management.sections.clients.filters.${key}`)}
                      <Badge
                        variant="neutral"
                        className={countUnread(key) ? 'badge-count invisible' : 'badge-count'}
                      >
                        {loadingLists ? (
                          <span>
                            <span className="text-skeleton skeleton-shimmer w-[1ch]" />
                          </span>
                        ) : (
                          counts[key]
                        )}
                      </Badge>
                    </>
                  )
                }))}
              />
            </div>
            <CustomScrollbar
              className="split-view-list-scroll"
              maxHeight="100%"
              paddingMode="none"
              radius="none"
            >
              {loadingLists ? (
                <ul className="list-rows list-rows--items">
                  <ListRowSkeleton />
                </ul>
              ) : shownEntries.length === 0 ? (
                <div className={countUnread(filter) ? 'invisible' : undefined}>
                  <EmptyState
                    variant="text"
                    title={
                      entries.length === 0 && !addressesUnread
                        ? t('management.sections.clients.noClientsYet')
                        : t('modals.clientGroup.emptyStates.noAddressMatches')
                    }
                  />
                </div>
              ) : (
                <ul
                  className="list-rows list-rows--items"
                  aria-label={t(`management.sections.clients.filters.${filter}`)}
                >
                  {shownEntries.map((entry: ClientEntry) => {
                    const hostname = entry.group === null ? getHostnameForIp(entry.ips[0]) : null;
                    return (
                      <ListRow
                        key={entry.key}
                        lead={null}
                        title={entry.group?.nickname ?? hostname ?? entry.ips[0]}
                        trailing={ruleWord(entry.ips)}
                        line={entryLine(entry)}
                        selected={shownKey === entry.key}
                        check={
                          entry.group === null ? (
                            <label className="clients-check pointer-target-44">
                              <Checkbox
                                checked={unnamedSelection.isSelected(entry.ips[0])}
                                onChange={() => unnamedSelection.toggle(entry.ips[0])}
                                aria-label={t('management.sections.clients.list.selectAddress', {
                                  address: entry.ips[0]
                                })}
                              />
                            </label>
                          ) : undefined
                        }
                        onSelect={() => choose(entry.pick)}
                      />
                    );
                  })}
                </ul>
              )}
            </CustomScrollbar>
            <div className="split-view-list-foot">
              <Button variant="default" size="md" fullWidth onClick={openNewEntry}>
                {selectedUnnamedIps.length === 0
                  ? t('management.sections.clients.addNickname')
                  : t('management.sections.clients.nameSelected', {
                      count: selectedUnnamedIps.length
                    })}
              </Button>
            </div>
          </div>
        </section>
        <div className="split-view-detail">
          {!isDesktop && (
            <div className="split-view-back">
              <Button
                variant="default"
                size="sm"
                className="pointer-target-44"
                leftSection={<ChevronLeft className="w-4 h-4" aria-hidden="true" />}
                onClick={() => setPhoneView('list')}
              >
                {t('user.panes.list.back')}
              </Button>
            </div>
          )}
          {/* One scroller for every pick, so its rail stays drawn; only the pane inside it is
              keyed by the pick. */}
          <CustomScrollbar
            scrollKey={paneKey}
            className="split-view-detail-scroll"
            contentClassName="clients-pane-flow"
            maxHeight="100%"
            paddingMode="none"
            radius="none"
          >
            <div key={paneKey} className="clients-shown-pane animate-fade-in-fast">
              {/* Every Clients pane's header shows one line under its name. */}
              {loadingLists ? <PaneSkeleton lines={1} /> : detailContent()}
            </div>
          </CustomScrollbar>
        </div>
      </div>
    );
  };

  return (
    <TabPanel tabId="clients">
      <GroupHeading label={t('management.sections.clients.groupManagement')} />
      {/* A later read or the address read that failed: the lists and the open pane stay, with the
          reason above them. */}
      {isAdmin && !nicknamesUnread && !rulesUnread && (
        <>
          {nicknamesErrorBox}
          {rulesErrorBox}
          {addressesErrorBox}
        </>
      )}
      <Card padding="none" className="split-view-card">
        {cardBody()}
      </Card>

      <ConfirmationModal
        opened={deleteConfirmGroup !== null}
        onClose={() => setDeleteConfirmGroup(null)}
        onConfirm={() => void confirmDeleteGroup()}
        title={t('management.sections.clients.deleteNickname')}
        confirmLabel={t('management.sections.clients.delete')}
        loading={deletingGroup}
      >
        <p className="text-themed-secondary">
          {t('management.sections.clients.deleteNicknameConfirm', {
            nickname: shownDeleteGroup?.nickname
          })}
        </p>

        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('management.sections.clients.deleteNicknameWarning')}</p>
        </Alert>
        {deleteGroupError !== null && (
          <Alert
            key={deleteGroupError.attempt}
            color="error"
            icon={null}
            title={deleteGroupError.title}
          >
            {deleteGroupError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </TabPanel>
  );
};

export default ClientsSection;
