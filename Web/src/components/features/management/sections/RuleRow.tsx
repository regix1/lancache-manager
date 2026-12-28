// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import PaneSettingRow from '@components/common/PaneSettingRow';
import { Button } from '@components/ui/Button';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { MODE_LABEL_KEYS, MODE_TOOLTIP_KEYS, RULE_MODES } from './clientsSave';
import type { RuleAddressEntry, RuleMode } from './types';

interface RuleRowProps {
  /** What the rule covers, named for the pane it sits in. */
  title: string;
  /** The mode every address holds; null while they differ. */
  mode: RuleMode | null;
  /** The muted line under the row: the mode's effect, the Mixed summary, or what changed. */
  line: string;
  /** One entry per address of a client with two or more; empty draws no "Per-address settings". */
  addresses: RuleAddressEntry[];
  onPickRow: (mode: RuleMode) => void;
}

/**
 * One traffic row of a Stats section: its title, its one mode control with the line saying what
 * the mode does, and per address the mode each one holds. Every pick is a draft until the pane's
 * Save; Count is how a rule is cleared.
 */
const RuleRow: React.FC<RuleRowProps> = ({ title, mode, line, addresses, onPickRow }) => {
  const { t } = useTranslation();
  // Open while the addresses differ or one of them needs a review, until the user toggles it.
  const [byAddressToggled, setByAddressToggled] = useState<boolean | null>(null);
  const byAddressOpen =
    byAddressToggled ??
    (mode === null || addresses.some((entry: RuleAddressEntry) => entry.line !== null));

  const modeOptions = RULE_MODES.map((option: RuleMode) => ({
    value: option,
    label: t(MODE_LABEL_KEYS[option]),
    tooltip: t(MODE_TOOLTIP_KEYS[option])
  }));
  const pickFrom =
    (pick: (picked: RuleMode) => void) =>
    (value: string): void => {
      const picked = RULE_MODES.find((candidate: RuleMode) => candidate === value);
      if (picked !== undefined) pick(picked);
    };

  return (
    <div className="clients-exclusion-row">
      <span className="user-settings-field-label min-w-0">{title}</span>
      <SegmentedControl
        showLabels
        size="md"
        fullWidth
        value={mode ?? ''}
        onChange={pickFrom(onPickRow)}
        options={modeOptions}
      />
      <p className="text-sm text-themed-muted">{line}</p>
      {addresses.length > 0 && (
        <>
          <div>
            <Button
              variant="default"
              fullWidth
              aria-expanded={byAddressOpen}
              onClick={() => setByAddressToggled(!byAddressOpen)}
            >
              {byAddressOpen
                ? t('management.sections.clients.pane.hideByAddress')
                : t('management.sections.clients.pane.byAddress')}
            </Button>
          </div>
          <CollapsibleRegion open={byAddressOpen}>
            <div className="clients-address-modes">
              {addresses.map((entry: RuleAddressEntry) => (
                <div key={entry.ip}>
                  <PaneSettingRow label={entry.label}>
                    <SegmentedControl
                      showLabels
                      size="md"
                      fullWidth
                      value={entry.mode ?? ''}
                      onChange={pickFrom(entry.onPick)}
                      options={modeOptions}
                    />
                  </PaneSettingRow>
                  {entry.line !== null && <p className="text-sm text-themed-muted">{entry.line}</p>}
                </div>
              ))}
            </div>
          </CollapsibleRegion>
        </>
      )}
    </div>
  );
};

export default RuleRow;
