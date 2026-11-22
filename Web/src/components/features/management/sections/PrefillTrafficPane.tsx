import React, { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import PaneHeader from '@components/common/PaneHeader';
import PaneSection from '@components/common/PaneSection';
import SaveBar from '@components/common/SaveBar';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { HelpPopover } from '@components/ui/HelpPopover';
import { getErrorMessage } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import type { PersistentPrefillServiceId } from '@components/features/prefill/persistentPrefillTypes';
import RuleRow from './RuleRow';
import {
  MODE_LABEL_KEYS,
  buildRuleList,
  changedElsewhere,
  editRow,
  elsewhereLine,
  firstFreeServices,
  rowChange,
  ruleRows,
  serializeRules,
  serviceNames,
  servicesTaken,
  sharedServices,
  type ServicesPick
} from './clientsSave';
import type { RuleChange, RuleMode, RuleRowDraft, RuleRowEntry, SaveRules } from './types';
import type { ClientExclusionRule } from '../../../../types';

interface PrefillTrafficPaneProps {
  /** The rule list last loaded from the server. */
  rules: ClientExclusionRule[];
  /** Services whose last prefill run recorded no address, so no prefill rule covers that run. */
  unmeasuredPrefillPlatforms: PersistentPrefillServiceId[];
  /** Start of the newest run recorded before this server recorded run addresses; absent when none. */
  lastRunBeforeAddressesUtc: string | undefined;
  mockMode: boolean;
  saveRules: SaveRules;
}

// A new rule starts as Stats only: still visible in downloads, left out of the totals.
const NEW_RULE_DRAFT: Omit<RuleRowDraft, 'startedFrom'> = {
  origin: { ip: '', traffic: 'prefill', services: [] },
  added: true,
  traffic: 'prefill',
  services: [],
  mode: 'exclude'
};

/**
 * What happens to prefill traffic from any address: one row per stored Any-address prefill rule,
 * each matched by its traffic and services, so a Save replaces a rule another session changed
 * instead of storing a second one beside it.
 */
const PrefillTrafficPane: React.FC<PrefillTrafficPaneProps> = ({
  rules,
  unmeasuredPrefillPlatforms,
  lastRunBeforeAddressesUtc,
  mockMode,
  saveRules
}) => {
  const { t } = useTranslation();
  const lastRunBeforeAddresses = useFormattedDateTime(lastRunBeforeAddressesUtc);
  const [drafts, setDrafts] = useState<Record<string, RuleRowDraft>>({});
  const nextRowIdRef = useRef(0);
  const [saving, setSaving] = useState(false);
  const savingRef = useRef(false);
  const [failure, setFailure] = useState<FailureAttempt | null>(null);
  const [refusedPick, setRefusedPick] = useState<ServicesPick | null>(null);

  const rows: RuleRowEntry[] = ruleRows(
    rules,
    (rule: ClientExclusionRule) => rule.ip === '' && rule.traffic === 'prefill',
    drafts
  );
  const changes: RuleChange[] = rows
    .map(rowChange)
    .filter((change: RuleChange | null): change is RuleChange => change !== null);
  const dirty = serializeRules(buildRuleList(rules, changes)) !== serializeRules(rules);
  const reviewNeeded = rows.some((row: RuleRowEntry) => changedElsewhere(row) !== null);
  const rowServices = (row: RuleRowEntry): PersistentPrefillServiceId[] =>
    row.draft?.services ?? row.origin.services;
  // A removed row counts: it is still drawn, and a second row on its services would cancel the
  // removal on Save.
  const drawnServices = rows.map(rowServices);
  const addServices = firstFreeServices(drawnServices);
  // Two rows on one set can still come from a reload that stored a rule at an added row's services.
  const duplicate = sharedServices(drawnServices);
  // Read from the rows on screen, so a reload that frees the set takes the line away.
  const pickHolder =
    refusedPick === null || !rows.some((row: RuleRowEntry) => row.key === refusedPick.rowKey)
      ? undefined
      : rows.find(
          (row: RuleRowEntry) =>
            row.key !== refusedPick.rowKey &&
            servicesTaken([rowServices(row)], refusedPick.services)
        );
  // Only a stored rule is affected by a run it cannot see; a draft has done nothing yet.
  const ruleSaved = rows.some((row: RuleRowEntry) => row.stored.length > 0);

  const editRowDraft = (
    row: RuleRowEntry,
    edit: Partial<Pick<RuleRowDraft, 'traffic' | 'services' | 'mode'>>
  ): void => {
    setDrafts((previous: Record<string, RuleRowDraft>) => ({
      ...previous,
      [row.key]: editRow(row, edit)
    }));
  };

  const dropRowDraft = (row: RuleRowEntry): void => {
    setDrafts((previous: Record<string, RuleRowDraft>) =>
      Object.fromEntries(
        Object.entries(previous).filter(([key]: [string, RuleRowDraft]) => key !== row.key)
      )
    );
  };

  const storedModes = (row: RuleRowEntry): RuleMode[] => [
    ...new Set(row.stored.map((rule: ClientExclusionRule) => rule.mode))
  ];
  // Two stored modes for one identity read as Mixed until a mode is picked, and a Save with the
  // control untouched keeps both.
  const shownMode = (row: RuleRowEntry): RuleMode | null => {
    if (row.draft !== null && row.draft.mode !== 'removed') return row.draft.mode;
    const modes = storedModes(row);
    return modes.length === 1 ? modes[0] : null;
  };
  const storedModeNames = (row: RuleRowEntry): string =>
    storedModes(row)
      .map((mode: RuleMode) => t(MODE_LABEL_KEYS[mode]))
      .join(' / ');

  const handleAdd = (): void => {
    // The button is disabled while every starting set is held.
    if (addServices === null) return;
    nextRowIdRef.current += 1;
    const key = `new:${nextRowIdRef.current}`;
    setRefusedPick(null);
    setDrafts((previous: Record<string, RuleRowDraft>) => ({
      ...previous,
      [key]: {
        ...NEW_RULE_DRAFT,
        origin: { ...NEW_RULE_DRAFT.origin, services: addServices },
        services: addServices,
        startedFrom: ''
      }
    }));
  };

  // A set another row holds is turned down: Save writes one rule per set, so the two rows would
  // save as one.
  const pickServices = (row: RuleRowEntry, services: PersistentPrefillServiceId[]): void => {
    const others = rows.filter((other: RuleRowEntry) => other.key !== row.key).map(rowServices);
    if (servicesTaken(others, services)) {
      setRefusedPick({ rowKey: row.key, services });
      return;
    }
    setRefusedPick(null);
    editRowDraft(row, { services });
  };

  const handleSave = async (): Promise<void> => {
    // Mock mode shows generated data, so nothing done on it reaches the real server.
    if (mockMode || savingRef.current || reviewNeeded) return;
    savingRef.current = true;
    setSaving(true);
    const sentDrafts = drafts;
    try {
      const saved = await saveRules(changes);
      // The last failure stays on screen until this answer replaces it.
      setFailure(null);
      if (saved !== null) {
        // An edit made while the request ran is newer than the answer, so it stays a draft.
        setDrafts((previous: Record<string, RuleRowDraft>) =>
          Object.fromEntries(
            Object.entries(previous).filter(
              ([key, draft]: [string, RuleRowDraft]) => sentDrafts[key] !== draft
            )
          )
        );
      }
    } catch (err: unknown) {
      setFailure(failedAttempt(getErrorMessage(err)));
    } finally {
      savingRef.current = false;
      setSaving(false);
    }
  };

  return (
    <>
      <PaneHeader
        title={t('management.sections.clients.list.prefillTraffic')}
        lines={[t('management.sections.clients.prefill.subtitle')]}
      />
      <div className="pane-body">
        <PaneSection
          title={t('management.sections.clients.prefill.everyClient')}
          help={
            <HelpPopover
              position="left"
              width={320}
              aria-label={t('management.sections.clients.prefill.helpLabel')}
            >
              <p>
                {lastRunBeforeAddressesUtc === undefined
                  ? t('management.sections.clients.prefill.cannotRecognizeNoEarlierRuns')
                  : t('management.sections.clients.prefill.cannotRecognize', {
                      date: lastRunBeforeAddresses
                    })}
              </p>
              <p>{t('management.sections.clients.prefill.olderImages')}</p>
            </HelpPopover>
          }
        >
          <p className="text-sm text-themed-muted">
            {t('management.sections.clients.prefill.appliesToPast')}
          </p>
          {rows.length === 0 ? (
            <p className="text-sm text-themed-secondary">
              {t('management.sections.clients.prefill.noRules')}
            </p>
          ) : (
            <div className="clients-traffic-rows divided-list">
              {rows.map((row: RuleRowEntry) => {
                const removed = row.draft?.mode === 'removed';
                const mode = shownMode(row);
                const elsewhere = elsewhereLine(row, t);
                const services = rowServices(row);
                return (
                  <RuleRow
                    key={row.key}
                    // The pane is titled Prefill traffic, so each rule is titled by its services.
                    title={serviceNames(services, t)}
                    kind={{ traffic: 'prefill', services }}
                    mode={mode}
                    line={
                      removed
                        ? t('management.sections.clients.pane.removedOnSave')
                        : elsewhere !== null
                          ? elsewhere
                          : mode === null
                            ? t('management.sections.clients.pane.mixedRule', {
                                summary: storedModeNames(row)
                              })
                            : t(`management.sections.clients.effect.${mode}`)
                    }
                    removed={removed}
                    addresses={[]}
                    onPickRow={(picked: RuleMode) => editRowDraft(row, { mode: picked })}
                    onServices={(services: PersistentPrefillServiceId[]) =>
                      pickServices(row, services)
                    }
                    servicesNotice={
                      refusedPick !== null &&
                      pickHolder !== undefined &&
                      row.key === refusedPick.rowKey
                        ? t(
                            pickHolder.draft?.mode === 'removed'
                              ? 'management.sections.clients.prefill.servicesTakenRemoved'
                              : 'management.sections.clients.prefill.servicesTaken',
                            { services: serviceNames(refusedPick.services, t) }
                          )
                        : undefined
                    }
                    onRemove={() => {
                      setRefusedPick(null);
                      // A row nothing stores (added here, or removed by another session) only
                      // drops its draft.
                      if (row.stored.length === 0) dropRowDraft(row);
                      else editRowDraft(row, { mode: 'removed' });
                    }}
                    onUndoRemove={() => dropRowDraft(row)}
                  />
                );
              })}
            </div>
          )}
          {ruleSaved &&
            unmeasuredPrefillPlatforms.map((platform: PersistentPrefillServiceId) => (
              <Alert key={platform} color="yellow" className="max-w-md">
                <span className="text-sm">
                  {t('management.sections.clients.prefill.lastRunUnmeasured', {
                    service: serviceNames([platform], t)
                  })}
                </span>
              </Alert>
            ))}
          <div className="max-w-md">
            <Button variant="default" fullWidth disabled={addServices === null} onClick={handleAdd}>
              {t('management.sections.clients.addPrefillRule')}
            </Button>
          </div>
          {addServices === null && (
            <p className="text-sm text-themed-muted">
              {t('management.sections.clients.prefill.everyServiceHasRule')}
            </p>
          )}
        </PaneSection>

        <SaveBar
          dirty={(dirty || failure !== null) && !reviewNeeded && duplicate === null && !mockMode}
          saving={saving}
          failure={
            // A review answer can change the rows, so it is asked before the duplicate.
            reviewNeeded ? (
              <Alert color="yellow">
                <span className="text-sm">
                  {t('management.sections.clients.pane.reviewChangedRules')}
                </span>
              </Alert>
            ) : duplicate !== null ? (
              <Alert color="yellow">
                <span className="text-sm">
                  {t('management.sections.clients.prefill.duplicateServices', {
                    services: serviceNames(duplicate, t)
                  })}
                </span>
              </Alert>
            ) : failure === null ? null : (
              <Alert
                color="error"
                title={t('management.sections.clients.errors.failedToUpdateExcluded')}
                key={failure.attempt}
              >
                <p className="text-sm">{failure.text}</p>
              </Alert>
            )
          }
          label={failure === null ? t('common.save') : t('common.retry')}
          onSave={() => void handleSave()}
        />
      </div>
    </>
  );
};

export default PrefillTrafficPane;
