// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import PaneHeader from '@components/common/PaneHeader';
import PaneSection from '@components/common/PaneSection';
import SaveBar from '@components/common/SaveBar';
import { Alert } from '@components/ui/Alert';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { changeFailure } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { useSaveFailure } from '@hooks/useSaveFailure';
import type { PersistentPrefillServiceId } from '@components/features/prefill/persistentPrefillTypes';
import {
  MODE_LABEL_KEYS,
  MODE_TOOLTIP_KEYS,
  RULE_MODES,
  buildRuleList,
  changedElsewhere,
  editRow,
  elsewhereLine,
  identityKey,
  rebaseDraft,
  rowChange,
  rulesAt,
  serializeRules,
  serviceNames
} from './clientsSave';
import type {
  RuleChange,
  RuleIdentity,
  RuleMode,
  RuleRowDraft,
  RuleRowEntry,
  SaveRules
} from './types';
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

// The one prefill rule: any address, every service. No stored rule is Count.
const SETTING: RuleIdentity = { ip: '', traffic: 'prefill', services: [] };

/**
 * What happens to prefill traffic from any address: one Count / Stats only / Hidden choice, saved
 * by the pane's Save bar as the one any-address prefill rule, or as no rule for Count. The choice is
 * matched by its identity, never its mode, so a mode another session saved is reviewed instead of
 * written over.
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
  const [draft, setDraft] = useState<RuleRowDraft | null>(null);
  const [saving, setSaving] = useState(false);
  const savingRef = useRef(false);
  const [failure, setFailure] = useSaveFailure<ChangeFailure>((failed: ChangeFailure) => ({
    title:
      failed.title === undefined
        ? t('management.sections.clients.list.prefillTraffic')
        : failed.title,
    reason: failed.text
  }));

  const setting: RuleRowEntry = {
    key: identityKey(SETTING),
    origin: SETTING,
    stored: rulesAt(rules, SETTING),
    draft
  };
  const change = rowChange(setting);
  const changes: RuleChange[] = change === null ? [] : [change];
  const dirty = serializeRules(buildRuleList(rules, changes)) !== serializeRules(rules);
  const reviewNeeded = changedElsewhere(setting) !== null;
  // The server stores at most one any-address prefill rule; no stored rule reads as Count.
  const mode: RuleMode =
    draft !== null ? draft.mode : setting.stored.length === 0 ? 'count' : setting.stored[0].mode;
  const elsewhere = elsewhereLine(setting, t);
  const line = elsewhere !== null ? elsewhere : t(`management.sections.clients.effect.${mode}`);

  const pickMode = (value: string): void => {
    const picked = RULE_MODES.find((candidate: RuleMode) => candidate === value);
    if (picked !== undefined) setDraft(editRow(setting, picked));
  };

  const handleSave = async (): Promise<void> => {
    // Mock mode shows generated data, so nothing done on it reaches the real server.
    if (mockMode || savingRef.current || reviewNeeded) return;
    savingRef.current = true;
    setSaving(true);
    const sentDraft = draft;
    const sentFrom = rules;
    try {
      const saved = await saveRules(changes);
      // The last failure stays on screen until this answer replaces it.
      setFailure(null);
      // A pick made while the request ran is newer than the answer, so it stays a draft, judged
      // from the answer.
      if (saved !== null) {
        setDraft((current: RuleRowDraft | null) =>
          current === sentDraft || current === null ? null : rebaseDraft(current, sentFrom, saved)
        );
      }
    } catch (err: unknown) {
      const title = t('management.sections.clients.errors.failedToUpdateExcluded');
      setFailure(failedWith(changeFailure(title, err)));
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
              <p>{t('management.sections.clients.prefill.recognizedBy')}</p>
              <p>{t('management.sections.clients.prefill.sharedAddress')}</p>
              <HelpSection title={t('management.sections.clients.prefill.keepCounting')}>
                <ul className="list-disc pl-4 space-y-1">
                  {lastRunBeforeAddressesUtc !== undefined && (
                    <li>
                      {t('management.sections.clients.prefill.unrecognized.beforeDate', {
                        date: lastRunBeforeAddresses
                      })}
                    </li>
                  )}
                  <li>{t('management.sections.clients.prefill.unrecognized.startFailed')}</li>
                  <li>{t('management.sections.clients.prefill.unrecognized.unreadLog')}</li>
                  <li>{t('management.sections.clients.prefill.unrecognized.olderImages')}</li>
                </ul>
              </HelpSection>
            </HelpPopover>
          }
        >
          <p className="text-sm text-themed-muted">
            {t('management.sections.clients.prefill.appliesToPast')}
          </p>
          <div className="clients-exclusion-row">
            <SegmentedControl
              showLabels
              size="md"
              fullWidth
              value={mode}
              onChange={pickMode}
              options={RULE_MODES.map((option: RuleMode) => ({
                value: option,
                label: t(MODE_LABEL_KEYS[option]),
                tooltip: t(MODE_TOOLTIP_KEYS[option])
              }))}
            />
            <p className="text-sm text-themed-muted">{line}</p>
          </div>
          {/* Only a stored rule is affected by a run it cannot see; a draft has done nothing yet. */}
          {setting.stored.length > 0 &&
            unmeasuredPrefillPlatforms.map((platform: PersistentPrefillServiceId) => (
              <Alert key={platform} color="warning" className="max-w-md">
                <span className="text-sm">
                  {t('management.sections.clients.prefill.lastRunUnmeasured', {
                    service: serviceNames([platform], t)
                  })}
                </span>
              </Alert>
            ))}
        </PaneSection>

        <SaveBar
          dirty={(dirty || failure !== null) && !reviewNeeded && !mockMode}
          saving={saving}
          failure={
            reviewNeeded ? (
              <Alert color="warning">
                <span className="text-sm">
                  {t('management.sections.clients.pane.reviewChangedRules')}
                </span>
              </Alert>
            ) : failure === null ? null : (
              <Alert color="error" title={failure.title} key={failure.attempt}>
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
