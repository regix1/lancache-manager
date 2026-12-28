// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Trash2 } from 'lucide-react';
import { ChangedElsewhereAlert } from '@components/common/ChangedElsewhereAlert';
import PaneHeader from '@components/common/PaneHeader';
import PaneSection from '@components/common/PaneSection';
import PaneSettingRow from '@components/common/PaneSettingRow';
import SaveBar from '@components/common/SaveBar';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { ClientAddressChip } from '@components/ui/ClientAddressChip';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { HelpPopover } from '@components/ui/HelpPopover';
import { RowActionsMenu } from '@components/ui/RowActionsMenu';
import { ActionMenuDangerItem } from '@components/ui/ActionMenu';
import { TextInput } from '@components/ui/TextInput';
import { ToggleSwitch } from '@components/ui/ToggleSwitch';
import { useClientGroups } from '@contexts/useClientGroups';
import { useClientHostnames } from '@contexts/useClientHostnames';
import { useSelectionSet } from '@hooks/useSelectionSet';
import { useRefusedSave } from '@hooks/useRefusedSave';
import { useSaveFailure } from '@hooks/useSaveFailure';
import ApiService from '@services/api.service';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { getOnOffOptions } from '@components/features/user/onOffOptions';
import { sameStoredValue } from '@components/features/user/preferenceDraftUtils';
import { noAutofill } from '@utils/autofill';
import { resolveClientLabel } from '@utils/clientLabel';
import { changeFailure, isUnansweredError } from '@utils/error';
import { failedWith } from '@utils/failureAttempt';
import { ownCreateIn, type UnansweredCreate } from '@utils/ownCreate';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import AddressPicker from './AddressPicker';
import RuleRow from './RuleRow';
import {
  MODE_LABEL_KEYS,
  buildRuleList,
  changedElsewhere,
  editRow,
  elsewhereLine,
  identityKey,
  memberModes,
  rebaseDraft,
  rulesAt,
  serializeRules
} from './clientsSave';
import type {
  ClientsPick,
  RuleAddressEntry,
  RuleChange,
  RuleIdentity,
  RuleKind,
  RuleMode,
  RuleRowDraft,
  RuleRowEntry,
  SaveRules
} from './types';
import type {
  ClientExclusionRule,
  ClientGroup,
  CreateClientGroupResult,
  SetMembersResponse
} from '../../../../types';

/** A client as the server holds it, as far as this pane knows. */
interface HeldGroup {
  ips: string[];
  nickname: string;
  description: string;
  separateMemberRows: boolean;
  /** The nickname list's stamp for this client when the copy was taken. */
  listStamp: string | null;
}

/** The nickname part of one Save. */
interface NicknameEdit {
  nickname: string;
  description: string;
  separateMemberRows: boolean;
  /** The addresses the pane started from. */
  heldIps: string[];
  /** The addresses the client should end up with. */
  ips: string[];
}

/** Whether `group` holds the fields `sent` asked for; the addresses are a write of their own. */
const holdsFields = (group: ClientGroup, sent: NicknameEdit): boolean =>
  group.nickname === sent.nickname &&
  (group.description ?? '') === sent.description &&
  group.separateMemberRows === sent.separateMemberRows;

/** A save that did not finish, and the server's reason when it gave one. */
interface PaneFailure {
  /** Which part was not saved; unset when no answer came, since that part may still be stored. */
  title?: string;
  text: string | null;
  /** A write failed, so Save sends it again; a check that failed before any write is not retried. */
  retry: boolean;
  /** Someone else changed the client first: the box that offers the typed text back says so instead. */
  refused?: boolean;
}

/** One traffic row of the Stats section. */
interface KindRow {
  key: string;
  /** The kind as stored. */
  kind: RuleKind;
}

/** A traffic row picked as a whole. */
interface KindEdit {
  kind: RuleKind;
  /** The mode picked for the row, which an address that is not a member yet takes. */
  mode: RuleMode;
}

const ALL_TRAFFIC: RuleKind = { traffic: 'all', services: [] };

const kindKey = (kind: RuleKind): string =>
  identityKey({ ip: '', traffic: kind.traffic, services: kind.services });

interface ClientPaneProps {
  /** The nickname this pane edits; null for an unnamed address or a new entry. */
  groupId: number | null;
  /** The addresses an unnamed address or a new entry starts with. */
  initialIps: string[];
  /** Opened by "Add nickname" or "Name N selected": the starting addresses are picks, not holdings. */
  isNew: boolean;
  /** The rule list last loaded from the server. */
  rules: ClientExclusionRule[];
  knownIps: string[];
  /** The addresses could not be read, so an address missing from `knownIps` says nothing. */
  addressesUnread: boolean;
  /** What stands under an address that shows no name. */
  noNameLine: React.ReactNode;
  mockMode: boolean;
  saveRules: SaveRules;
  /** Moves the selection to the row this pane's save made, once both writes are done. */
  onSaved: (next: ClientsPick) => void;
  onDelete: (group: ClientGroup) => void;
}

/**
 * One client: its nickname, its rule and its addresses, written by one Save. The nickname part goes
 * through the client-group endpoints first; the rules follow in the page's rule chain, and only for
 * the addresses the client was given.
 */
const ClientPane: React.FC<ClientPaneProps> = ({
  groupId,
  initialIps,
  isNew,
  rules,
  knownIps,
  addressesUnread,
  noNameLine,
  mockMode,
  saveRules,
  onSaved,
  onDelete
}) => {
  const { t } = useTranslation();
  const { clientGroups, getGroupById, createClientGroup, updateClientGroup, setMembers } =
    useClientGroups();
  const { getHostnameForIp } = useClientHostnames();

  // Set once a create succeeded, so a Retry or a second Save edits the nickname that now exists
  // instead of creating another one.
  const [createdGroupId, setCreatedGroupId] = useState<number | null>(null);
  const savedGroupId = createdGroupId ?? groupId;
  const group = savedGroupId === null ? null : getGroupById(savedGroupId);

  // Seeded once: the pane is keyed by the client it shows, and a background reload of the
  // nickname list must never replace what the user is typing.
  const [nickname, setNickname] = useState(group?.nickname ?? '');
  const [description, setDescription] = useState(group?.description ?? '');
  const [separateMemberRows, setSeparateMemberRows] = useState(group?.separateMemberRows ?? false);
  /**
   * The copy this pane started from, moved forward by its own writes, so a save over another
   * session's change gets the stale answer instead of overwriting it. Null until a new entry or an
   * unnamed address has a nickname on the server.
   */
  const startedFromRef = useRef<ClientGroup | null>(group);
  // Creates that got no answer. Each may have been stored, so the next Save looks for it before it
  // sends another.
  const unansweredCreatesRef = useRef<UnansweredCreate<NicknameEdit, number>[]>([]);
  const [removedIps, setRemovedIps] = useState<string[]>([]);
  const chosen = useSelectionSet<string>();
  const [lookupNames, setLookupNames] = useState<Record<string, string>>({});
  const [kindEdits, setKindEdits] = useState<Record<string, KindEdit>>({});
  // Per address, keyed by its rule identity: a row pick writes one for every member.
  const [drafts, setDrafts] = useState<Record<string, RuleRowDraft>>({});
  // A pane with no address yet ("Add nickname") opens on the picker.
  const [pickerOpen, setPickerOpen] = useState(() => (group?.memberIps ?? initialIps).length === 0);
  const [saving, setSaving] = useState(false);
  const savingRef = useRef(false);
  const [failure, setFailure] = useSaveFailure<PaneFailure & { attempt: number }>(
    (failed: PaneFailure) => ({
      title: failed.title === undefined ? title : failed.title,
      reason: failed.text
    })
  );

  // What this pane's last nickname write stored, with the stamp the nickname list showed then. The
  // list reloads on the server's event a moment later; until its stamp moves, the written copy is
  // what the server holds, so a rule Retry in between still covers every address the write added.
  const [written, setWritten] = useState<HeldGroup | null>(null);
  const listCurrent =
    written === null || (group !== null && (group.updatedAtUtc ?? null) !== written.listStamp);
  const held: HeldGroup | null = !listCurrent
    ? written
    : group === null
      ? null
      : {
          ips: group.memberIps,
          nickname: group.nickname,
          description: group.description ?? '',
          separateMemberRows: group.separateMemberRows,
          listStamp: group.updatedAtUtc ?? null
        };
  const baseIps = held?.ips ?? initialIps;
  const removedSet = new Set(removedIps);
  const currentMembers = baseIps.filter((ip: string) => !removedSet.has(ip));
  const currentMemberSet = new Set(currentMembers);
  const chosenList = [...chosen.selected].filter((ip: string) => !baseIps.includes(ip));
  const pendingIps = [...currentMembers, ...chosenList];
  // Read when a save answers: the pane stays editable while it runs, and an edit made meanwhile
  // must not be cleared as if it had been sent.
  const editsRef = useRef({ removedIps, chosen: chosenList });
  editsRef.current = { removedIps, chosen: chosenList };

  // One row for All traffic, then one per other service set of all-traffic rules the members hold,
  // a draft names or this pane picked. Each row saves its rules with the services they were read
  // with. Prefill traffic is one setting on its own pane, so no prefill rule draws a row here.
  const storedKinds = new Map<string, RuleKind>([[kindKey(ALL_TRAFFIC), ALL_TRAFFIC]]);
  const noteKind = (kind: RuleKind): void => {
    storedKinds.set(kindKey(kind), { traffic: kind.traffic, services: kind.services });
  };
  rules
    .filter((rule: ClientExclusionRule) => rule.traffic === 'all' && currentMemberSet.has(rule.ip))
    .forEach(noteKind);
  Object.values(drafts)
    .filter((draft: RuleRowDraft) => currentMemberSet.has(draft.origin.ip))
    .forEach((draft: RuleRowDraft) => noteKind(draft.origin));
  Object.values(kindEdits).forEach((edit: KindEdit) => noteKind(edit.kind));
  const rows: KindRow[] = [...storedKinds].map(([key, kind]: [string, RuleKind]) => ({
    key,
    kind
  }));

  /** One address's stored rules of a row's kind, with its draft. */
  const entryAt = (row: KindRow, ip: string): RuleRowEntry => {
    const origin: RuleIdentity = { ip, ...row.kind };
    const key = identityKey(origin);
    return {
      key,
      origin,
      stored: rulesAt(rules, origin),
      draft: drafts[key] ?? null
    };
  };
  const controlChange = (row: KindRow, ip: string, mode: RuleMode): RuleChange => {
    const target: RuleIdentity = { ip, ...row.kind };
    return { from: target, to: mode === 'count' ? null : { ...target, mode } };
  };

  /** What saving one member's rule of one row writes, or null when nothing changed for it. */
  const memberChange = (row: KindRow, ip: string): RuleChange | null => {
    const entry = entryAt(row, ip);
    if (entry.draft !== null) return controlChange(row, ip, entry.draft.mode);
    // The row's pick reaches an address that became a member after it, such as a new entry's
    // addresses once the create stored them.
    const edit = kindEdits[row.key];
    return edit === undefined ? null : controlChange(row, ip, edit.mode);
  };
  const memberChanges = (ips: string[]): RuleChange[] =>
    rows.flatMap((row: KindRow) =>
      ips
        .map((ip: string) => memberChange(row, ip))
        .filter((change: RuleChange | null): change is RuleChange => change !== null)
    );

  // Every control reads the members' rules as this pane's edits would leave them.
  const pendingRules = buildRuleList(rules, memberChanges(currentMembers));
  const modesOf = (row: KindRow): Map<RuleMode, number> =>
    memberModes(pendingRules, currentMembers, row.kind);
  // With no member yet a row holds what was picked for the addresses being added, else Count;
  // members that disagree read as Mixed until a mode is picked.
  const shownModeOf = (row: KindRow): RuleMode | null => {
    const modes = modesOf(row);
    if (modes.size === 0) return kindEdits[row.key]?.mode ?? 'count';
    return modes.size === 1 ? [...modes.keys()][0] : null;
  };
  const reviewNeeded = rows.some((row: KindRow) =>
    currentMembers.some((ip: string) => changedElsewhere(entryAt(row, ip)) !== null)
  );

  const ruleChangesFor = (targets: string[]): RuleChange[] => {
    // An address added to the client takes each row's mode; a Mixed row gives it none.
    const added = targets.filter((ip: string) => !currentMemberSet.has(ip));
    return [
      ...memberChanges(targets.filter((ip: string) => currentMemberSet.has(ip))),
      ...rows.flatMap((row: KindRow) => {
        const mode = shownModeOf(row);
        return mode === null ? [] : added.map((ip: string) => controlChange(row, ip, mode));
      })
    ];
  };

  const ruleListChanged = (targets: string[]): boolean =>
    serializeRules(buildRuleList(rules, ruleChangesFor(targets))) !== serializeRules(rules);

  const groupDirty =
    held !== null
      ? nickname.trim() !== held.nickname ||
        description.trim() !== held.description ||
        separateMemberRows !== held.separateMemberRows ||
        removedIps.length > 0 ||
        chosenList.length > 0
      : nickname.trim() !== '';
  const ruleDirty = ruleListChanged(pendingIps);
  const dirty = isNew || groupDirty || ruleDirty;

  /**
   * Adopts the nickname as the server now holds it after a save was turned down, and takes its
   * stamp with it so the next attempt is checked against that copy rather than the refused one.
   * The chosen and removed addresses are left alone: they are the editor's own work.
   */
  const reseedFromServerCopy = (current: ClientGroup): void => {
    setNickname(current.nickname);
    setDescription(current.description ?? '');
    setSeparateMemberRows(current.separateMemberRows);
    startedFromRef.current = current;
  };

  const nicknameEdit: NicknameEdit = {
    nickname: nickname.trim(),
    description: description.trim(),
    separateMemberRows,
    heldIps: baseIps,
    ips: pendingIps
  };
  const nicknameRef = useRef<HTMLInputElement>(null);
  const {
    save: saveNickname,
    refusal,
    putBack,
    startOver
  } = useRefusedSave<NicknameEdit, SetMembersResponse, ClientGroup>({
    values: nicknameEdit,
    send: async (values: NicknameEdit, from: ClientGroup) => {
      startedFromRef.current = from;
      // The fields are written first and writing them moves the stamp, so this is the one place the
      // copy the pane started from can still be compared against the server's.
      const fields = await updateClientGroup(from.id, {
        nickname: values.nickname,
        description: values.description || undefined,
        separateMemberRows: values.separateMemberRows,
        expectedUpdatedAtUtc: from.updatedAtUtc ?? from.createdAtUtc
      });
      if (fields.status === 'stale') return { status: 'stale', current: fields.currentGroup };
      startedFromRef.current = fields;
      // A nickname found by findOwnCreate is not drawn here yet, so an address someone else gave it
      // since is kept rather than removed unseen.
      const addedElsewhere =
        savedGroupId !== null
          ? []
          : from.memberIps.filter(
              (ip: string) =>
                !unansweredCreatesRef.current.some(({ sent }) => sent.ips.includes(ip))
            );
      const ips = [...values.ips, ...addedElsewhere];
      if (sameStoredValue(ips, from.memberIps)) {
        return { status: 'saved', saved: { group: fields, rejectedIps: [] } };
      }
      // One request carries the whole membership, so a partial apply cannot leave earlier addresses
      // committed with no way back.
      const members = await setMembers(from.id, ips, fields.updatedAtUtc ?? fields.createdAtUtc);
      if (members.status === 'stale') return { status: 'stale', current: members.currentGroup };
      startedFromRef.current = members.group;
      return { status: 'saved', saved: members };
    },
    // The stamp also moves when someone else changes only the addresses, so they count too: as they
    // were before this pane's address write, or as that write left them.
    landed: (current: ClientGroup, sent: NicknameEdit) =>
      holdsFields(current, sent) &&
      (sameStoredValue(current.memberIps, sent.heldIps) ||
        sameStoredValue(current.memberIps, sent.ips)),
    show: reseedFromServerCopy,
    // The chosen and removed addresses never left the pane, so only the fields go back.
    giveBack: (typed: NicknameEdit) => {
      setNickname(typed.nickname);
      setDescription(typed.description);
      setSeparateMemberRows(typed.separateMemberRows);
    }
  });

  /** The nickname an unanswered create of this pane stored, or null when the server holds none. */
  const findOwnCreate = async (): Promise<ClientGroup | null> => {
    if (unansweredCreatesRef.current.length === 0) return null;
    const listed = await ApiService.getClientGroups(AbortSignal.timeout(SAVE_TIMEOUT_MS));
    return ownCreateIn(listed, unansweredCreatesRef.current, holdsFields) ?? null;
  };

  const handleSave = async (): Promise<void> => {
    // Mock mode shows generated data, so nothing done on it reaches the real server.
    if (mockMode || savingRef.current || reviewNeeded) return;
    const writesGroup = groupDirty;
    // Several addresses are one client only under a nickname; one address may save a rule alone.
    const needsNickname = savedGroupId !== null || pendingIps.length > 1;
    if (needsNickname && nicknameEdit.nickname === '') {
      setFailure(
        failedWith({
          title: t('modals.clientGroup.errors.nicknameRequired'),
          text: null,
          retry: false
        })
      );
      return;
    }
    if (pendingIps.length === 0) {
      setFailure(
        failedWith({
          title: t('modals.clientGroup.errors.needsOneAddress'),
          text: null,
          retry: false
        })
      );
      return;
    }

    savingRef.current = true;
    setSaving(true);
    let groupWritten = false;
    let rejected: string[] = [];
    let madeGroupId = createdGroupId;
    try {
      if (writesGroup) {
        // A nickname this pane created is edited, never created again.
        let stored = startedFromRef.current ?? (await findOwnCreate());
        let created: CreateClientGroupResult | null = null;
        if (stored === null) {
          const knownIds = new Set(clientGroups.map((one: ClientGroup) => one.id));
          try {
            created = await createClientGroup({
              nickname: nicknameEdit.nickname,
              description: nicknameEdit.description || undefined,
              initialIps: pendingIps,
              separateMemberRows
            });
          } catch (err: unknown) {
            if (isUnansweredError(err)) {
              unansweredCreatesRef.current.push({ sent: nicknameEdit, knownIds });
              throw err;
            }
            // An earlier create can land after the read above, and then this one is refused for the
            // nickname the pane itself made.
            stored = await findOwnCreate();
            if (stored === null) throw err;
          }
        }
        if (stored !== null) {
          const answer = await saveNickname(stored);
          if (answer.status === 'stale') {
            setFailure(
              failedWith({
                title: t('management.sections.clients.pane.unsavedPart.nickname'),
                text: t('modals.clientGroup.errors.changedElsewhere'),
                retry: false,
                refused: true
              })
            );
            return;
          }
          rejected = answer.saved.rejectedIps;
          if (savedGroupId === null) {
            setCreatedGroupId(stored.id);
            madeGroupId = stored.id;
          }
        } else if (created !== null) {
          if (created.status === 'rejected') {
            // Not one address could be taken, so the server rolled the nickname back and there
            // is nothing to edit: no id is kept.
            setFailure(
              failedWith({
                title: t('management.sections.clients.pane.unsavedPart.nickname'),
                text: t('modals.clientGroup.errors.noAddressesAccepted', {
                  addresses: created.rejectedIps.join(', ')
                }),
                retry: false
              })
            );
            return;
          }
          setCreatedGroupId(created.id);
          startedFromRef.current = created;
          rejected = created.rejectedIps;
          madeGroupId = created.id;
        }
        groupWritten = true;
        // The membership just sent is stored now. Picks and marks made while the request ran are
        // newer, so the marks are rebuilt against what the server holds: each address the newer
        // edit still wants changed shows once, and a refused address is not offered again.
        const latest = editsRef.current;
        const latestRemoved = new Set(latest.removedIps);
        const storedIps = pendingIps.filter((ip: string) => !rejected.includes(ip));
        setWritten({
          ips: storedIps,
          nickname: nicknameEdit.nickname,
          description: nicknameEdit.description,
          separateMemberRows,
          listStamp: group?.updatedAtUtc ?? null
        });
        const desired = [
          ...baseIps.filter((ip: string) => !latestRemoved.has(ip)),
          ...latest.chosen
        ].filter((ip: string) => !rejected.includes(ip));
        setRemovedIps(storedIps.filter((ip: string) => !desired.includes(ip)));
        chosen.clear();
        chosen.setMany(
          desired.filter((ip: string) => !storedIps.includes(ip)),
          true
        );
      }

      const accepted = pendingIps.filter((ip: string) => !rejected.includes(ip));
      if (accepted.length > 0) {
        const acceptedSet = new Set(accepted);
        const sentDrafts = drafts;
        const sentEdits = kindEdits;
        const sentFrom = rules;
        // Picks the server already holds, such as those of a save whose answer was lost, are saved
        // without a request; kept as drafts they would read as this pane's own unsaved change.
        const saved = ruleListChanged(accepted) ? await saveRules(ruleChangesFor(accepted)) : rules;
        if (saved !== null) {
          // An edit made while the request ran is newer than the answer, so it stays a draft,
          // judged from the answer.
          setDrafts((previous: Record<string, RuleRowDraft>) =>
            Object.fromEntries(
              Object.entries(previous)
                .filter(
                  ([key, draft]: [string, RuleRowDraft]) =>
                    sentDrafts[key] !== draft || !acceptedSet.has(draft.origin.ip)
                )
                .map(([key, draft]: [string, RuleRowDraft]): [string, RuleRowDraft] => [
                  key,
                  rebaseDraft(draft, sentFrom, saved)
                ])
            )
          );
          setKindEdits((previous: Record<string, KindEdit>) =>
            Object.fromEntries(
              Object.entries(previous).filter(
                ([key, edit]: [string, KindEdit]) => sentEdits[key] !== edit
              )
            )
          );
        }
      }

      if (rejected.length > 0) {
        setFailure(
          failedWith({
            title: t('modals.clientGroup.errors.addressesRejected', {
              addresses: rejected.join(', ')
            }),
            text: null,
            retry: false
          })
        );
        return;
      }
      // The last failure stayed on screen until this save answered, and so did the box about a
      // refused nickname, which a save of only a rule does not reach.
      setFailure(null);
      if (refusal !== null) startOver();
      // The pane keeps its key through both writes; only now does the selection move to the row
      // the save made: the new nickname, or the one address a new entry gave a rule.
      if (madeGroupId !== null) {
        onSaved({ kind: 'group', id: madeGroupId });
      } else if (isNew) {
        onSaved({ kind: 'address', ip: pendingIps[0] });
      }
    } catch (err: unknown) {
      const unsaved = groupWritten
        ? t('management.sections.clients.pane.unsavedPart.rule')
        : writesGroup
          ? t('management.sections.clients.pane.unsavedPart.nickname')
          : t('management.sections.clients.errors.failedToUpdateExcluded');
      setFailure(failedWith({ ...changeFailure(unsaved, err), retry: true }));
    } finally {
      savingRef.current = false;
      setSaving(false);
    }
  };

  /** Gives each of `ips` a draft of `mode` in one row. */
  const setMemberDrafts = (row: KindRow, ips: string[], mode: RuleMode): void => {
    setDrafts((previous: Record<string, RuleRowDraft>) => ({
      ...previous,
      ...Object.fromEntries(
        ips.map((ip: string) => {
          const entry = entryAt(row, ip);
          return [entry.key, editRow(entry, mode)];
        })
      )
    }));
  };

  // A row pick sets every address, and the per-address list follows it.
  const pickMode = (row: KindRow, mode: RuleMode): void => {
    setKindEdits((previous: Record<string, KindEdit>) => ({
      ...previous,
      [row.key]: { kind: row.kind, mode }
    }));
    setMemberDrafts(row, currentMembers, mode);
  };

  const modeSummary = (modes: Map<RuleMode, number>): string =>
    [...modes.entries()]
      .map(([mode, count]: [RuleMode, number]) =>
        t('management.sections.clients.pane.mixedPart', { count, mode: t(MODE_LABEL_KEYS[mode]) })
      )
      .join(', ');

  const rowLine = (row: KindRow, mode: RuleMode | null): string => {
    // With one address there is no per-address list, so its review line is the row's own.
    const own =
      currentMembers.length === 1 ? elsewhereLine(entryAt(row, currentMembers[0]), t) : null;
    if (own !== null) return own;
    return mode === null
      ? t('management.sections.clients.pane.mixedRule', { summary: modeSummary(modesOf(row)) })
      : t(`management.sections.clients.effect.${mode}`);
  };

  const addressesOf = (row: KindRow): RuleAddressEntry[] =>
    currentMembers.length < 2
      ? []
      : currentMembers.map((ip: string) => {
          const own = memberModes(pendingRules, [ip], row.kind);
          return {
            ip,
            label: resolveClientLabel(ip, null, getHostnameForIp(ip)).text,
            mode: own.size === 1 ? [...own.keys()][0] : null,
            line: elsewhereLine(entryAt(row, ip), t),
            onPick: (mode: RuleMode) => setMemberDrafts(row, [ip], mode)
          };
        });

  const addressSummary = (ips: string[]): string =>
    ips.length > 2
      ? t('management.sections.clients.list.addressCount', { count: ips.length })
      : ips.join(', ');

  const unnamedLabel = initialIps.length === 1 ? getHostnameForIp(initialIps[0]) : null;
  const title =
    group !== null
      ? group.nickname
      : isNew
        ? t('management.sections.clients.pane.newNickname')
        : (unnamedLabel ?? initialIps.join(', '));
  // A nicknamed client's description is in its Description box right under the header, so the
  // header names only its addresses.
  const headerLines: React.ReactNode[] =
    group !== null
      ? [addressSummary(group.memberIps)]
      : isNew
        ? [
            pendingIps.length === 0
              ? t('management.sections.clients.pane.pickAddresses')
              : t('management.sections.clients.pane.pickedCount', { count: pendingIps.length })
          ]
        : [unnamedLabel === null ? noNameLine : initialIps[0]];

  const [menuOpen, setMenuOpen] = useState(false);
  const showsGroupFields = group !== null || isNew || nickname.trim() !== '';

  const renderFailure = (): React.ReactNode => {
    if (reviewNeeded) {
      return (
        <Alert color="warning">
          <span className="text-sm">
            {t('management.sections.clients.pane.reviewChangedRules')}
          </span>
        </Alert>
      );
    }
    if (failure === null || failure.refused) return null;
    return (
      <Alert color="error" title={failure.title} key={failure.attempt}>
        {failure.text !== null && <p className="text-sm">{failure.text}</p>}
      </Alert>
    );
  };

  const knownIpSet = useMemo(() => new Set(knownIps), [knownIps]);

  return (
    <>
      <PaneHeader
        title={title}
        lines={headerLines}
        actions={
          group !== null ? (
            <RowActionsMenu open={menuOpen} onOpenChange={setMenuOpen}>
              {(close: () => void) => (
                <DisabledActionGate
                  disabled={mockMode}
                  reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                  label={t('management.sections.clients.deleteNickname')}
                  position="left"
                  className="block w-full"
                >
                  <ActionMenuDangerItem
                    icon={<Trash2 className="w-4 h-4" />}
                    disabled={mockMode}
                    onClick={() => {
                      close();
                      onDelete(group);
                    }}
                  >
                    {t('management.sections.clients.deleteNickname')}
                  </ActionMenuDangerItem>
                </DisabledActionGate>
              )}
            </RowActionsMenu>
          ) : undefined
        }
      />
      <div className="pane-body">
        <PaneSection title={t('management.sections.clients.sections.name')}>
          <PaneSettingRow label={t('management.sections.clients.fields.nickname')}>
            <TextInput
              {...noAutofill}
              ref={nicknameRef}
              size="md"
              className="clients-field max-w-md"
              value={nickname}
              onChange={(event: React.ChangeEvent<HTMLInputElement>) =>
                setNickname(event.target.value)
              }
              placeholder={t('modals.clientGroup.placeholders.name')}
              aria-label={t('management.sections.clients.fields.nickname')}
            />
          </PaneSettingRow>
          {showsGroupFields && (
            <PaneSettingRow label={t('management.sections.clients.fields.description')}>
              {/* A description runs to sentences, so it wraps over several lines; the nickname
                  stays a one-line box. */}
              <textarea
                {...noAutofill}
                rows={3}
                className="themed-input clients-field px-3 py-2 text-sm resize-none"
                value={description}
                onChange={(event: React.ChangeEvent<HTMLTextAreaElement>) =>
                  setDescription(event.target.value)
                }
                placeholder={t('management.sections.clients.placeholders.description')}
                aria-label={t('management.sections.clients.fields.description')}
              />
            </PaneSettingRow>
          )}
          {pendingIps.length > 1 && (
            <PaneSettingRow
              label={t('management.sections.clients.fields.rowPerAddress')}
              help={
                <HelpPopover
                  position="left"
                  width={320}
                  aria-label={t('management.sections.clients.fields.rowPerAddress')}
                >
                  <p>{t('management.sections.clients.rowsMode.help')}</p>
                </HelpPopover>
              }
            >
              <ToggleSwitch
                size="md"
                options={getOnOffOptions(t)}
                value={separateMemberRows ? 'on' : 'off'}
                onChange={(value: string) => setSeparateMemberRows(value === 'on')}
              />
            </PaneSettingRow>
          )}
        </PaneSection>

        <PaneSection title={t('management.sections.clients.sections.stats')}>
          {rows.map((row: KindRow) => {
            const mode = shownModeOf(row);
            return (
              <RuleRow
                key={row.key}
                title={t('management.sections.clients.trafficAll')}
                mode={mode}
                line={rowLine(row, mode)}
                addresses={addressesOf(row)}
                onPickRow={(picked: RuleMode) => pickMode(row, picked)}
              />
            );
          })}
        </PaneSection>

        <PaneSection title={t('management.sections.clients.sections.addresses')}>
          {baseIps.length + chosenList.length === 0 ? (
            <p className="text-sm text-themed-muted">
              {t('management.sections.clients.noAddressesYet')}
            </p>
          ) : (
            <div className="cluster ip-chip-list">
              {baseIps.map((ip: string) => {
                const marked = removedSet.has(ip);
                return (
                  <ClientAddressChip
                    key={ip}
                    ip={ip}
                    hostname={getHostnameForIp(ip)}
                    state={marked ? 'removing' : group === null && isNew ? 'added' : 'current'}
                    staysOnRemove
                    onRemove={() =>
                      setRemovedIps((previous: string[]) =>
                        previous.includes(ip)
                          ? previous.filter((item: string) => item !== ip)
                          : [...previous, ip]
                      )
                    }
                    removeLabel={
                      marked ? t('modals.clientGroup.actions.undoRemove') : t('common.remove')
                    }
                  />
                );
              })}
              {chosenList.map((ip: string) => (
                <ClientAddressChip
                  key={ip}
                  ip={ip}
                  hostname={lookupNames[ip] ?? getHostnameForIp(ip)}
                  state="added"
                  onRemove={() => chosen.toggle(ip)}
                  removeLabel={t('common.remove')}
                  // An address nothing has downloaded from shows no stats once it is saved, so it
                  // says why here rather than looking like a nickname that quietly does nothing.
                  note={
                    addressesUnread || knownIpSet.has(ip)
                      ? undefined
                      : t('modals.clientGroup.messages.notSeenYet')
                  }
                />
              ))}
            </div>
          )}
          <div className="max-w-md">
            <Button
              variant="default"
              fullWidth
              aria-expanded={pickerOpen}
              onClick={() => setPickerOpen(!pickerOpen)}
            >
              {t('management.sections.clients.pane.addAddresses')}
            </Button>
          </div>
          {/* Picks live in this pane, so closing the picker keeps them as "added" chips. */}
          <CollapsibleRegion open={pickerOpen} className="max-w-md">
            <AddressPicker
              knownIps={knownIps}
              addressesUnread={addressesUnread}
              memberIps={baseIps}
              groupId={savedGroupId}
              chosen={chosen}
              lookupNames={lookupNames}
              onLookupNames={(hostname: string, addresses: string[]) =>
                setLookupNames((previous: Record<string, string>) => ({
                  ...previous,
                  ...Object.fromEntries(addresses.map((address: string) => [address, hostname]))
                }))
              }
            />
          </CollapsibleRegion>
        </PaneSection>

        <SaveBar
          dirty={(dirty || failure?.retry === true) && !reviewNeeded && !mockMode}
          saving={saving}
          failure={
            refusal === null ? (
              renderFailure()
            ) : (
              <>
                <ChangedElsewhereAlert
                  key={refusal.attempt}
                  onPutBack={() => {
                    putBack();
                    nicknameRef.current?.focus();
                  }}
                />
                {renderFailure()}
              </>
            )
          }
          label={failure?.retry === true ? t('common.retry') : t('common.save')}
          onSave={() => void handleSave()}
        />
      </div>
    </>
  );
};

export default ClientPane;
