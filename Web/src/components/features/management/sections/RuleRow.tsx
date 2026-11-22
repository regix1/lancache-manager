import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Trash2, Undo2 } from 'lucide-react';
import PaneSettingRow from '@components/common/PaneSettingRow';
import { Alert } from '@components/ui/Alert';
import { RowActionsMenu } from '@components/ui/RowActionsMenu';
import { ActionMenuDangerItem, ActionMenuItem } from '@components/ui/ActionMenu';
import { Button } from '@components/ui/Button';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { MultiSelectDropdown } from '@components/ui/MultiSelectDropdown';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { PERSISTENT_PREFILL_SERVICES } from '@components/features/prefill/persistentPrefillConstants';
import type { PersistentPrefillServiceId } from '@components/features/prefill/persistentPrefillTypes';
import { MODE_LABEL_KEYS, MODE_TOOLTIP_KEYS, RULE_MODES } from './clientsSave';
import type { RuleAddressEntry, RuleKind, RuleMode } from './types';

interface RuleRowProps {
  /** What the rule covers, named for the pane it sits in. */
  title: string;
  /** The traffic the row covers and, for prefill traffic, its services as edited. */
  kind: RuleKind;
  /** The mode every address holds; null while they differ. */
  mode: RuleMode | null;
  /** The muted line under the row: the mode's effect, the Mixed summary, or what changed. */
  line: string;
  removed: boolean;
  /** One entry per address of a client with two or more; empty draws no "Per-address settings". */
  addresses: RuleAddressEntry[];
  onPickRow: (mode: RuleMode) => void;
  onServices: (services: PersistentPrefillServiceId[]) => void;
  /** Why this row's last services pick was turned down, shown under its services picker. */
  servicesNotice?: string;
  /** A prefill row's menu; the All traffic row has none, since Count is how it is cleared. */
  onRemove?: () => void;
  onUndoRemove?: () => void;
}

/**
 * One traffic row of a Stats section: its title with the row's menu, its one mode control with
 * the line saying what the mode does, a prefill row's services, and per address the mode each one
 * holds. Every pick is a draft until the pane's Save.
 */
const RuleRow: React.FC<RuleRowProps> = ({
  title,
  kind,
  mode,
  line,
  removed,
  addresses,
  onPickRow,
  onServices,
  servicesNotice,
  onRemove,
  onUndoRemove
}) => {
  const { t } = useTranslation();
  const [menuOpen, setMenuOpen] = useState(false);
  // Open while the addresses differ or one of them needs a review, until the user toggles it.
  const [byAddressToggled, setByAddressToggled] = useState<boolean | null>(null);
  const byAddressOpen =
    byAddressToggled ??
    (mode === null || addresses.some((entry: RuleAddressEntry) => entry.line !== null));

  const modeOptions = RULE_MODES.map((option: RuleMode) => ({
    value: option,
    label: t(MODE_LABEL_KEYS[option]),
    tooltip: t(MODE_TOOLTIP_KEYS[option]),
    disabled: removed
  }));
  const pickFrom =
    (pick: (picked: RuleMode) => void) =>
    (value: string): void => {
      const picked = RULE_MODES.find((candidate: RuleMode) => candidate === value);
      if (picked !== undefined) pick(picked);
    };

  return (
    <div className="clients-exclusion-row">
      {/* The menu acts on the whole rule, so it sits on the rule's title line, not beside one
          control. The line takes the control height whether or not a menu is drawn, so every
          rule's title sits the same distance above its control. */}
      <div className="flex items-center justify-between gap-2 control-h-md">
        <span className="user-settings-field-label min-w-0">{title}</span>
        {onRemove !== undefined && onUndoRemove !== undefined && (
          <RowActionsMenu size="md" open={menuOpen} onOpenChange={setMenuOpen}>
            {(close: () => void) =>
              removed ? (
                <ActionMenuItem
                  icon={<Undo2 className="w-4 h-4" />}
                  onClick={() => {
                    close();
                    onUndoRemove();
                  }}
                >
                  {t('modals.clientGroup.actions.undoRemove')}
                </ActionMenuItem>
              ) : (
                <ActionMenuDangerItem
                  icon={<Trash2 className="w-4 h-4" />}
                  onClick={() => {
                    close();
                    onRemove();
                  }}
                >
                  {t('common.remove')}
                </ActionMenuDangerItem>
              )
            }
          </RowActionsMenu>
        )}
      </div>
      <SegmentedControl
        showLabels
        size="md"
        fullWidth
        value={mode ?? ''}
        onChange={pickFrom(onPickRow)}
        options={modeOptions}
      />
      <p className="text-sm text-themed-muted">{line}</p>
      {kind.traffic === 'prefill' && (
        <MultiSelectDropdown
          options={PERSISTENT_PREFILL_SERVICES.map((item) => ({
            value: item.service,
            label: t(item.labelKey)
          }))}
          values={kind.services}
          onChange={(values: string[]) =>
            onServices(
              PERSISTENT_PREFILL_SERVICES.filter((item) => values.includes(item.service)).map(
                (item) => item.service
              )
            )
          }
          // The rule's title names the services, so the trigger names the field and its chip
          // carries the count.
          placeholder={t('management.sections.clients.servicesLabel')}
          keepPlaceholder
          title={t('management.sections.clients.servicesLabel')}
          minSelections={0}
          // Addresses that differ would each need their own services, so a Mixed row is unified
          // first.
          disabled={removed || mode === null}
          className="w-full"
        />
      )}
      {/* Under the picker, so the trigger and its open menu stay where the pick was made. */}
      {servicesNotice !== undefined && (
        <Alert color="yellow">
          <span className="text-sm">{servicesNotice}</span>
        </Alert>
      )}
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
