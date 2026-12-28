// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';
import Badge from '@components/ui/Badge';
import { Tooltip } from '@components/ui/Tooltip';
import {
  ScheduledPrefillDownloadFields,
  ScheduledPrefillGameFields,
  ScheduledPrefillNotificationFields,
  ScheduledPrefillScheduleFields
} from './ScheduledPrefillPlatformFields';
import type { ScheduledPrefillSchedule, ScheduledPrefillServiceKey } from './types';

interface ScheduledPrefillPlatformSectionProps {
  serviceKey: ScheduledPrefillServiceKey;
  config: ScheduledPrefillSchedule;
  gameSelectionLoading: boolean;
  gameSelectionBlocked: 'login' | 'container' | null;
  onChange: (schedule: ScheduledPrefillSchedule) => void;
  onSelectGames: () => void;
  onClearGames: () => void;
}
export function ScheduledPrefillPlatformSection({
  onSelectGames,
  onClearGames,
  gameSelectionLoading,
  gameSelectionBlocked,
  ...props
}: ScheduledPrefillPlatformSectionProps) {
  const { t } = useTranslation();
  const baseKey = 'management.schedules.services.scheduledPrefill.config';
  const fieldsDisabled = !props.config.enabled;
  const fields = { ...props, disabled: fieldsDisabled };
  const selectGamesRef = useRef<HTMLSpanElement>(null);
  const selectGamesReasonId = `scheduled-prefill-select-games-reason-${props.serviceKey}`;
  const blockedReasonActive =
    gameSelectionBlocked !== null && !fieldsDisabled && !gameSelectionLoading;
  const selectGamesReason = t(
    gameSelectionBlocked === 'container'
      ? `${baseKey}.selectedGames.startContainerFirst`
      : `${baseKey}.selectedGames.signInToSelectGames`,
    { service: t(`prefill.persistent.services.${props.serviceKey}`) }
  );
  const openGameSelection = () => {
    if (fieldsDisabled || gameSelectionLoading || gameSelectionBlocked) return;
    selectGamesRef.current?.focus({ preventScroll: true });
    onSelectGames();
  };
  return (
    <div
      className={`scheduled-prefill-platform-section__blocks${fieldsDisabled ? ' scheduled-prefill-platform-section--off' : ''}`}
    >
      <section className="scheduled-prefill-platform-block scheduled-prefill-platform-block--schedule">
        <h3 className="scheduled-prefill-platform-block__title">
          {t(`${baseKey}.platforms.sections.schedule`)}
        </h3>
        <div className="scheduled-prefill-config-modal__settings-list">
          <ScheduledPrefillScheduleFields {...fields} />
        </div>
      </section>
      <section className="scheduled-prefill-platform-block scheduled-prefill-platform-block--games">
        <h3 className="scheduled-prefill-platform-block__title">
          {t(`${baseKey}.platforms.sections.games`)}
        </h3>
        <div className="scheduled-prefill-record-games">
          <Tooltip
            content={blockedReasonActive ? selectGamesReason : null}
            className="scheduled-prefill-record-games__select-help"
          >
            <span
              ref={selectGamesRef}
              className={`scheduled-prefill-record-games__select-trigger${blockedReasonActive ? ' scheduled-prefill-record-games__select-trigger--disabled' : ''}`}
              tabIndex={blockedReasonActive ? 0 : -1}
              aria-label={t(`${baseKey}.actions.selectGames`)}
              aria-describedby={blockedReasonActive ? selectGamesReasonId : undefined}
            >
              <Button
                className="scheduled-prefill-record-games__select"
                onClick={openGameSelection}
                loading={gameSelectionLoading}
                disabled={fieldsDisabled || gameSelectionBlocked !== null}
              >
                {t(`${baseKey}.actions.selectGames`)}
                <Badge variant="neutral" className="badge-count">
                  {props.config.selectedAppIds.length}
                </Badge>
              </Button>
              {blockedReasonActive && (
                <span id={selectGamesReasonId} className="sr-only">
                  {selectGamesReason}
                </span>
              )}
            </span>
          </Tooltip>
          <Button
            onClick={onClearGames}
            disabled={fieldsDisabled || props.config.selectedAppIds.length === 0}
          >
            {t(`${baseKey}.actions.clearGames`)}
          </Button>
        </div>
        <div className="scheduled-prefill-config-modal__settings-list">
          <ScheduledPrefillGameFields {...fields} />
        </div>
      </section>
      <section className="scheduled-prefill-platform-block scheduled-prefill-platform-block--download">
        <h3 className="scheduled-prefill-platform-block__title">
          {t(`${baseKey}.platforms.sections.download`)}
        </h3>
        <div className="scheduled-prefill-config-modal__settings-list">
          <ScheduledPrefillDownloadFields {...fields} />
        </div>
      </section>
      <section className="scheduled-prefill-platform-block scheduled-prefill-platform-block--notifications">
        <h3 className="scheduled-prefill-platform-block__title">
          {t(`${baseKey}.platforms.sections.notifications`)}
        </h3>
        <div className="scheduled-prefill-config-modal__settings-list">
          <ScheduledPrefillNotificationFields {...fields} />
        </div>
      </section>
    </div>
  );
}
