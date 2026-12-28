// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import { formatBytes } from '@utils/formatters';
import { changeFailure, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { shownGameName } from '@utils/shownGameName';
import {
  useState,
  useMemo,
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  type ChangeEvent
} from 'react';
import { useTranslation } from 'react-i18next';
import { Modal } from '../../ui/Modal';
import { Button } from '../../ui/Button';
import { Tooltip } from '../../ui/Tooltip';
import Badge from '../../ui/Badge';
import { Alert } from '../../ui/Alert';
import { ErrorBlock } from '../../ui/ErrorBlock';
import { CollapsibleRegion } from '../../ui/CollapsibleRegion';
import { CustomScrollbar } from '../../ui/CustomScrollbar';
import { SearchInput } from '../../ui/SearchInput';
import { Check, Gamepad2, Database } from 'lucide-react';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { EmptyState } from '@components/ui/ManagerCard';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { CACHE_REASON_KEYS, type AppCacheStatus } from './cacheStatus';
import { resolveCacheStatus } from './cachedApps';
import { sameStoredValue } from '@components/features/user/preferenceDraftUtils';
import './GameSelectionModal.css';

export interface OwnedGame {
  appId: string;
  name: string;
}

interface ListedGame extends OwnedGame {
  /** True when the platform gave no name, so `name` already shows the app id. */
  unnamed?: boolean;
}

interface GameSelectionModalProps {
  opened: boolean;
  onClose: () => void;
  // Which platform's library is on screen. Only Steam gets the App ID import, whose IDs and
  // help text come from SteamPrefill and mean nothing on Epic, Xbox, Battle.net or Riot.
  serviceId: string;
  games: OwnedGame[];
  selectedAppIds: string[];
  onSave: (selectedIds: string[]) => Promise<void>;
  confirmDiscard?: boolean;
  isLoading?: boolean;
  cachedAppIds?: string[];
  outdatedAppIds?: string[];
  unknownAppIds?: string[];
  cacheApps?: readonly AppCacheStatus[];
  cacheMessage?: string | null;
  error?: string | null;
  /** What `error` failed at; left out, it is the library itself. */
  errorTitle?: string;
  isUsingCache?: boolean;
  onRescan?: () => Promise<void>;
  /** Drops every cached tag at once, for when the cache was emptied outside the app. */
  onClearAllCache?: () => Promise<void>;
  isClearingAllCache?: boolean;
  /** Why the last try to drop every cached tag failed. */
  clearCacheError?: ChangeFailure | null;
}

export function GameSelectionModal({
  opened,
  onClose,
  serviceId,
  games: ownedGames,
  selectedAppIds,
  onSave,
  confirmDiscard = false,
  isLoading = false,
  cachedAppIds = [],
  outdatedAppIds = [],
  unknownAppIds = [],
  cacheApps = [],
  cacheMessage = null,
  error = null,
  errorTitle,
  isUsingCache = false,
  onRescan,
  onClearAllCache,
  isClearingAllCache = false,
  clearCacheError = null
}: GameSelectionModalProps) {
  const { t } = useTranslation();
  // The platform can list a game it has no name for. Named here, so search, sort and the row agree.
  const games = useMemo(
    (): ListedGame[] =>
      ownedGames.map((game) =>
        game.name?.trim()
          ? game
          : { ...game, name: shownGameName(game.name, game.appId, t), unnamed: true }
      ),
    [ownedGames, t]
  );
  const { notifyError } = useErrorHandler();
  const [search, setSearch] = useState('');
  const [localSelected, setLocalSelected] = useState<Set<string>>(new Set());
  const [isSaving, setIsSaving] = useState(false);
  const [saveError, setSaveError] = useState<ChangeFailure | null>(null);
  const [isRescanning, setIsRescanning] = useState(false);
  const [hideCached, setHideCached] = useState(false);

  const handleRescan = useCallback(async () => {
    if (!onRescan || isRescanning) return;
    setIsRescanning(true);
    try {
      await onRescan();
    } finally {
      setIsRescanning(false);
    }
  }, [onRescan, isRescanning]);
  const [clearCacheConfirmOpen, setClearCacheConfirmOpen] = useState(false);
  const [discardConfirmOpen, setDiscardConfirmOpen] = useState(false);
  const gameListRef = useRef<HTMLDivElement>(null);
  const searchInputRef = useRef<HTMLInputElement>(null);
  const pendingFocusAppId = useRef<string | null>(null);
  const openedRef = useRef(false);
  const openEpochRef = useRef(0);
  const openingSelectionRef = useRef<Set<string>>(new Set());
  // The last save of this opening until the parent hands its picks in: what it sent, and the draft
  // it was sent from.
  const sentSaveRef = useRef<{ appIds: string[]; draft: Set<string> } | null>(null);

  // Create a Set for O(1) lookup
  const cachedAppIdsSet = useMemo(
    () => new Set(cachedAppIds.map((id) => id.toLowerCase())),
    [cachedAppIds]
  );
  const outdatedAppIdsSet = useMemo(
    () => new Set(outdatedAppIds.map((id) => id.toLowerCase())),
    [outdatedAppIds]
  );
  const unknownAppIdsSet = useMemo(
    () => new Set(unknownAppIds.map((id) => id.toLowerCase())),
    [unknownAppIds]
  );
  const cacheReasonByAppId = useMemo(
    () => new Map(cacheApps.map((app) => [app.appId.toLowerCase(), app.reason])),
    [cacheApps]
  );
  const updateSizeByAppId = useMemo(
    () => new Map(cacheApps.map((app) => [app.appId.toLowerCase(), app.downloadSize])),
    [cacheApps]
  );
  const gameIdSet = useMemo(() => new Set(games.map((g) => g.appId)), [games]);

  const canImportAppIds = serviceId === 'steam';

  // Import state
  const [showImport, setShowImport] = useState(false);
  const [importText, setImportText] = useState('');
  const [importResult, setImportResult] = useState<{
    added: number;
    alreadySelected: number;
    notInLibrary: string[];
  } | null>(null);

  // Reset local selection when modal opens - start fresh each time.
  // Run before paint so a click on Save cannot land between the draw and this sync.
  useLayoutEffect(() => {
    if (opened !== openedRef.current) openEpochRef.current += 1;
    if (opened && !openedRef.current) {
      const selection = new Set(selectedAppIds);
      // The draft and its discard baseline belong to this opening, not later parent refreshes.
      openingSelectionRef.current = selection;
      sentSaveRef.current = null;
      setSaveError(null);
      setLocalSelected(selection);
      setSearch('');
      setImportText('');
      setImportResult(null);
      setClearCacheConfirmOpen(false);
      setDiscardConfirmOpen(false);
    } else if (opened) {
      // A save from an earlier opening can store its picks while this one is open. The person's own
      // additions and removals move onto them, or the next save would erase what was just stored.
      // Picks this opening saved itself are judged from the draft they were sent from, or a game
      // removed while the save was out would come back.
      const sent = sentSaveRef.current;
      const baseline =
        sent && sameStoredValue(sent.appIds, selectedAppIds)
          ? sent.draft
          : openingSelectionRef.current;
      sentSaveRef.current = null;
      openingSelectionRef.current = new Set(selectedAppIds);
      setLocalSelected(
        (draft) =>
          new Set([
            ...selectedAppIds.filter((id) => draft.has(id) || !baseline.has(id)),
            ...[...draft].filter((id) => !baseline.has(id))
          ])
      );
    } else if (openedRef.current) {
      openingSelectionRef.current = new Set();
      setDiscardConfirmOpen(false);
    }
    openedRef.current = opened;
  }, [opened, selectedAppIds]);

  useEffect(
    () => () => {
      openEpochRef.current += 1;
      openedRef.current = false;
    },
    []
  );

  useEffect(() => {
    const appId = pendingFocusAppId.current;
    if (!appId) return;

    const buttons = gameListRef.current?.querySelectorAll<HTMLButtonElement>(
      'button[data-game-app-id]'
    );
    const button = Array.from(buttons ?? []).find(
      (candidate) => candidate.dataset.gameAppId === appId
    );
    button?.focus();
    pendingFocusAppId.current = null;
  }, [localSelected]);

  // Parse import text - supports comma-separated, JSON array, or newline-separated
  const parseImportText = useCallback((text: string): string[] => {
    const trimmed = text.trim();
    if (!trimmed) return [];

    // Try JSON array first
    if (trimmed.startsWith('[')) {
      try {
        const parsed = JSON.parse(trimmed);
        if (Array.isArray(parsed)) {
          return parsed
            .map((id: string | number) => String(id))
            .filter((id: string) => id.length > 0);
        }
      } catch {
        // Fall through to other parsing methods
      }
    }

    // Split by comma, newline, or space
    return trimmed
      .split(/[,\n\s]+/)
      .map((s: string) => s.trim())
      .filter((id: string) => id.length > 0);
  }, []);

  // Handle import
  const handleImport = useCallback(() => {
    const appIds = parseImportText(importText);
    if (appIds.length === 0) {
      setImportResult({ added: 0, alreadySelected: 0, notInLibrary: [] });
      return;
    }

    let added = 0;
    let alreadySelected = 0;
    const notInLibrary: string[] = [];

    // Counted before the selection is set: React can run a state updater after this handler ends.
    const next = new Set(localSelected);
    for (const appId of appIds) {
      if (!gameIdSet.has(appId)) {
        notInLibrary.push(appId);
      } else if (next.has(appId)) {
        alreadySelected++;
      } else {
        next.add(appId);
        added++;
      }
    }
    setLocalSelected(next);

    setImportResult({ added, alreadySelected, notInLibrary });
    if (added > 0) {
      setImportText('');
    }
  }, [importText, gameIdSet, localSelected, parseImportText]);

  // Search is shared by all three groups; selection and cache membership partition the result.
  const filteredGames = useMemo(() => {
    let filtered = games;

    // Filter by search
    if (search.trim()) {
      const searchLower = search.toLowerCase();
      filtered = filtered.filter(
        (game) =>
          game.name.toLowerCase().includes(searchLower) || game.appId.toString().includes(search)
      );
    }

    return filtered;
  }, [games, search]);

  // Count cached games for display
  const cachedCount = useMemo(
    () => games.filter((g) => cachedAppIdsSet.has(g.appId.toLowerCase())).length,
    [games, cachedAppIdsSet]
  );

  // The parent's selection can name an app the library no longer lists. A stale id would
  // otherwise inflate every count here and be handed straight back to the server on save.
  const selectedInLibrary = useMemo(
    () => [...localSelected].filter((id) => gameIdSet.has(id)),
    [localSelected, gameIdSet]
  );

  // An empty library means the games route answered with nothing, not that every pick is an orphan.
  // Filtering against it would post an empty list and erase the whole selection.
  const appIdsToSave = useMemo(
    () => (games.length > 0 ? selectedInLibrary : Array.from(localSelected)),
    [games.length, selectedInLibrary, localSelected]
  );
  const latestAppIdsRef = useRef(appIdsToSave);
  latestAppIdsRef.current = appIdsToSave;

  const selectionChanged = useMemo(() => {
    const openingSelection = openingSelectionRef.current;
    return (
      localSelected.size !== openingSelection.size ||
      [...localSelected].some((appId) => !openingSelection.has(appId))
    );
  }, [localSelected]);

  const cachedSelectedCount = useMemo(
    () =>
      selectedInLibrary.filter(
        (id) =>
          resolveCacheStatus(id, cachedAppIdsSet, outdatedAppIdsSet, unknownAppIdsSet) === 'cached'
      ).length,
    [selectedInLibrary, cachedAppIdsSet, outdatedAppIdsSet, unknownAppIdsSet]
  );

  // Sort: selected first, then alphabetically
  const sortedGames = useMemo(() => {
    return [...filteredGames].sort((a, b) => {
      const aSelected = localSelected.has(a.appId);
      const bSelected = localSelected.has(b.appId);
      if (aSelected && !bSelected) return -1;
      if (!aSelected && bSelected) return 1;
      return a.name.localeCompare(b.name);
    });
  }, [filteredGames, localSelected]);

  const selectedGames = useMemo(
    () => sortedGames.filter((game) => localSelected.has(game.appId)),
    [sortedGames, localSelected]
  );

  const cachedGames = useMemo(
    () =>
      hideCached
        ? []
        : sortedGames.filter(
            (game) =>
              !localSelected.has(game.appId) && cachedAppIdsSet.has(game.appId.toLowerCase())
          ),
    [sortedGames, localSelected, hideCached, cachedAppIdsSet]
  );

  const availableGames = useMemo(
    () =>
      sortedGames.filter(
        (game) => !localSelected.has(game.appId) && !cachedAppIdsSet.has(game.appId.toLowerCase())
      ),
    [sortedGames, localSelected, cachedAppIdsSet]
  );

  const shownGamesCount = selectedGames.length + cachedGames.length + availableGames.length;

  // Under an error box with a Retry, the busy button alone says that a read is out.
  const showLoadingList = isLoading && games.length === 0 && !(error && onRescan);
  // A library that could not be read has no size, and nobody knows whether it is empty.
  const libraryUnread = games.length === 0 && error !== null;
  const canRescan = onRescan !== undefined;

  // Five reasons the list can come up empty, first match wins. The search-with-a-selection branch
  // comes before the plain search ones because a selection the search has hidden is the one case
  // where the header still counts games the reader can see no row for. The last one names the
  // toggle by its on-screen label, which is why that label no longer flips between Show and Hide.
  const emptyState = useMemo(() => {
    if (games.length === 0) {
      return {
        title: t('prefill.gameSelection.libraryEmpty'),
        // The help says to press Rescan.
        subtitle: canRescan ? t('prefill.gameSelection.libraryEmptyHelp') : undefined
      };
    }
    if (search.trim() && selectedInLibrary.length > 0) {
      return {
        title: t('prefill.gameSelection.noGamesFound'),
        subtitle: t('prefill.gameSelection.selectedHiddenBySearch', {
          count: selectedInLibrary.length
        })
      };
    }
    if (search.trim() && hideCached) {
      return {
        title: t('prefill.gameSelection.noGamesFound'),
        subtitle: t('prefill.gameSelection.tryDifferentSearchOrShowCached')
      };
    }
    if (search.trim()) {
      return {
        title: t('prefill.gameSelection.noGamesFound'),
        subtitle: t('prefill.gameSelection.tryDifferentSearch')
      };
    }
    return {
      title: t('prefill.gameSelection.allCachedHidden'),
      subtitle: t('prefill.gameSelection.allCachedHiddenHelp')
    };
  }, [games.length, canRescan, search, hideCached, selectedInLibrary.length, t]);

  const toggleGame = useCallback((appId: string) => {
    pendingFocusAppId.current = appId;
    setLocalSelected((prev) => {
      const next = new Set(prev);
      if (next.has(appId)) {
        next.delete(appId);
      } else {
        next.add(appId);
      }
      return next;
    });
  }, []);

  const clearSearch = useCallback(() => {
    setSearch('');
    searchInputRef.current?.focus();
  }, []);

  // Adds the rows on screen across all groups to the selection, so a pick the search hides stays.
  // Hiding cached games has to keep them out of Select All too, or the button hands back a
  // selection the user asked not to see.
  const selectAll = useCallback(() => {
    const shown = [...selectedGames, ...cachedGames, ...availableGames].map((g) => g.appId);
    setLocalSelected((prev) => new Set([...prev, ...shown]));
  }, [selectedGames, cachedGames, availableGames]);

  const selectNone = useCallback(() => {
    setLocalSelected(new Set());
  }, []);

  const handleSave = useCallback(async () => {
    if (isSaving) return;
    const epoch = openEpochRef.current;
    const stillOpen = () => openedRef.current && openEpochRef.current === epoch;
    sentSaveRef.current = { appIds: appIdsToSave, draft: localSelected };
    setIsSaving(true);
    try {
      await onSave(appIdsToSave);
      if (!stillOpen()) return;
      setSaveError(null);
      // The list stays clickable while the save runs; a game picked or removed meanwhile stays on
      // screen, unsaved.
      if (!sameStoredValue(appIdsToSave, latestAppIdsRef.current)) return;
      setDiscardConfirmOpen(false);
      onClose();
    } catch (err) {
      const inPicker = stillOpen();
      const title = t('prefill.errors.saveSelectionFailed');
      if (inPicker) setSaveError(failedWith(changeFailure(title, err)));
      if (isUnansweredError(err)) {
        notifyError(t('prefill.gameSelection.title'), t('common.errors.changeNoAnswer'), {
          silent: inPicker
        });
      } else {
        notifyError(title, err, { logLabel: 'Failed to save selection', silent: inPicker });
      }
    } finally {
      setIsSaving(false);
    }
  }, [isSaving, appIdsToSave, localSelected, onSave, onClose, notifyError, t]);

  const handleDismiss = useCallback(() => {
    if (confirmDiscard && (isSaving || discardConfirmOpen)) return;
    if (confirmDiscard && selectionChanged) {
      setDiscardConfirmOpen(true);
      return;
    }
    onClose();
  }, [confirmDiscard, discardConfirmOpen, isSaving, onClose, selectionChanged]);

  const renderGameRow = (game: ListedGame, selected: boolean) => {
    const appKey = game.appId.toLowerCase();
    const cacheState = resolveCacheStatus(
      game.appId,
      cachedAppIdsSet,
      outdatedAppIdsSet,
      unknownAppIdsSet
    );
    const cacheReason = cacheState === 'unknown' ? cacheReasonByAppId.get(appKey) : null;
    const cacheReasonId = cacheReason
      ? `game-cache-reason-${encodeURIComponent(game.appId)}`
      : undefined;
    // The Cached pane already says a game is cached, so the word only appears once the game has
    // moved into Selected. States that still need a download show in every pane.
    const updateSize = updateSizeByAppId.get(appKey);
    const cacheStatus =
      cacheState === 'cached' && selected
        ? { className: 'cache-hit', label: t('prefill.gameSelection.cachedBadge') }
        : cacheState === 'outdated'
          ? {
              className: 'cache-miss',
              label:
                updateSize !== undefined && updateSize > 0
                  ? t('prefill.gameSelection.updateAvailableWithSize', {
                      size: formatBytes(updateSize)
                    })
                  : t('prefill.gameSelection.updateAvailable')
            }
          : cacheState === 'unknown'
            ? { className: 'cache-miss', label: t('prefill.gameSelection.statusUnknown') }
            : null;

    return (
      <div
        key={game.appId}
        className={`game-selection-modal__row w-full flex items-center min-h-[44px] transition-[background-color] duration-150 ease-out ${
          selected
            ? 'bg-[var(--theme-selected-bg)] hover:bg-[var(--theme-selected-bg-hover)]'
            : 'bg-transparent hover:bg-[var(--theme-bg-tertiary)]'
        }`}
      >
        <Button
          type="button"
          variant="transparent"
          data-game-app-id={game.appId}
          aria-pressed={selected}
          aria-describedby={cacheReasonId}
          onClick={() => toggleGame(game.appId)}
          className="game-selection-modal__row-select flex-1 min-w-0 !rounded-none flex items-center gap-3 text-left bg-transparent hover:bg-transparent focus-visible:outline focus-visible:outline-2 focus-visible:outline-offset-[-2px] focus-visible:outline-[var(--theme-border-focus)]"
        >
          <div
            className={`flex-shrink-0 w-5 h-5 rounded flex items-center justify-center border-2 ${
              selected
                ? 'bg-[var(--theme-primary)] border-[var(--theme-primary)]'
                : 'bg-transparent border-[var(--theme-border-primary)]'
            }`}
          >
            {selected && <Check className="h-3 w-3 text-[var(--theme-button-text)]" />}
          </div>
          <div className="flex-1 min-w-0">
            <Tooltip content={game.name} position="top" className="block min-w-0">
              <div className="truncate font-medium text-[var(--theme-text-primary)]">
                {game.name}
              </div>
            </Tooltip>
            {(!game.unnamed || cacheStatus || cacheReason) && (
              <div className="game-selection-modal__row-details text-xs text-[var(--theme-text-muted)]">
                {!game.unnamed && (
                  <span className="min-w-0 truncate">
                    {t('prefill.gameSelection.appId', { id: game.appId })}
                  </span>
                )}
                {cacheStatus && <span className={cacheStatus.className}>{cacheStatus.label}</span>}
                {cacheReason && (
                  <span id={cacheReasonId} className="w-full whitespace-normal">
                    {t(CACHE_REASON_KEYS[cacheReason])}
                  </span>
                )}
              </div>
            )}
          </div>
        </Button>
      </div>
    );
  };

  return (
    <Modal
      opened={opened}
      onClose={handleDismiss}
      title={t('prefill.gameSelection.title')}
      size="2xl"
      bodyFlexLayout
    >
      <div className="game-selection-modal">
        <CustomScrollbar
          maxHeight="none"
          className="game-selection-modal__content"
          paddingMode="none"
          radius="none"
          variant="float"
        >
          {/* Search and actions */}
          {error && onRescan && (
            <ErrorBlock
              className="game-selection-modal__alert"
              title={errorTitle === undefined ? t('prefill.log.failedLoadLibrary') : errorTitle}
              message={error}
              retryLabel={t('common.retry')}
              onRetry={handleRescan}
              retrying={isLoading || isRescanning}
            />
          )}
          {error && !onRescan && (
            <Alert color="error" className="game-selection-modal__alert">
              {error}
            </Alert>
          )}
          {cacheMessage && (
            <Alert color="warning" className="game-selection-modal__alert">
              {cacheMessage}
            </Alert>
          )}
          <div className="game-selection-modal__search">
            <SearchInput
              ref={searchInputRef}
              placeholder={t('prefill.placeholders.searchGames')}
              value={search}
              onChange={(e: ChangeEvent<HTMLInputElement>) => setSearch(e.target.value)}
              onClear={clearSearch}
            />
            <div className="game-selection-modal__toolbar">
              {canImportAppIds && (
                <Button
                  variant="filled"
                  color={showImport ? 'primary' : 'secondary'}
                  size="sm"
                  onClick={() => setShowImport(!showImport)}
                  className="flex-1 basis-[calc(50%-0.25rem)] min-[560px]:basis-0 min-[560px]:min-w-[6rem] min-h-[44px] sm:min-h-8"
                >
                  {t('prefill.gameSelection.importAppIds')}
                </Button>
              )}
              {cachedCount > 0 && (
                <Button
                  variant="filled"
                  color={hideCached ? 'secondary' : 'primary'}
                  size="sm"
                  onClick={() => setHideCached(!hideCached)}
                  aria-pressed={!hideCached}
                  className="flex-1 basis-[calc(50%-0.25rem)] min-[560px]:basis-0 min-[560px]:min-w-[6rem] min-h-[44px] sm:min-h-8"
                >
                  {t('prefill.gameSelection.showCached')}
                </Button>
              )}
              {cachedCount > 0 && onClearAllCache && (
                <Button
                  variant="filled"
                  color="secondary"
                  size="sm"
                  onClick={() => setClearCacheConfirmOpen(true)}
                  disabled={isClearingAllCache}
                  className="flex-1 basis-[calc(50%-0.25rem)] min-[560px]:basis-0 min-[560px]:min-w-[6rem] min-h-[44px] sm:min-h-8"
                >
                  {t('prefill.gameSelection.clearAllCached')}
                </Button>
              )}
              {onRescan && (
                <Button
                  variant="filled"
                  color="run"
                  size="sm"
                  onClick={handleRescan}
                  loading={isRescanning}
                  className="flex-1 basis-[calc(50%-0.25rem)] min-[560px]:basis-0 min-[560px]:min-w-[6rem] min-h-[44px] sm:min-h-8"
                >
                  {t('prefill.gameSelection.rescan')}
                </Button>
              )}
              <Button
                variant="filled"
                color="secondary"
                size="sm"
                onClick={selectAll}
                className="flex-1 basis-[calc(50%-0.25rem)] min-[560px]:basis-0 min-[560px]:min-w-[6rem] min-h-[44px] sm:min-h-8"
              >
                {t('common.selectAll')}
              </Button>
              <Button
                variant="filled"
                color="secondary"
                size="sm"
                onClick={selectNone}
                className="flex-1 basis-[calc(50%-0.25rem)] min-[560px]:basis-0 min-[560px]:min-w-[6rem] min-h-[44px] sm:min-h-8"
              >
                {t('common.clear')}
              </Button>
            </div>
          </div>

          {/* Import Section - Expandable */}
          <CollapsibleRegion open={canImportAppIds && showImport}>
            <div className="mb-2 p-2 rounded-lg bg-[var(--theme-bg-tertiary)] border border-dashed border-[var(--theme-primary)]">
              <p className="text-xs mb-1 text-[var(--theme-text-muted)]">
                {t('prefill.gameSelection.importHelp')}
              </p>
              <textarea
                {...noAutofill}
                value={importText}
                onChange={(e) => {
                  setImportText(e.target.value);
                  setImportResult(null);
                }}
                placeholder={t('prefill.placeholders.bulkInput')}
                className="themed-input w-full px-3 py-2 text-sm resize-none transition-[border-color] duration-150 ease-out min-h-[52px]"
              />
              <div className="flex flex-col sm:flex-row sm:items-center gap-2 mt-1">
                <Button
                  variant="filled"
                  color="run"
                  size="sm"
                  onClick={handleImport}
                  disabled={!importText.trim() || libraryUnread || showLoadingList}
                >
                  {t('prefill.gameSelection.import')}
                </Button>
                <Button
                  variant="filled"
                  color="secondary"
                  size="sm"
                  onClick={() => {
                    setShowImport(false);
                    setImportText('');
                    setImportResult(null);
                  }}
                >
                  {t('common.cancel')}
                </Button>
                {importResult && (
                  <span className="text-xs sm:ml-auto text-[var(--theme-text-muted)]">
                    {importResult.added > 0 && (
                      <span className="text-[var(--theme-success)]">
                        {t('prefill.gameSelection.importAdded', { count: importResult.added })}
                      </span>
                    )}
                    {importResult.alreadySelected > 0 && (
                      <span>
                        {importResult.added > 0 ? ', ' : ''}
                        {t('prefill.gameSelection.importAlreadySelected', {
                          count: importResult.alreadySelected
                        })}
                      </span>
                    )}
                    {importResult.notInLibrary.length > 0 && (
                      <span className="text-[var(--theme-warning)]">
                        {importResult.added > 0 || importResult.alreadySelected > 0 ? ', ' : ''}
                        {t('prefill.gameSelection.importNotInLibrary', {
                          count: importResult.notInLibrary.length
                        })}
                      </span>
                    )}
                    {importResult.added === 0 &&
                      importResult.alreadySelected === 0 &&
                      importResult.notInLibrary.length === 0 && (
                        <span className="text-[var(--theme-error)]">
                          {t('prefill.gameSelection.noValidAppIds')}
                        </span>
                      )}
                  </span>
                )}
              </div>
            </div>
          </CollapsibleRegion>

          {/* Library/filter facts only. The selected count lives once, in the Selected section
            header below, so it is not repeated here. */}
          <div className="text-sm mb-3 text-[var(--theme-text-muted)] flex flex-wrap items-center gap-2">
            {isUsingCache && (
              <span className="inline-flex items-center gap-1 text-xs">
                <Database className="h-3.5 w-3.5 text-[var(--theme-success)]" />
                {t('prefill.gameSelection.usingCached')}
              </span>
            )}
            {showLoadingList ? (
              <span className="inline-flex items-center gap-2" role="status">
                <LoadingSpinner inline size="xs" />
                {t('prefill.gameSelection.loadingLibrary')}
              </span>
            ) : libraryUnread ? null : shownGamesCount !== games.length ? (
              <span className="tabular-nums">
                {t('prefill.gameSelection.showingOfTotal', {
                  count: shownGamesCount,
                  total: games.length
                })}
              </span>
            ) : (
              <span className="tabular-nums">
                {t('prefill.gameSelection.libraryTotal', { count: games.length })}
              </span>
            )}
          </div>

          {/* Game list */}
          <div
            ref={gameListRef}
            className="game-selection-modal__list relative min-h-40 sm:min-h-[15rem] flex-1 overflow-hidden"
          >
            {showLoadingList ? (
              <div
                className="game-selection-modal__loading p-3 space-y-2 rounded-lg border border-[var(--theme-border-secondary)] bg-[var(--theme-bg-tertiary)]"
                aria-busy="true"
              >
                {[0, 1, 2, 3, 4].map((row) => (
                  <div key={row} className="flex items-center gap-3 px-4 py-3">
                    <div className="flex-shrink-0 w-5 h-5 rounded skeleton-shimmer" />
                    <div className="flex-1 min-w-0 space-y-1.5">
                      <div className="skeleton-shimmer h-4 rounded w-2/5" />
                      <div className="skeleton-shimmer h-3 rounded w-1/5" />
                    </div>
                  </div>
                ))}
              </div>
            ) : libraryUnread ? null : games.length === 0 || shownGamesCount === 0 ? (
              <div className="game-selection-modal__whole-empty">
                <EmptyState
                  variant="panel"
                  icon={Gamepad2}
                  title={emptyState.title}
                  subtitle={emptyState.subtitle}
                />
              </div>
            ) : (
              <CustomScrollbar
                maxHeight="100%"
                className="game-selection-modal__panes-scroll"
                paddingMode="none"
                radius="none"
                variant="float"
              >
                <div className="game-selection-modal__panes">
                  <section
                    className="game-selection-modal__pane game-selection-modal__pane--cached"
                    aria-label={t('prefill.gameSelection.cachedBadge')}
                  >
                    <div className="game-selection-modal__pane-header">
                      <h3>{t('prefill.gameSelection.cachedBadge')}</h3>
                    </div>
                    <CustomScrollbar
                      maxHeight="100%"
                      className="game-selection-modal__pane-scroll"
                      paddingMode="compact"
                      radius="none"
                      variant="float"
                    >
                      {cachedGames.length > 0 ? (
                        <div className="game-selection-modal__rows">
                          {cachedGames.map((game) => renderGameRow(game, false))}
                        </div>
                      ) : (
                        <p className="game-selection-modal__pane-empty">
                          {t(
                            hideCached
                              ? 'prefill.gameSelection.cachedGamesHidden'
                              : 'prefill.gameSelection.noCachedGames'
                          )}
                        </p>
                      )}
                    </CustomScrollbar>
                  </section>

                  <section
                    className="game-selection-modal__pane game-selection-modal__pane--games"
                    aria-label={t('prefill.gameSelection.games')}
                  >
                    <div className="game-selection-modal__pane-header">
                      <h3>{t('prefill.gameSelection.games')}</h3>
                    </div>
                    <CustomScrollbar
                      maxHeight="100%"
                      className="game-selection-modal__pane-scroll"
                      paddingMode="compact"
                      radius="none"
                      variant="float"
                    >
                      {availableGames.length > 0 ? (
                        <div className="game-selection-modal__rows">
                          {availableGames.map((game) => renderGameRow(game, false))}
                        </div>
                      ) : (
                        <p className="game-selection-modal__pane-empty">
                          {t('prefill.gameSelection.noGamesAvailable')}
                        </p>
                      )}
                    </CustomScrollbar>
                  </section>

                  <section
                    className="game-selection-modal__pane game-selection-modal__pane--selected"
                    aria-label={t('prefill.gameSelection.selected')}
                  >
                    <div className="game-selection-modal__pane-header game-selection-modal__pane-header--selected">
                      <h3>{t('prefill.gameSelection.selected')}</h3>
                      {selectedInLibrary.length > 0 && (
                        <Badge variant="neutral" className="badge-count">
                          {selectedInLibrary.length}
                        </Badge>
                      )}
                      {cachedSelectedCount > 0 && (
                        <span className="game-selection-modal__selected-summary">
                          {t('prefill.gameSelection.willDownload', {
                            count: selectedInLibrary.length - cachedSelectedCount
                          })}{' '}
                          ·{' '}
                          {t('prefill.gameSelection.alreadyCachedCount', {
                            count: cachedSelectedCount
                          })}
                        </span>
                      )}
                    </div>
                    <CustomScrollbar
                      maxHeight="100%"
                      className="game-selection-modal__pane-scroll"
                      paddingMode="compact"
                      radius="none"
                      variant="float"
                    >
                      {selectedGames.length > 0 ? (
                        <div className="game-selection-modal__rows">
                          {selectedGames.map((game) => renderGameRow(game, true))}
                        </div>
                      ) : (
                        <p className="game-selection-modal__pane-empty">
                          {t('prefill.gameSelection.noSelectedGames')}
                        </p>
                      )}
                    </CustomScrollbar>
                  </section>
                </div>
              </CustomScrollbar>
            )}
          </div>
        </CustomScrollbar>

        {clearCacheError && (
          <Alert
            key={clearCacheError.attempt}
            color="error"
            title={clearCacheError.title}
            className="mt-3"
          >
            {clearCacheError.text}
          </Alert>
        )}
        {saveError && (
          <Alert key={saveError.attempt} color="error" title={saveError.title} className="mt-3">
            {saveError.text}
          </Alert>
        )}

        {/* Actions */}
        <div className="game-selection-modal__actions confirmation-modal__actions">
          {isClearingAllCache && (
            <span className="confirmation-modal__status" role="status">
              <LoadingSpinner inline size="xs" />
              {t('common.clearing')}
            </span>
          )}
          {isSaving && !isClearingAllCache && (
            <span className="confirmation-modal__status" role="status">
              <LoadingSpinner inline size="xs" />
              {t('prefill.gameSelection.saving')}
            </span>
          )}
          <Button variant="default" onClick={handleDismiss}>
            {t('common.cancel')}
          </Button>
          <Button
            variant="filled"
            color="primary"
            onClick={handleSave}
            aria-disabled={isSaving || undefined}
          >
            {t('prefill.gameSelection.saveSelection')}
          </Button>
        </div>
      </div>

      {confirmDiscard && (
        <ConfirmationModal
          opened={opened && discardConfirmOpen}
          onClose={() => setDiscardConfirmOpen(false)}
          onConfirm={() => {
            setDiscardConfirmOpen(false);
            onClose();
          }}
          title={t('prefill.gameSelection.discardChanges.confirmTitle')}
          confirmLabel={t('prefill.gameSelection.discardChanges.confirmButton')}
          cancelLabel={t('common.keepEditing')}
          confirmColor="red"
        >
          <p>{t('prefill.gameSelection.discardChanges.confirmBody')}</p>
        </ConfirmationModal>
      )}

      {/* Modal portals to the body, so this confirmation paints over the picker rather than
          inside it. Both hosts of this picker get the same prompt from here, and it matches the
          one the Utilities menu already shows for the same wipe. */}
      {onClearAllCache && (
        <ConfirmationModal
          opened={clearCacheConfirmOpen}
          onClose={() => setClearCacheConfirmOpen(false)}
          onConfirm={() => {
            setClearCacheConfirmOpen(false);
            if (!isClearingAllCache) void onClearAllCache();
          }}
          title={t('prefill.confirm.clearDbTitle')}
          confirmLabel={t('prefill.gameSelection.clearAllCached')}
        >
          <p className="text-sm leading-relaxed text-themed-secondary">
            {t('prefill.confirm.clearDbMessage')}
          </p>
        </ConfirmationModal>
      )}
    </Modal>
  );
}
