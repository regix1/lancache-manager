// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Plus, Users } from 'lucide-react';
import { Button } from '@components/ui/Button';
import { Checkbox } from '@components/ui/Checkbox';
import { SearchInput } from '@components/ui/SearchInput';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { EmptyState } from '@components/ui/ManagerCard';
import { useClientGroups } from '@contexts/useClientGroups';
import { useClientHostnames } from '@contexts/useClientHostnames';
import { useTimeoutCallback } from '@hooks/useTimeoutCallback';
import type { SelectionSet } from '@hooks/useSelectionSet';
import ApiService, { type ClientAddressLookupReason } from '@services/api.service';
import { getErrorMessage } from '@utils/error';
import { resolveClientLabel } from '@utils/clientLabel';
import { isPlausibleHostname, isValidIpAddress, parseIpCandidates } from '@utils/ipAddress';
import type { ClientGroup } from '../../../../types';

// Long enough that a full address typed at speed filters once, short enough that the
// list still feels like it reacts to the keystroke.
const SEARCH_DEBOUNCE_MS = 250;

// 18rem = 288px = six and a half 44px pick rows; the half row shows the list goes on. The
// picker scrolls and nothing else, so this is the only thing bounding it.
const PICKER_MAX_HEIGHT = '18rem';

/** One i18n key per reason a name lookup came back with nothing, or null when nothing is to be
 *  said. A Record keyed by every member of the union forces this to stay exhaustive. */
const lookupReasonKeys: Readonly<Record<ClientAddressLookupReason, string | null>> = {
  none: null,
  noRecords: 'modals.clientGroup.lookup.noRecords',
  noResolver: 'modals.clientGroup.lookup.noResolver',
  resolverTimeout: 'modals.clientGroup.lookup.resolverTimeout'
};

/**
 * What the name lookup last did. One value rather than a flag beside a message, so the button, the
 * line under it and the addresses it chose can never disagree about which name is being talked
 * about.
 */
type HostnameLookup =
  | { status: 'idle' }
  | { status: 'looking'; hostname: string }
  | { status: 'resolved'; hostname: string; added: string[]; ownedElsewhere: string[] }
  | { status: 'empty'; hostname: string; reason: ClientAddressLookupReason; attempt: number }
  | { status: 'failed'; hostname: string; attempt: number };

/** One address offered by the picker. */
interface PickerRow {
  address: string;
  /**
   * True for an address the install has no record of. It is offered because it was typed into the
   * box, not because anything has ever downloaded from it, so the row says so rather than sitting
   * among the seen addresses looking identical to them.
   */
  unseen: boolean;
  /** The nickname of the client that holds this address; null when this client can take it. */
  ownerNickname: string | null;
}

/**
 * Every address this client could still take, narrowed by the search text, which matches the
 * address or the machine name its row shows (`nameOf`). Once something is typed, the matches
 * another client holds follow them as rows naming that client, so a typed address the list does
 * not offer says where it is. They come last, so no range or arrow key crosses one. Written as a
 * plain function so a keystroke can resolve the list for search text the debounce has not applied
 * yet.
 */
const matchAddresses = (
  knownIps: string[],
  currentMemberSet: Set<string>,
  search: string,
  ownerOfIp: (ip: string) => ClientGroup | null,
  savedGroupId: number | null,
  nameOf: (ip: string) => string | null
): PickerRow[] => {
  const needle = search.trim().toLowerCase();
  const takeable = (ip: string): boolean => {
    const owner = ownerOfIp(ip);
    return owner === null || owner.id === savedGroupId;
  };

  const knownIpSet = new Set(knownIps);
  // A whole address typed into the box asks for that address; it does not filter the ones already
  // listed. So it is offered first and offered even though nothing has been seen from it, which is
  // what lets a machine be named before it has ever downloaded anything. A pasted list works the
  // same way, so a set of machines that are all still quiet gets named in one go.
  const typed = parseIpCandidates(search)
    .filter((ip) => isValidIpAddress(ip) && !knownIpSet.has(ip) && !currentMemberSet.has(ip))
    .filter((ip, index, all) => all.indexOf(ip) === index)
    .filter(takeable)
    .map((ip): PickerRow => ({ address: ip, unseen: true, ownerNickname: null }));

  const matching = knownIps
    .filter((ip) => !currentMemberSet.has(ip))
    .filter(
      (ip) =>
        needle === '' ||
        ip.toLowerCase().includes(needle) ||
        (nameOf(ip)?.toLowerCase().includes(needle) ?? false)
    );

  const matched = matching
    .filter(takeable)
    .map((ip): PickerRow => ({ address: ip, unseen: false, ownerNickname: null }));

  const held =
    needle === ''
      ? []
      : matching
          .map((ip) => ({ ip, owner: ownerOfIp(ip) }))
          .filter(
            (entry): entry is { ip: string; owner: ClientGroup } =>
              entry.owner !== null && entry.owner.id !== savedGroupId
          )
          .map(
            ({ ip, owner }): PickerRow => ({
              address: ip,
              unseen: false,
              ownerNickname: owner.nickname
            })
          );

  return [...typed, ...matched, ...held];
};

interface AddressPickerProps {
  /** Every address the install knows about, named and unnamed alike. */
  knownIps: string[];
  /** The addresses could not be read, so an address missing from `knownIps` says nothing. */
  addressesUnread: boolean;
  /** The addresses the client already holds; they are listed above the picker, not in it. */
  memberIps: string[];
  /** The client's own id, so its addresses count as its own; null until it exists. */
  groupId: number | null;
  /** The addresses picked so far, written by Save. */
  chosen: SelectionSet<string>;
  /** The name each address was found under by a lookup; it outranks the reverse-name map. */
  lookupNames: Readonly<Record<string, string>>;
  onLookupNames: (hostname: string, addresses: string[]) => void;
}

/** Search, type or look up the addresses a client takes. Picking only stages; the pane's Save writes. */
const AddressPicker: React.FC<AddressPickerProps> = ({
  knownIps,
  addressesUnread,
  memberIps,
  groupId,
  chosen,
  lookupNames,
  onLookupNames
}) => {
  const { t } = useTranslation();
  const { getGroupForIp } = useClientGroups();
  const { getHostnameForIp } = useClientHostnames();
  const clearChosen = chosen.clear;
  const setChosenMany = chosen.setMany;
  const toggleChosen = chosen.toggle;

  // The input value is immediate; only the filtering waits for the debounce.
  const [searchInput, setSearchInput] = useState('');
  const [searchQuery, setSearchQuery] = useState('');
  // Held by address for the same reason the range anchor below is: choosing a row takes it out
  // of the list, so an index kept from the click names whichever row slid into that slot and
  // leaves the cursor highlight sitting on an address the user never touched.
  const [activeAddress, setActiveAddress] = useState<string | null>(null);
  const [lastTouchedAddress, setLastTouchedAddress] = useState<string | null>(null);
  const [lookup, setLookup] = useState<HostnameLookup>({ status: 'idle' });

  const scheduleSearch = useTimeoutCallback(SEARCH_DEBOUNCE_MS);
  const searchRef = useRef<HTMLInputElement>(null);
  const rowRefs = useRef<Map<string, HTMLButtonElement>>(new Map());
  /** Row index to focus once the list has re-rendered without the rows just chosen. */
  const pendingFocusRef = useRef<number | null>(null);
  /**
   * Bumped for every lookup. An answer that comes back after a newer lookup started belongs to a
   * question nobody is looking at any more, and applying it would choose addresses nobody asked for.
   */
  const lookupTokenRef = useRef(0);
  /** The box text as last written, read by a lookup answer that arrives after newer typing. */
  const searchInputRef = useRef('');

  const currentMemberSet = useMemo(() => new Set(memberIps), [memberIps]);

  // A name a lookup just found outranks the reverse-name map, which only covers addresses the
  // install has already seen. The search and the row label both read it here, so a row is found
  // by the name it shows.
  const nameOf = useCallback(
    (ip: string): string | null => lookupNames[ip] ?? getHostnameForIp(ip),
    [lookupNames, getHostnameForIp]
  );

  // Everything this client could still take: every known address it does not hold and no other
  // client holds, so the "every address is named" state and the list agree.
  const addressableCount = useMemo(
    () =>
      knownIps.filter((ip) => {
        if (currentMemberSet.has(ip)) return false;
        const owner = getGroupForIp(ip);
        return owner === null || owner.id === groupId;
      }).length,
    [knownIps, currentMemberSet, getGroupForIp, groupId]
  );

  const matchingRows = useMemo<PickerRow[]>(
    () => matchAddresses(knownIps, currentMemberSet, searchQuery, getGroupForIp, groupId, nameOf),
    [knownIps, currentMemberSet, searchQuery, getGroupForIp, groupId, nameOf]
  );

  // Select-all covers every match this client can take, chosen or not, so the checkbox reads as
  // "all of them are in" even though a chosen row leaves the list.
  const selectableAddresses = useMemo(
    () => matchingRows.filter((row) => row.ownerNickname === null).map((row) => row.address),
    [matchingRows]
  );

  // The rows the cursor, a click and a range act on; the held rows drawn after them take none.
  const pickerRows = useMemo(
    () =>
      matchingRows.filter((row) => row.ownerNickname === null && !chosen.selected.has(row.address)),
    [matchingRows, chosen.selected]
  );

  const heldRows = useMemo(
    () => matchingRows.filter((row) => row.ownerNickname !== null),
    [matchingRows]
  );

  const allMatchingChosen = chosen.allSelected(selectableAddresses);

  // A whole address typed in that another client holds and that no held row shows (one of a
  // pasted list matches no row) gets one line saying where it is.
  const typedOwned = useMemo(
    () =>
      parseIpCandidates(searchQuery)
        .filter((ip, index, all) => isValidIpAddress(ip) && all.indexOf(ip) === index)
        .filter((ip) => !heldRows.some((row) => row.address === ip))
        .map((ip) => ({ ip, owner: getGroupForIp(ip) }))
        .filter(
          (entry): entry is { ip: string; owner: ClientGroup } =>
            entry.owner !== null && entry.owner.id !== groupId
        ),
    [searchQuery, heldRows, getGroupForIp, groupId]
  );

  // Text that is neither an address nor a name worth looking up, named when it matches nothing.
  const invalidTyped = useMemo(
    () =>
      parseIpCandidates(searchQuery).filter(
        (candidate) => !isValidIpAddress(candidate) && !isPlausibleHostname(candidate)
      ),
    [searchQuery]
  );

  // Where each offered address sits in `matchingRows`. Ranges are resolved and sliced in those
  // coordinates because `matchingRows` keeps the rows already chosen, while `pickerRows` drops a
  // row the moment it is taken.
  const matchingIndexByAddress = useMemo(() => {
    const positions = new Map<string, number>();
    matchingRows.forEach((row, index) => positions.set(row.address, index));
    return positions;
  }, [matchingRows]);

  const matchingIndexOf = useCallback(
    (address: string | null): number => {
      if (address === null) return -1;
      return matchingIndexByAddress.get(address) ?? -1;
    },
    [matchingIndexByAddress]
  );

  // The range anchor is held by address, not by position: choosing a row takes it out of the
  // list, so an index kept from an earlier keystroke points at whichever row slid into that slot
  // and extends the range over addresses the user never touched.
  const anchorIndex = matchingIndexOf(lastTouchedAddress);
  // Where the cursor sits now. An address that has just been chosen is gone from the list, so
  // this falls to -1 and no row is left wearing the cursor.
  const activeIndex = useMemo(
    () =>
      activeAddress === null ? -1 : pickerRows.findIndex((row) => row.address === activeAddress),
    [activeAddress, pickerRows]
  );

  // Exactly one row is reachable by Tab; the arrows move it from there.
  const rovingIndex = activeIndex >= 0 ? activeIndex : pickerRows.length > 0 ? 0 : -1;

  const focusRow = useCallback((address: string | undefined): void => {
    if (address === undefined) return;
    const node = rowRefs.current.get(address);
    if (!node) return;
    node.focus();
    node.scrollIntoView({ block: 'nearest' });
  }, []);

  // A chosen row leaves the list, so the keyboard cursor stays put by index and the row
  // that slid into that position takes focus.
  useEffect(() => {
    const index = pendingFocusRef.current;
    if (index === null) return;
    pendingFocusRef.current = null;
    const target = Math.min(index, pickerRows.length - 1);
    if (target < 0) {
      searchRef.current?.focus();
      return;
    }
    focusRow(pickerRows[target].address);
  }, [pickerRows, focusRow]);

  const moveActive = useCallback(
    (target: number): void => {
      if (target < 0 || target >= pickerRows.length) return;
      setActiveAddress(pickerRows[target].address);
      focusRow(pickerRows[target].address);
    },
    [pickerRows, focusRow]
  );

  const applySearch = useCallback(
    (value: string): void => {
      searchInputRef.current = value;
      setSearchInput(value);
      scheduleSearch(() => setSearchQuery(value));
    },
    [scheduleSearch]
  );

  const handleSearchChange = useCallback(
    (e: React.ChangeEvent<HTMLInputElement>): void => {
      applySearch(e.target.value);
    },
    [applySearch]
  );

  const handleClearSearch = useCallback((): void => {
    applySearch('');
    // Clearing is an explicit action, so the filter drops now instead of after the debounce.
    setSearchQuery('');
    setActiveAddress(null);
    setLastTouchedAddress(null);
    searchRef.current?.focus();
  }, [applySearch]);

  const chooseAddress = useCallback(
    (address: string): void => {
      toggleChosen(address);
      setLastTouchedAddress(address);
    },
    [toggleChosen]
  );

  const handleToggleAddress = useCallback(
    (index: number): void => {
      const row = pickerRows[index];
      if (row === undefined) return;
      chooseAddress(row.address);
    },
    [pickerRows, chooseAddress]
  );

  /** Both ends are `matchingRows` positions. Rows already chosen stay in the span and re-taking
   *  one changes nothing, so a range reads the same whether it is drawn up or down the list. */
  const handleSelectRange = useCallback(
    (fromIndex: number, toIndex: number): void => {
      // A negative end would be read by slice as an offset from the tail of the list and quietly
      // take rows nowhere near the ones the user drew across.
      if (fromIndex < 0 || toIndex < 0) return;
      const start = Math.min(fromIndex, toIndex);
      const end = Math.max(fromIndex, toIndex);
      const addresses = matchingRows.slice(start, end + 1).map((row) => row.address);
      if (addresses.length > 0) {
        setChosenMany(addresses, true);
      }
      setLastTouchedAddress(matchingRows[toIndex]?.address ?? null);
    },
    [matchingRows, setChosenMany]
  );

  const handleSelectAllToggle = useCallback((): void => {
    setChosenMany(selectableAddresses, !allMatchingChosen);
  }, [setChosenMany, selectableAddresses, allMatchingChosen]);

  /** The name in the box worth asking the resolver about, or null when the text is not one. */
  const lookupCandidate = useMemo((): string | null => {
    const typed = searchInput.trim().replace(/\.$/, '');
    return isPlausibleHostname(typed) ? typed : null;
  }, [searchInput]);

  /**
   * Asks the network what a name resolves to and takes the addresses it gives back. This is the
   * other direction from the reverse names shown beside client addresses, and the one that works
   * on a LAN whose DNS answers forward queries but publishes no reverse zone.
   */
  const handleLookupHostname = useCallback(async (): Promise<void> => {
    if (lookupCandidate === null) return;
    const hostname = lookupCandidate;
    const token = lookupTokenRef.current + 1;
    lookupTokenRef.current = token;
    const typedAtStart = searchInputRef.current;
    setLookup({ status: 'looking', hostname });

    try {
      const result = await ApiService.resolveClientAddresses(hostname);
      if (lookupTokenRef.current !== token) return;

      if (result.addresses.length === 0) {
        setLookup({ status: 'empty', hostname, reason: result.reason, attempt: token });
        return;
      }

      const added: string[] = [];
      const ownedElsewhere: string[] = [];
      for (const address of result.addresses) {
        const owner = getGroupForIp(address);
        if (owner !== null && owner.id !== groupId) {
          ownedElsewhere.push(address);
          continue;
        }
        // An address this client already holds is in already; taking it again would list it
        // twice in the chips.
        if (currentMemberSet.has(address)) continue;
        added.push(address);
      }

      if (added.length > 0) {
        setChosenMany(added, true);
        onLookupNames(hostname, added);
        // The name has done its job. Leaving it in the box would hold the picker on a filter that
        // matches no address at all, which reads as an empty list rather than a finished lookup.
        // Text typed while the lookup ran is a new question, so it stays.
        if (searchInputRef.current === typedAtStart) handleClearSearch();
      }
      setLookup({ status: 'resolved', hostname, added, ownedElsewhere });
    } catch (err) {
      if (lookupTokenRef.current !== token) return;
      console.error('Failed to look up client hostname:', getErrorMessage(err));
      setLookup({ status: 'failed', hostname, attempt: token });
    }
  }, [
    lookupCandidate,
    getGroupForIp,
    groupId,
    currentMemberSet,
    setChosenMany,
    onLookupNames,
    handleClearSearch
  ]);

  const handleRowClick = useCallback(
    (index: number, e: React.MouseEvent<HTMLButtonElement>): void => {
      // Only a keyboard activation puts the cursor back in the list. Enter and Space on a button
      // arrive here as a click with no click count, while a real press carries one. Moving focus
      // after a mouse click lands it on whichever row slid into the vacated slot, which then wears
      // the cursor surface, and that surface outranks the hover one.
      if (e.detail === 0) {
        pendingFocusRef.current = index;
      }
      // An anchor the search text has since ruled out cannot name a span the user can see, so
      // the click stays a plain toggle rather than reaching across rows that are not listed.
      if (e.shiftKey && anchorIndex >= 0) {
        handleSelectRange(anchorIndex, matchingIndexOf(pickerRows[index].address));
        return;
      }
      handleToggleAddress(index);
    },
    [anchorIndex, handleSelectRange, handleToggleAddress, matchingIndexOf, pickerRows]
  );

  const handleRowKeyDown = useCallback(
    (index: number, e: React.KeyboardEvent<HTMLButtonElement>): void => {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        const target = index + (e.key === 'ArrowDown' ? 1 : -1);
        if (target < 0 || target >= pickerRows.length) return;
        if (e.shiftKey) {
          pendingFocusRef.current = index;
          const from = anchorIndex >= 0 ? anchorIndex : matchingIndexOf(pickerRows[index].address);
          handleSelectRange(from, matchingIndexOf(pickerRows[target].address));
          return;
        }
        moveActive(target);
        return;
      }
      if (e.key === 'Enter') {
        // Type, Enter, type, Enter: the address is taken and the caret is back in the search box.
        e.preventDefault();
        handleToggleAddress(index);
        searchRef.current?.focus();
        return;
      }
      if (e.key === ' ') {
        e.preventDefault();
        pendingFocusRef.current = index;
        handleToggleAddress(index);
        return;
      }
      if (e.key === 'Home' || e.key === 'End') {
        e.preventDefault();
        moveActive(e.key === 'Home' ? 0 : pickerRows.length - 1);
        return;
      }
      if (e.key === 'Escape' && searchInput !== '') {
        e.stopPropagation();
        handleClearSearch();
      }
    },
    [
      handleSelectRange,
      handleToggleAddress,
      moveActive,
      pickerRows,
      matchingIndexOf,
      anchorIndex,
      searchInput,
      handleClearSearch
    ]
  );

  /**
   * The debounce holds the filter back, so a key pressed inside that window would act on rows the
   * search text has already ruled out: Enter would take an address the user is not looking at, and
   * an arrow would focus a row that unmounts a moment later. Applying the typed text here settles
   * the list first. Returns null when nothing was pending.
   */
  const flushSearch = useCallback((): PickerRow[] | null => {
    if (searchInput === searchQuery) return null;
    setSearchQuery(searchInput);
    // The keyboard cursor referred to a row the new text may not offer at all.
    setActiveAddress(null);
    return matchAddresses(
      knownIps,
      currentMemberSet,
      searchInput,
      getGroupForIp,
      groupId,
      nameOf
    ).filter((row) => row.ownerNickname === null && !chosen.selected.has(row.address));
  }, [
    searchInput,
    searchQuery,
    knownIps,
    currentMemberSet,
    getGroupForIp,
    groupId,
    nameOf,
    chosen.selected
  ]);

  const handleSearchKeyDown = useCallback(
    (e: React.KeyboardEvent<HTMLInputElement>): void => {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        const step = e.key === 'ArrowDown' ? 1 : -1;
        const flushed = flushSearch();
        if (flushed !== null) {
          // Those rows have not rendered yet, so focus is handed to the effect that runs once
          // they have.
          if (flushed.length > 0) pendingFocusRef.current = step === 1 ? 0 : flushed.length - 1;
          return;
        }
        moveActive(step === 1 ? 0 : pickerRows.length - 1);
        return;
      }
      if (e.key === 'Enter') {
        // A search box must never submit anything; it takes the active address instead.
        e.preventDefault();
        const flushed = flushSearch();
        if (flushed !== null) {
          if (flushed.length > 0) chooseAddress(flushed[0].address);
          return;
        }
        if (rovingIndex >= 0) {
          handleToggleAddress(rovingIndex);
        }
        return;
      }
      if (e.key === 'Escape' && searchInput !== '') {
        e.stopPropagation();
        handleClearSearch();
      }
    },
    [
      flushSearch,
      chooseAddress,
      moveActive,
      pickerRows.length,
      rovingIndex,
      handleToggleAddress,
      searchInput,
      handleClearSearch
    ]
  );

  const renderPickerBody = (): React.ReactNode => {
    // A typed address another client holds is answered by its one line above; a second line
    // saying nothing matched would repeat it.
    if (matchingRows.length === 0 && typedOwned.length > 0) return null;
    // An install with an empty client list still has a working picker, because an address can be
    // typed straight into the box. The "nothing to choose from" state only stands while the box
    // is not offering one.
    if (addressableCount === 0 && matchingRows.length === 0) {
      return (
        <EmptyState
          variant="plain"
          icon={Users}
          title={
            addressesUnread
              ? t('management.sections.clients.errors.failedToLoadIps')
              : knownIps.length === 0
                ? t('modals.clientGroup.emptyStates.noAddressesYet')
                : t('modals.clientGroup.emptyStates.everyAddressNamed')
          }
          subtitle={t('modals.clientGroup.emptyStates.everyAddressNamedHint')}
        />
      );
    }
    if (matchingRows.length === 0) {
      return (
        <div className="clientgroup-ip-picker__state">
          <p className="text-sm text-themed-muted">
            {invalidTyped.length > 0
              ? t('management.sections.clients.invalidIps', {
                  addresses: invalidTyped.join(', ')
                })
              : addressesUnread
                ? t('management.sections.clients.errors.failedToLoadIps')
                : t('modals.clientGroup.emptyStates.noAddressMatches')}
          </p>
          <Button type="button" size="sm" variant="default" onClick={handleClearSearch}>
            {t('modals.clientGroup.actions.clearSearch')}
          </Button>
        </div>
      );
    }
    if (pickerRows.length === 0 && heldRows.length === 0) {
      return (
        <div className="clientgroup-ip-picker__state">
          <p className="text-sm text-themed-muted">
            {t('modals.clientGroup.emptyStates.allMatchingChosen')}
          </p>
        </div>
      );
    }
    return (
      <CustomScrollbar
        variant="rail"
        radius="none"
        paddingMode="none"
        maxHeight={PICKER_MAX_HEIGHT}
        className="csb--flow"
      >
        <div
          role="listbox"
          aria-multiselectable="true"
          aria-label={t('management.sections.clients.sections.addresses')}
          className="clientgroup-ip-rows"
        >
          {pickerRows.map((row, index) => {
            // The same label the chips carry, so an address reads the same before and after it is
            // picked. When a name stands in for the address, the address stays on the row
            // underneath, because it is what the row is really about.
            const rowLabel = resolveClientLabel(row.address, null, nameOf(row.address));
            return (
              <button
                key={row.address}
                ref={(node) => {
                  if (node) {
                    rowRefs.current.set(row.address, node);
                  } else {
                    rowRefs.current.delete(row.address);
                  }
                }}
                type="button"
                role="option"
                aria-selected={false}
                tabIndex={index === rovingIndex ? 0 : -1}
                onClick={(e) => handleRowClick(index, e)}
                onKeyDown={(e) => handleRowKeyDown(index, e)}
                onFocus={() => setActiveAddress(row.address)}
                className={`mgmt-row mgmt-row--interactive focus-ring--inset clientgroup-ip-row w-full text-left${
                  index === activeIndex ? ' clientgroup-ip-row--active' : ''
                }`}
              >
                <span className="mgmt-row__body">
                  <span className="mgmt-row__title truncate">{rowLabel.text}</span>
                  {rowLabel.substitutesAddress && (
                    <span className="mgmt-row__meta">{row.address}</span>
                  )}
                  {row.unseen && !addressesUnread && (
                    <span className="mgmt-row__meta">
                      {t('modals.clientGroup.messages.notSeenOnNetwork')}
                    </span>
                  )}
                </span>
                <Plus className="w-3.5 h-3.5 flex-shrink-0 text-themed-muted" />
              </button>
            );
          })}
          {/* An address another client holds: shown so a typed address does not seem lost, never
              pickable, and its line names the client to remove it from first. */}
          {heldRows.map((row) => (
            <div
              key={row.address}
              role="option"
              aria-selected={false}
              aria-disabled="true"
              // Important, because the picker's row rule gives every row the pointer.
              className="mgmt-row clientgroup-ip-row !cursor-not-allowed"
            >
              <span className="mgmt-row__body">
                <span className="truncate text-sm font-medium text-themed-muted">
                  {resolveClientLabel(row.address, null, nameOf(row.address)).text}
                </span>
                <span className="mgmt-row__meta">
                  {t('modals.clientGroup.messages.alreadyNamed', {
                    address: row.address,
                    nickname: row.ownerNickname
                  })}
                </span>
              </span>
            </div>
          ))}
        </div>
      </CustomScrollbar>
    );
  };

  const pickerBody = renderPickerBody();

  /** What the last lookup came to, in one line under the box that started it. */
  const renderLookupNote = (): React.ReactNode => {
    if (lookup.status === 'idle' || lookup.status === 'looking') return null;

    if (lookup.status === 'failed') {
      return (
        <p key={lookup.attempt} className="clientgroup-lookup-note text-themed-error" role="alert">
          {t('modals.clientGroup.lookup.failed', { hostname: lookup.hostname })}
        </p>
      );
    }

    if (lookup.status === 'empty') {
      const reasonKey = lookupReasonKeys[lookup.reason];
      if (reasonKey === null) return null;
      return (
        <p key={lookup.attempt} className="clientgroup-lookup-note text-themed-error" role="alert">
          {t(reasonKey, { hostname: lookup.hostname })}
        </p>
      );
    }

    // The name resolved to addresses this client already holds. Saying nothing here would leave
    // the lookup looking like it did not run.
    if (lookup.added.length === 0 && lookup.ownedElsewhere.length === 0) {
      return (
        <p className="clientgroup-lookup-note text-themed-muted">
          {t('modals.clientGroup.lookup.alreadyHeld', { hostname: lookup.hostname })}
        </p>
      );
    }

    return (
      <p className="clientgroup-lookup-note text-themed-muted">
        {lookup.added.length > 0 &&
          t('modals.clientGroup.lookup.added', {
            hostname: lookup.hostname,
            addresses: lookup.added.join(', ')
          })}
        {lookup.ownedElsewhere.length > 0 && (
          <span className="clientgroup-lookup-note__clash">
            {t('modals.clientGroup.lookup.ownedElsewhere', {
              addresses: lookup.ownedElsewhere.join(', ')
            })}
          </span>
        )}
      </p>
    );
  };

  return (
    <div>
      {selectableAddresses.length > 0 && (
        <div className="clientgroup-picker-toolbar">
          <Checkbox
            checked={allMatchingChosen}
            onChange={handleSelectAllToggle}
            label={t('modals.clientGroup.actions.addAllMatching', {
              count: selectableAddresses.length
            })}
          />
          {chosen.count > 0 && (
            <Button
              type="button"
              variant="transparent"
              size="sm"
              onClick={clearChosen}
              className="clientgroup-picker-clear themed-border-radius-sm focus-ring text-sm"
            >
              {t('common.clear')}
            </Button>
          )}
        </div>
      )}

      <div className="mb-2">
        <SearchInput
          value={searchInput}
          onChange={handleSearchChange}
          onKeyDown={handleSearchKeyDown}
          onClear={handleClearSearch}
          ref={searchRef}
          placeholder={t('modals.clientGroup.placeholders.searchAddresses')}
          aria-label={t('modals.clientGroup.placeholders.searchAddresses')}
        />
      </div>

      {typedOwned.map(({ ip, owner }) => (
        <p key={ip} className="clientgroup-lookup-note text-themed-muted">
          {t('modals.clientGroup.messages.alreadyNamed', { address: ip, nickname: owner.nickname })}
        </p>
      ))}

      {/* A name the list already shows filters it; for any other name the network is asked what
          it resolves to, and the answer is what gets picked. */}
      {lookupCandidate !== null && (
        <div className="clientgroup-lookup">
          <Button
            type="button"
            size="sm"
            variant="default"
            onClick={() => void handleLookupHostname()}
            loading={lookup.status === 'looking'}
            className="max-w-full"
          >
            {/* A host name has up to 253 letters and no space, so it breaks inside the button. */}
            <span className="min-w-0 whitespace-normal break-words">
              {t('modals.clientGroup.actions.lookUpHostname', { hostname: lookupCandidate })}
            </span>
          </Button>
        </div>
      )}

      {renderLookupNote()}

      {pickerBody !== null && <div className="mgmt-list clientgroup-ip-picker">{pickerBody}</div>}
    </div>
  );
};

export default AddressPicker;
