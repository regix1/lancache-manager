// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useCallback, useMemo, useRef, memo } from 'react';
import './SchedulesSection.css';
import { useTranslation } from 'react-i18next';
import { ChevronDown, Play, X } from 'lucide-react';
import { EnhancedDropdown, type DropdownOption } from '@components/ui/EnhancedDropdown';
import { Card } from '@components/ui/Card';
import { Button } from '@components/ui/Button';
import Badge from '@components/ui/Badge';
import HighlightGlow from '@components/ui/HighlightGlow';
import type { HighlightGlowVariant } from '@utils/highlightGlow';
import { ToggleSwitch } from '@components/ui/ToggleSwitch';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { HelpPopover, HelpNote, HelpSection } from '@components/ui/HelpPopover';
import { Tooltip } from '@components/ui/Tooltip';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { Alert } from '@components/ui/Alert';
import { LoadingState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { FailedReadButton } from '@components/ui/FailedReadButton';
import { HeldControl } from '@components/ui/HeldControl';
import type { SaveResult } from '@/types';
import ApiService, { type IncrementalViabilityCheck } from '@services/api.service';
import { useNotifications, type UnifiedNotification } from '@contexts/notifications';
import { usePicsProgress } from '@contexts/usePicsProgress';
import { useSetupStatus } from '@contexts/useSetupStatus';
import ScheduleIntervalPicker from './ScheduleIntervalPicker';
import { getNotificationStyleOptions } from './constants';
import type { CustomSchedule } from './custom-schedule/types';
import { useCountdownTimer } from '@hooks/useCountdownTimer';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { useManagerLoading } from '@hooks/useManagerLoading';
import { useMinuteClock } from '@hooks/useMinuteClock';
import { useOptimisticPending } from '@hooks/useOptimisticPending';
import { useTimeoutCallback } from '@/hooks/useTimeoutCallback';
import { useErrorHandler, useNotifySuccess } from '@/hooks/useErrorHandler';
import { TabPanel } from '@components/features/management/TabPanel';
import {
  isNotificationMode,
  isNotificationDisplayMode,
  isGameDetectionScanMode,
  readSchedules,
  type DetectionScanType,
  type NotificationMode,
  type NotificationDisplayMode,
  type GameDetectionScanMode,
  type PendingFullScan,
  type ServiceScheduleInfo
} from './types';
import { APP_EVENTS } from '@utils/constants';
import { formatCount } from '@utils/formatters';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { translateStageKeyMessage } from '@utils/stageKeyMessage';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';
import { formatLastRun } from './scheduleFormatting';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useScheduleDisplayModes } from '@hooks/useScheduleDisplayModes';
import { useSteamWebApiStatus } from '@contexts/useSteamWebApiStatus';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { useActivityStatus } from '@contexts/ActivityContext/useActivityStatus';
import StatusDot from '@components/common/StatusDot';
import { ScheduledPrefillScheduleDetail } from './scheduled-prefill/ScheduledPrefillScheduleDetail';
import type { ScheduledPrefillServiceId, StoredTiming } from './scheduled-prefill/types';
import { SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY } from './scheduled-prefill/constants';
import { ScheduleHistory } from './ScheduleHistory';

interface SchedulesSectionProps {
  isAdmin: boolean;
  onNavigateToEvictionSettings?: () => void;
  onNavigateToSteamApi?: () => void;
}

// Isolated countdown component - ticks every second without re-rendering the parent row
const CountdownDisplay = memo(function CountdownDisplay({
  nextRunUtc,
  intervalHours,
  hasCustomSchedule,
  isRunning
}: {
  nextRunUtc: string | null;
  intervalHours: number;
  hasCustomSchedule: boolean;
  isRunning: boolean;
}) {
  const { t } = useTranslation();
  const secondsRemaining = useCountdownTimer(nextRunUtc, isRunning);

  // A saved schedule runs in preference to the interval, which is left untouched beside it - so
  // the two interval sentinels only describe the schedule when there is no custom one.
  if (!hasCustomSchedule) {
    if (intervalHours === 0) {
      return (
        <span className="schedule-countdown disabled">{t('management.schedules.disabled')}</span>
      );
    }
    if (intervalHours === -1) {
      return (
        <span className="schedule-countdown disabled">
          {t('management.schedules.intervals.startupOnly')}
        </span>
      );
    }
  }
  if (isRunning) {
    return <span className="schedule-timing-value">{t('management.schedules.statusRunning')}</span>;
  }

  const h = Math.floor(secondsRemaining / 3600);
  const m = Math.floor((secondsRemaining % 3600) / 60);
  const s = secondsRemaining % 60;
  let display: string;
  if (secondsRemaining <= 0) {
    display = t('management.schedules.soon');
  } else if (h > 0) {
    // Minute precision an hour out: a dozen rows each ticking a seconds digit reads
    // as constant motion across the table. Seconds only appear inside the final hour,
    // where imminence is the information.
    display = `${h}h ${m}m`;
  } else if (m > 0) {
    display = `${m}m ${s}s`;
  } else {
    display = `${s}s`;
  }

  return <span className="schedule-countdown">{display}</span>;
});

type DepotScheduledScanMode = 'incremental' | 'hybrid' | 'full' | 'github';

// Incremental and full still travel as the boolean the route has always taken, so the modes that
// have no boolean left to travel as are the ones spelled out as strings.
const getDepotScheduledScanMode = (mode: boolean | string | undefined): DepotScheduledScanMode => {
  if (mode === 'github' || mode === 'hybrid') {
    return mode;
  }
  if (mode === false) {
    return 'full';
  }
  return 'incremental';
};

const toDepotScheduledScanModePayload = (
  mode: DepotScheduledScanMode
): boolean | 'github' | 'hybrid' => {
  if (mode === 'github' || mode === 'hybrid') {
    return mode;
  }
  return mode === 'incremental';
};

interface DepotScanModeAvailability {
  /** False until this page load has read the three facts below. */
  isKnown: boolean;
  isSetupCompleted: boolean;
  hasDepotMappings: boolean;
  isSteamWebApiAvailable: boolean;
}

/** The label shown in place of a scan mode that cannot run, plus the fuller reason under it. */
interface DepotScanModeRequirement {
  labelKey: string;
  helpKey: string;
}

// One place decides what each scan mode needs, so the dropdown and the save path can never
// disagree about which modes can run. Every term here reads a fact that survives at rest: the
// crawl closes its own Steam socket when it finishes, so a connection flag would gray both Steam
// modes out permanently.
const getDepotScanModeRequirement = (
  mode: DepotScheduledScanMode,
  availability: DepotScanModeAvailability
): DepotScanModeRequirement | null => {
  // A GitHub import needs neither Steam nor a key.
  if (mode === 'github') {
    return null;
  }
  // Each fact below arrives from its own request after mount. Until they have all landed nothing
  // counts as a missing requirement: an unread value read as an absent capability would gray both
  // Steam modes out on every page load and pop them back a moment later. This is the one place the
  // loading window is stated, so a fourth requirement cannot spell it a fourth way.
  if (!availability.isKnown) {
    return null;
  }
  // Hybrid is held to what a full scan needs, here and below, because the week it runs ends in a
  // full scan: a hybrid schedule that cannot run one is a schedule that can only ever skip its own
  // seventh day. It keeps its own label while borrowing the reason, because the closed dropdown
  // renders the selected option's label and a refused hybrid reading "Full" would name a mode the
  // user has not chosen.
  if (!availability.isSetupCompleted) {
    return {
      labelKey:
        mode === 'incremental'
          ? 'management.depotMapping.modes.incrementalSetupRequired'
          : mode === 'hybrid'
            ? 'management.depotMapping.modes.hybridSetupRequired'
            : 'management.depotMapping.modes.fullSetupRequired',
      helpKey: 'management.depotMapping.modes.setupRequiredHelp'
    };
  }
  // An incremental scan asks Steam what changed since the mappings it already holds, so with none
  // stored there is nothing to compare against and Steam answers with a required full update.
  // Hybrid is deliberately not held to this: with no full scan behind it there is nothing for its
  // seventh-day timer to measure from, so its first run is the full scan that builds the baseline.
  if (mode === 'incremental' && !availability.hasDepotMappings) {
    return {
      labelKey: 'management.depotMapping.modes.incrementalMappingsRequired',
      helpKey: 'management.depotMapping.modes.mappingsRequiredHelp'
    };
  }
  // Incremental reads the PICS changelist over the Steam client connection and never calls the
  // Steam Web API, so only a scan that enumerates every app through it needs the key.
  if ((mode === 'full' || mode === 'hybrid') && !availability.isSteamWebApiAvailable) {
    return {
      labelKey:
        mode === 'hybrid'
          ? 'management.depotMapping.modes.hybridWebApiRequired'
          : 'management.depotMapping.modes.fullWebApiRequired',
      helpKey: 'management.depotMapping.modes.fullWebApiRequiredHelp'
    };
  }
  return null;
};

interface DepotScheduleModeDropdownProps {
  mode: DepotScheduledScanMode;
  isDisabled: boolean;
  availability: DepotScanModeAvailability;
  onChange: (mode: DepotScheduledScanMode) => void;
}

const DepotScheduleModeDropdown = memo(function DepotScheduleModeDropdown({
  mode,
  isDisabled,
  availability,
  onChange
}: DepotScheduleModeDropdownProps) {
  const { t } = useTranslation();
  const buildOption = (scanMode: DepotScheduledScanMode): DropdownOption => {
    const requirement = getDepotScanModeRequirement(scanMode, availability);
    if (!requirement) {
      // Two of the four modes cannot be read off a one-word label: incremental does not say what
      // it leaves untouched, and hybrid does not say when it switches. Both notes are attached
      // without the disabled flag the refusal below carries, so both modes stay selectable.
      const note =
        scanMode === 'incremental'
          ? t('management.depotMapping.modes.incrementalNote')
          : scanMode === 'hybrid'
            ? t('management.depotMapping.modes.hybridNote')
            : undefined;
      return {
        value: scanMode,
        label: t(`management.depotMapping.modes.${scanMode}`),
        description: note
      };
    }
    // The label is the reason in short form, matching how the missing Web API key already reads;
    // the description carries the way out, which is too long for a single truncated line.
    return {
      value: scanMode,
      label: t(requirement.labelKey),
      description: t(requirement.helpKey),
      disabled: true
    };
  };
  // Hybrid sits next to incremental because it is the answer to the note incremental carries.
  const options: DropdownOption[] = [
    buildOption('incremental'),
    buildOption('hybrid'),
    buildOption('full'),
    buildOption('github')
  ];

  const handleChange = useCallback(
    (value: string) => {
      onChange(value as DepotScheduledScanMode);
    },
    [onChange]
  );

  return (
    <EnhancedDropdown
      options={options}
      value={mode}
      onChange={handleChange}
      disabled={isDisabled}
      variant="button"
      className="w-full"
    />
  );
});

interface GameDetectionModeDropdownProps {
  mode: GameDetectionScanMode;
  isDisabled: boolean;
  onChange: (mode: GameDetectionScanMode) => void;
}

const GameDetectionModeDropdown = memo(function GameDetectionModeDropdown({
  mode,
  isDisabled,
  onChange
}: GameDetectionModeDropdownProps) {
  const { t } = useTranslation();
  // Full leads because it is what an install that has never chosen runs, so the selected option on
  // first open is the top one rather than a value the user has to hunt for. Hybrid sits next to
  // incremental because it is the answer to the note incremental carries. Unlike the depot modes,
  // none of these can be unavailable: detection reads the cache directory this app already owns, so
  // there is no key or baseline to be missing and no option is ever disabled.
  const options: DropdownOption[] = [
    { value: 'full', label: t('management.schedules.services.gameDetection.modes.full') },
    {
      value: 'incremental',
      label: t('management.schedules.services.gameDetection.modes.incremental'),
      description: t('management.schedules.services.gameDetection.modes.incrementalNote')
    },
    {
      value: 'hybrid',
      label: t('management.schedules.services.gameDetection.modes.hybrid'),
      description: t('management.schedules.services.gameDetection.modes.hybridNote')
    }
  ];

  const handleChange = useCallback(
    (value: string) => {
      if (!isGameDetectionScanMode(value)) return;
      onChange(value);
    },
    [onChange]
  );

  return (
    <EnhancedDropdown
      options={options}
      value={mode}
      onChange={handleChange}
      disabled={isDisabled}
      variant="button"
      className="w-full"
    />
  );
});

/** How the last check ended: Steam's answer, or the request never reaching one. */
type EndedIncrementalCheck =
  | { phase: 'answered'; check: IncrementalViabilityCheck }
  | { phase: 'failed' };

/** Nothing is requested until the user asks, so idle is the state this starts and stays in. */
type IncrementalCheckState =
  | { phase: 'idle' }
  // Carries the answer or the "did not finish" note already on screen, if there is one. A
  // checking phase that held nothing pulled the panel out of the open accordion on every press
  // and put it back when the reply landed, which reads as the accordion closing and reopening.
  | { phase: 'checking'; previous: EndedIncrementalCheck | null }
  | EndedIncrementalCheck;

/** Which of the three things Steam can say about an incremental scan the answer amounts to. */
type IncrementalCheckOutcome = 'unreachable' | 'viable' | 'fullRequired';

const INCREMENTAL_CHECK_MESSAGE_KEYS: Record<IncrementalCheckOutcome, string> = {
  unreachable: 'management.schedules.services.depotMapping.incrementalUnreachable',
  viable: 'management.schedules.services.depotMapping.incrementalViable',
  fullRequired: 'management.schedules.services.depotMapping.incrementalFullRequired'
};

// A connection failure fills the figures with placeholders and can leave the full-scan flag set
// either way, so reachability is decided before that flag is read - the other order reports a
// timeout as "Steam wants a full update", which Steam never said. Anything that is not clearly
// viable falls to fullRequired rather than to nothing, so no answer can render an empty well.
const getIncrementalCheckOutcome = (check: IncrementalViabilityCheck): IncrementalCheckOutcome => {
  if (check.error) {
    return 'unreachable';
  }
  if (check.isViable && !check.willTriggerFullScan) {
    return 'viable';
  }
  return 'fullRequired';
};

/** Both figures are the server's own estimates, so both read as approximate once they are non-zero. */
const formatIncrementalEstimate = (value: number): string =>
  value > 0 ? `~${formatCount(value)}` : formatCount(value);

interface DepotIncrementalCheckProps {
  isDisabled: boolean;
  mode: DepotScheduledScanMode;
}

// Asking Steam what an incremental scan would do opens a real Steam connection whenever the
// server's own answer has aged past an hour, so the request hangs off this button and nothing
// else: no mount effect, no dropdown open, no render path reaches it. Inside that hour the server
// replays its cached answer, so looking a second time costs nothing.
const DepotIncrementalCheck = memo(function DepotIncrementalCheck({
  isDisabled,
  mode
}: DepotIncrementalCheckProps) {
  const { t } = useTranslation();
  const [state, setState] = useState<IncrementalCheckState>({ phase: 'idle' });

  // Which request the row is currently willing to accept an answer from. Keeping the last
  // answer visible means the dismiss button is now on screen while a request is out, so a reply
  // that lands after the panel was closed has to be dropped rather than reopening it.
  const currentRequest = useRef(0);

  // Drops a verdict about one scan mode when the row switches to another, the same job a
  // key on this component used to do. It is an effect and not a key because the mode is
  // derived from live progress data: any refresh that momentarily reports a different value
  // remounted this row inside an open accordion, and the panel losing a child and getting it
  // back reads as it closing and reopening. Guarded on the previous value so a refresh
  // carrying the same mode leaves an answer on screen. The request counter moves with the
  // mode, since a reply still on its way was asked about the mode that has just been left and
  // would otherwise land in the cleared panel as though it described the new one.
  const checkedMode = useRef(mode);
  useEffect(() => {
    if (checkedMode.current === mode) {
      return;
    }
    checkedMode.current = mode;
    currentRequest.current += 1;
    setState({ phase: 'idle' });
  }, [mode]);

  const runCheck = useCallback(async (): Promise<void> => {
    const request = currentRequest.current + 1;
    currentRequest.current = request;
    // The answer or note already on screen stays there until the new outcome replaces it, so a
    // second press never empties the panel this row sits in only to fill it again.
    setState((prev) => ({
      phase: 'checking',
      previous: prev.phase === 'answered' || prev.phase === 'failed' ? prev : null
    }));
    try {
      const check = await ApiService.checkIncrementalViability();
      if (currentRequest.current !== request) {
        return;
      }
      setState({ phase: 'answered', check });
    } catch {
      if (currentRequest.current !== request) {
        return;
      }
      // The request itself never reached an answer, which is a different thing from Steam being
      // unreachable, so it gets its own sentence rather than borrowing the Steam one.
      setState({ phase: 'failed' });
    }
  }, []);

  const handleCheck = useCallback((): void => {
    void runCheck();
  }, [runCheck]);

  // Back to idle, which is the state the row starts in, so the Check button is live again and
  // the next press fetches a fresh answer rather than replaying the one that was just closed.
  // Bumping the request counter retires any reply still on its way, which would otherwise put
  // the panel back after it was closed.
  const handleDismiss = useCallback((): void => {
    currentRequest.current += 1;
    setState({ phase: 'idle' });
  }, []);

  const isChecking = state.phase === 'checking';
  // The previous outcome counts as the one to show while a new one is on its way, so the panel
  // holds its content across a press instead of emptying and refilling.
  const shown = state.phase === 'checking' ? state.previous : state;
  const check = shown?.phase === 'answered' ? shown.check : null;
  const outcome = check ? getIncrementalCheckOutcome(check) : null;

  // The same control closes the answer and the "check did not finish" note, so it is written
  // once here. It can be pressed while a request is out, since the previous answer stays on
  // screen through a re-check - handleDismiss retires the reply rather than canceling it.
  const dismissButton = (
    <Button
      type="button"
      variant="transparent"
      size="sm"
      className="btn-icon-square btn-icon-square--sm pointer-target-44 incremental-check-dismiss"
      onClick={handleDismiss}
      aria-label={t('management.schedules.services.depotMapping.dismissIncrementalCheck')}
    >
      <X className="w-4 h-4" />
    </Button>
  );

  return (
    <>
      <div className="schedule-detail-row">
        {/* The popover, not a standing paragraph, carries what Check does and what its two
            figures actually count. It replaces the label's tooltip rather than joining it, so
            the row keeps one help affordance. */}
        <span className="schedule-detail-label schedule-detail-label-help">
          {t('management.schedules.services.depotMapping.incrementalCheckLabel')}
          <HelpPopover position="left" width={320} aria-label={t('common.help')}>
            <HelpSection
              title={t('management.schedules.services.depotMapping.incrementalHelpTitle')}
            >
              {t('management.schedules.services.depotMapping.incrementalCheckHelp')}
            </HelpSection>
            <HelpSection
              title={t('management.schedules.services.depotMapping.incrementalFiguresTitle')}
            >
              {t('management.schedules.services.depotMapping.incrementalFiguresHelp')}
            </HelpSection>
            <HelpNote type="tip">
              {t('management.schedules.services.depotMapping.incrementalGithubTip')}
            </HelpNote>
          </HelpPopover>
        </span>
        <div className="schedule-detail-control">
          {/* Full control column, like every other control in this panel, so the rows line up
              down one edge. The rest matches Run Now on the scheduled-prefill card: the label
              stays put and Button overlays the spinner on it, so a Steam call that takes
              seconds does not swap the text and resize the button under the pointer. Loading is
              not repeated in disabled - Button already blocks a second press while it spins, and
              hand-toggling disabled for an in-flight request is what flashed every control on
              this card to the grayed-out look (see the note on isDisabled below). */}
          <Button
            type="button"
            variant="subtle"
            size="sm"
            fullWidth
            onClick={handleCheck}
            disabled={isDisabled}
            loading={isChecking}
          >
            {t('management.schedules.services.depotMapping.checkIncremental')}
          </Button>
        </div>
      </div>

      {check && outcome && (
        <div className="well-surface incremental-check-result">
          <div className="incremental-check-verdict">
            <div className="incremental-check-verdict-text">
              {/* One line for a failed check: the fixed unreachable sentence when Steam could not
                  be reached, and the server's keyed reason alone for every other failure. */}
              <p className="incremental-check-line">
                {outcome === 'unreachable' &&
                check.stageKey &&
                check.stageKey !== 'errors.http.hostUnreachable'
                  ? translateStageKeyMessage(check.stageKey, check.context ?? undefined)
                  : t(INCREMENTAL_CHECK_MESSAGE_KEYS[outcome])}
              </p>
            </div>
            {dismissButton}
          </div>
          {/* No figures on the unreachable branch: the server sends placeholders there, not
              measurements. On the full-scan branch a zero gap means there is no stored baseline to
              be behind, so the figure is left out rather than shown as the digit 0. */}
          {outcome !== 'unreachable' && (outcome === 'viable' || check.changeGap > 0) && (
            <div className="incremental-check-figure">
              <span className="caps-label">
                {t('management.schedules.services.depotMapping.steamWideChanges')}
              </span>
              <span className="incremental-check-value tabular-nums">
                {formatCount(check.changeGap)}
              </span>
            </div>
          )}
          {outcome !== 'unreachable' && (
            <div className="incremental-check-figure">
              <span className="caps-label">
                {t('management.schedules.services.depotMapping.appsWorthChecking')}
              </span>
              <span className="incremental-check-value tabular-nums">
                {formatIncrementalEstimate(check.estimatedAppsToScan)}
              </span>
            </div>
          )}
        </div>
      )}

      {shown?.phase === 'failed' && (
        <div className="well-surface incremental-check-result">
          <div className="incremental-check-verdict">
            <div className="incremental-check-verdict-text">
              <p className="incremental-check-line">
                {t('management.schedules.services.depotMapping.incrementalCheckFailed')}
              </p>
            </div>
            {dismissButton}
          </div>
        </div>
      )}
    </>
  );
});

// A detection of the other scan type does the other scan's work, so this schedule's Run Now waits
// behind it instead of joining it. The scan type is the one the server says the next Run Now would
// request, with hybrid mode already resolved.
const hasScheduleScanRun = (
  runs: UnifiedNotification[],
  runNowScanType: DetectionScanType | null
): boolean =>
  runNowScanType !== null &&
  runs.some(
    (run) =>
      run.type === 'game_detection' &&
      (run.status === 'running' || run.status === 'queued') &&
      run.details?.scanType === runNowScanType
  );

interface ScheduleRowProps {
  service: ServiceScheduleInfo;
  /** Never read here: formatLastRun reads the clock itself, and a new value draws the memo row again. */
  now: number;
  isAdmin: boolean;
  onIntervalChange: (key: string, intervalHours: number) => Promise<void>;
  onCustomScheduleChange: (
    key: string,
    schedule: CustomSchedule,
    expected: StoredTiming
  ) => Promise<SaveResult<void, StoredTiming>>;
  onRunOnStartupChange: (key: string, runOnStartup: boolean) => Promise<void>;
  depotScheduledMode: DepotScheduledScanMode;
  depotScanModeAvailability: DepotScanModeAvailability;
  onDepotScanModeChange: (mode: DepotScheduledScanMode) => Promise<void>;
  onScanModeChange: (key: string, mode: GameDetectionScanMode) => Promise<void>;
  onRunNow: (key: string) => Promise<void>;
  /** True while this row's own click is covering the gap between the POST resolving and the
   * SignalR SchedulesUpdated push that flips service.isRunning - see isRunningDot below. */
  isPendingRun: boolean;
  /** Game detection only: a detection of this schedule's own scan type is running or waiting. */
  ownScanRunActive: boolean;
  justCompleted: boolean;
  completedVariant: HighlightGlowVariant;
  onNavigateToEvictionSettings?: () => void;
  onNotificationModeChange: (key: string, mode: NotificationMode) => Promise<void>;
  onNotificationDisplayModeChange: (
    key: string,
    mode: NotificationDisplayMode | 'default'
  ) => Promise<void>;
  /** `null` while the global default is not read. */
  defaultMode: NotificationDisplayMode | null;
  onNavigateToSteamApi?: () => void;
}

// One schedule = one row of the shared table. The whole row toggles a detail well
// (CollapsibleRegion) holding the secondary settings, so opening a row only ever grows
// that row - no other row or column moves.
const ScheduleRow = memo(function ScheduleRow({
  service,
  isAdmin,
  onIntervalChange,
  onCustomScheduleChange,
  onRunOnStartupChange,
  depotScheduledMode,
  depotScanModeAvailability,
  onDepotScanModeChange,
  onScanModeChange,
  onRunNow,
  isPendingRun,
  ownScanRunActive,
  justCompleted,
  completedVariant,
  onNavigateToEvictionSettings,
  onNotificationModeChange,
  onNotificationDisplayModeChange,
  defaultMode,
  onNavigateToSteamApi
}: ScheduleRowProps) {
  const { t } = useTranslation();
  const formattedNextRun = useFormattedDateTime(service.nextRunUtc);
  const [detailOpen, setDetailOpen] = useState(false);
  // Running state now flows through the unified activity registry, which holds a finished run visible
  // long enough to be seen; service.isRunning is the fallback for the brief window before the first
  // ActivityUpdated snapshot arrives.
  const activity = useActivityStatus();
  const isRunningDot = activity.isActive('schedule', service.key, 'running') || service.isRunning;

  const isDepotMapping = service.key === 'depotMapping';
  // Sent only on the schedule that has a scan mode, so its presence is the gate rather than a
  // second key comparison the server could disagree with. Never null on that schedule: an install
  // that has never chosen reads as full.
  const scanMode = service.scanMode ?? null;
  const isCacheReconciliation = service.key === 'cacheReconciliation';
  // The Xbox sign-in registers a tracked XboxMapping operation for the whole device-code wait, which
  // is what turns isRunningOrPending true below and grays out Run Now. Without this the button looks
  // broken for up to 15 minutes, so the row says which one of the two is holding it.
  const isAwaitingSignIn = service.key === 'xboxMapping' && service.awaitingSignIn === true;
  // Server truth (isRunningDot) catches a run started by the scheduler itself, another browser
  // tab, or already in progress before this page loaded; isPendingRun covers the ~1.5s gap
  // between this click's POST resolving and that flag arriving over SignalR. Run Now gates on
  // both so a duplicate click can never slip through either window. Game detection lights its dot
  // for any detection work, an eviction scan's hidden step included, but only a detection of its own
  // scan type is the run a click would repeat; any other waits behind it and stays clickable.
  const isRunningOrPending = (scanMode !== null ? ownScanRunActive : isRunningDot) || isPendingRun;
  const customSchedule = service.customSchedule ?? null;
  // Zero interval means the schedule effectively won't run; the informational cells dim
  // but the interval picker stays fully legible - it is the way back out of the state.
  // A custom schedule is what runs when one is saved, so the interval value no longer
  // says anything about whether the row is idle.
  const isDimmed = service.intervalHours === 0 && customSchedule === null;

  // Run-on-startup is hidden when the interval is "Startup only" (-1): that schedule
  // already runs at startup, so the toggle is redundant.
  const hasStartupToggle = service.intervalHours !== -1;
  const hasDetail =
    hasStartupToggle ||
    service.supportsNotifications ||
    isDepotMapping ||
    scanMode !== null ||
    (isCacheReconciliation && !!onNavigateToEvictionSettings);

  const toggleDetail = useCallback(() => {
    setDetailOpen((open) => !open);
  }, []);

  // The interval picker, action buttons and help popover live inside the clickable row;
  // their clicks must not double as a row toggle.
  const stopRowToggle = useCallback((event: React.MouseEvent) => {
    event.stopPropagation();
  }, []);

  const handleIntervalChange = useCallback(
    (hours: number) => {
      onIntervalChange(service.key, hours);
    },
    [service.key, onIntervalChange]
  );

  const handleCustomScheduleChange = useCallback(
    (schedule: CustomSchedule, expected: StoredTiming) =>
      onCustomScheduleChange(service.key, schedule, expected),
    [service.key, onCustomScheduleChange]
  );

  const handleRunNow = useCallback(() => {
    onRunNow(service.key);
  }, [service.key, onRunNow]);

  const handleRunOnStartupChange = useCallback(
    (value: string) => {
      onRunOnStartupChange(service.key, value === 'true');
    },
    [service.key, onRunOnStartupChange]
  );

  const handleDepotScanModeChange = useCallback(
    (value: DepotScheduledScanMode) => {
      onDepotScanModeChange(value);
    },
    [onDepotScanModeChange]
  );

  const handleScanModeChange = useCallback(
    (value: GameDetectionScanMode) => {
      void onScanModeChange(service.key, value);
    },
    [service.key, onScanModeChange]
  );

  // Canceling the Full Scan Required prompt hides it for the rest of the browser tab, on purpose.
  // This is the way back to it. App owns the prompt and sits far above this row, so the request
  // travels as a window event, the same route the dashboard widgets use to ask App to change tab.
  // The figures come from the schedules response, so they survive a reload that the SignalR event
  // behind the first showing does not.
  const handleShowFullScanPrompt = useCallback(() => {
    if (!service.pendingFullScan) return;
    window.dispatchEvent(
      new CustomEvent<PendingFullScan>(APP_EVENTS.SHOW_FULL_SCAN_MODAL, {
        detail: service.pendingFullScan
      })
    );
  }, [service.pendingFullScan]);

  const handleNotificationModeChange = useCallback(
    (value: string) => {
      if (!isNotificationMode(value)) return;
      void onNotificationModeChange(service.key, value);
    },
    [service.key, onNotificationModeChange]
  );

  const handleNotificationDisplayModeChange = useCallback(
    (value: string) => {
      if (value !== 'default' && !isNotificationDisplayMode(value)) return;
      void onNotificationDisplayModeChange(service.key, value);
    },
    [service.key, onNotificationDisplayModeChange]
  );

  const notificationModeOptions: DropdownOption[] = [
    {
      value: 'all',
      label: t('management.schedules.notificationMode.all'),
      description: t('management.schedules.notificationMode.allDescription')
    },
    {
      value: 'manual',
      label: t('management.schedules.notificationMode.manual'),
      description: t('management.schedules.notificationMode.manualDescription')
    },
    {
      value: 'silent',
      label: t('management.schedules.notificationMode.silent'),
      description: t('management.schedules.notificationMode.silentDescription')
    },
    {
      value: 'hidden',
      label: t('management.schedules.notificationMode.hidden'),
      description: t('management.schedules.notificationMode.hiddenDescription')
    }
  ];

  const notificationStyleOptions = getNotificationStyleOptions(t, defaultMode);

  // NOTE: do NOT include a "saving" flag here. Toggling isDisabled on and off for the
  // ~50ms an API save is in flight causes every control on the row to briefly flash to
  // disabled styling and back - that was the source of the flicker previously reported
  // on the interval dropdown and Run Now button. Optimistic updates already make the UI
  // feel instant; there's no UX benefit to disabling siblings mid-save. This gates the
  // interval picker, toggles and dropdowns below - it stays scoped to this row's own
  // pending click, not the broader isRunningOrPending, since changing this service's own
  // settings while it happens to be running doesn't conflict with the run in progress.
  const isDisabled = !isAdmin || isPendingRun;
  // Run Now additionally gates on isRunningOrPending (see above) - re-clicking it while the
  // same service is already running would trigger the identical run a second time for no
  // reason, which is the one control on this row where that distinction matters.
  const isRunNowDisabled = !isAdmin || isRunningOrPending;

  // Settings-at-a-glance under the task name; the detail well below stays the place
  // where they are edited.
  const hasSettingsFlags =
    hasStartupToggle || service.supportsNotifications || isDepotMapping || scanMode !== null;

  return (
    <HighlightGlow enabled={justCompleted} variant={completedVariant}>
      <div
        className={`schedule-item${detailOpen ? ' schedule-item--open' : ''}`}
        data-schedule-key={service.key}
      >
        {/* Whole-row click is a pointer convenience only: the row holds nested buttons and
        dropdowns, so it must not be a button itself (nested-interactive). The chevron is
        the accessible toggle - real button, aria-expanded, focus ring. */}
        <div
          className={`schedule-table-cols schedule-row${
            hasDetail ? ' schedule-row--interactive' : ''
          }${isDimmed ? ' schedule-row--dimmed' : ''}`}
          onClick={hasDetail ? toggleDetail : undefined}
        >
          <div className="schedule-cell-task">
            <StatusDot
              tone={isRunningDot ? VARIANT_BY_STATUS.running : VARIANT_BY_STATUS.stopped}
              label={
                isRunningDot
                  ? t('management.schedules.statusRunning')
                  : t('management.schedules.statusIdle')
              }
            />
            <div className="schedule-task-text">
              <span className="schedule-task-name">
                {t(`management.schedules.services.${service.key}.displayName`)}
                <span className="schedule-task-help" onClick={stopRowToggle}>
                  <HelpPopover position="left" width={320} aria-label={t('common.help')}>
                    <p className="schedule-help-description">
                      {t(`management.schedules.services.${service.key}.description`)}
                    </p>
                    <HelpNote type="success">
                      {t(`management.schedules.services.${service.key}.gain`)}
                    </HelpNote>
                    <HelpNote type="warning">
                      {t(`management.schedules.services.${service.key}.loss`)}
                    </HelpNote>
                  </HelpPopover>
                </span>
              </span>
              {/* Compact pills, same color axes as the scheduled-prefill platform
              badges: filled purple = all runs, filled blue = manual only, dotted
              outline = silent. Each tooltip pairs the value with its label. */}
              {hasSettingsFlags && (
                <span className="schedule-task-flags">
                  {hasStartupToggle && (
                    <div className="schedule-flag-slot">
                      <Badge
                        variant={service.runOnStartup ? 'success' : 'neutral'}
                        className="schedule-task-flag"
                      >
                        {service.runOnStartup
                          ? t('management.schedules.startupOn')
                          : t('management.schedules.startupOff')}
                      </Badge>
                    </div>
                  )}
                  {service.supportsNotifications && (
                    <>
                      <Tooltip
                        content={`${t('management.schedules.notificationsLabel')}: ${t(`management.schedules.notificationMode.${service.notificationMode}`)}`}
                        className="schedule-flag-slot"
                      >
                        <Badge
                          variant={
                            service.notificationMode === 'hidden'
                              ? 'neutral'
                              : service.notificationMode === 'silent'
                                ? 'waiting-outline'
                                : service.notificationMode === 'manual'
                                  ? 'info'
                                  : 'waiting'
                          }
                          className="schedule-task-flag"
                        >
                          {t(`management.schedules.notificationMode.${service.notificationMode}`)}
                        </Badge>
                      </Tooltip>
                      <Tooltip
                        content={`${t('management.schedules.notificationStyleLabel')}: ${t(`management.schedules.notificationStyle.${service.notificationDisplayMode}`)}`}
                        className="schedule-flag-slot"
                      >
                        <Badge variant="neutral" className="schedule-task-flag">
                          {t(
                            `management.schedules.notificationStyle.${service.notificationDisplayMode}`
                          )}
                        </Badge>
                      </Tooltip>
                    </>
                  )}
                  {isDepotMapping && (
                    <Tooltip
                      content={`${t('management.schedules.services.depotMapping.scanModeLabel')}: ${t(`management.depotMapping.modes.${depotScheduledMode}`)}`}
                      className="schedule-flag-slot"
                    >
                      <Badge variant="neutral" className="schedule-task-flag">
                        {t(`management.depotMapping.modes.${depotScheduledMode}`)}
                      </Badge>
                    </Tooltip>
                  )}
                  {scanMode !== null && (
                    <Tooltip
                      content={`${t('management.schedules.services.gameDetection.scanModeLabel')}: ${t(`management.schedules.services.gameDetection.modes.${scanMode}`)}`}
                      className="schedule-flag-slot"
                    >
                      <Badge variant="neutral" className="schedule-task-flag">
                        {t(`management.schedules.services.gameDetection.modes.${scanMode}`)}
                      </Badge>
                    </Tooltip>
                  )}
                </span>
              )}
            </div>
          </div>

          <div className="schedule-cell schedule-cell-last">
            <span className="caps-label schedule-cell-label">
              {t('management.schedules.lastRun')}
            </span>
            <span className="schedule-timing-value">{formatLastRun(service.lastRunUtc, t)}</span>
          </div>

          <div className="schedule-cell schedule-cell-next">
            <span className="caps-label schedule-cell-label">
              {t('management.schedules.nextRun')}
            </span>
            {/* The absolute date lives in the tooltip rather than a second line under
            every countdown - the relative time is the readout, the exact timestamp is
            the detail. */}
            {/* A custom schedule computes its own next run and leaves the interval untouched,
            so gating the tooltip on a positive interval alone would drop it for exactly the
            rows that most need an exact timestamp. */}
            {service.nextRunUtc &&
            (service.intervalHours > 0 || customSchedule !== null) &&
            !service.isRunning ? (
              <Tooltip
                content={`${t('management.schedules.nextRun')}: ${formattedNextRun}`}
                className="schedule-countdown-slot"
              >
                <CountdownDisplay
                  nextRunUtc={service.nextRunUtc}
                  intervalHours={service.intervalHours}
                  hasCustomSchedule={customSchedule !== null}
                  isRunning={service.isRunning}
                />
              </Tooltip>
            ) : (
              <CountdownDisplay
                nextRunUtc={service.nextRunUtc}
                intervalHours={service.intervalHours}
                hasCustomSchedule={customSchedule !== null}
                isRunning={service.isRunning}
              />
            )}
          </div>

          <div className="schedule-cell schedule-cell-interval" onClick={stopRowToggle}>
            <span className="caps-label schedule-cell-label">
              {t('management.schedules.runEvery')}
            </span>
            <ScheduleIntervalPicker
              intervalHours={service.intervalHours}
              isDisabled={isDisabled}
              onChange={handleIntervalChange}
              customSchedule={customSchedule}
              onCustomScheduleChange={handleCustomScheduleChange}
              variant="ghost"
            />
          </div>

          <div className="schedule-cell-actions" onClick={stopRowToggle}>
            {/* Sign-in first: a waiting sign-in also reads as running, and "already running" would
            send the user looking for a catalog refresh that is not happening. */}
            <Tooltip
              content={
                isAwaitingSignIn
                  ? t('management.schedules.services.xboxMapping.signInWaitingHelp')
                  : isRunningOrPending
                    ? t('management.schedules.runNowAlreadyRunning', {
                        service: t(`management.schedules.services.${service.key}.displayName`)
                      })
                    : t('management.schedules.runNow')
              }
              className="schedule-action-slot"
            >
              <Button
                type="button"
                variant="transparent"
                size="md"
                className="btn-icon-square pointer-target-44 schedule-run-now"
                onClick={handleRunNow}
                disabled={isRunNowDisabled || isDimmed}
                aria-label={t('management.schedules.runNow')}
              >
                {/* The dot and label already say a run is going; the spinner is for this
                    browser's own click until the server confirms it. */}
                {isPendingRun ? (
                  <LoadingSpinner size="xs" inline />
                ) : (
                  <>
                    {/* Desktop shows the glyph, phones swap it for the label (CSS):
                    icon-only reads fine in a table's action rail but as decoration
                    on a stretched tile button. */}
                    <Play className="w-4 h-4 schedule-run-icon" />
                    <span className="schedule-run-label">{t('management.schedules.runNow')}</span>
                  </>
                )}
              </Button>
            </Tooltip>
            {hasDetail && (
              <Button
                type="button"
                variant="accordion"
                size="md"
                open={detailOpen}
                className="btn-icon-square pointer-target-44"
                onClick={(e) => {
                  e.stopPropagation();
                  toggleDetail();
                }}
                aria-expanded={detailOpen}
                aria-label={
                  detailOpen
                    ? t('management.schedules.hideDetails')
                    : t('management.schedules.showDetails')
                }
              >
                <ChevronDown
                  className={`w-4 h-4 transition duration-200 ease-out${
                    detailOpen ? ' rotate-180 text-themed-accent' : ' rotate-0 text-themed-muted'
                  }`}
                />
              </Button>
            )}
          </div>
        </div>

        {hasDetail && (
          <CollapsibleRegion open={detailOpen} contentClassName="schedule-row-detail">
            {/* One-line summary anchors the expanded view now that the row itself no
            longer carries the description; the full copy stays in the (?) popover. */}
            <p className="schedule-detail-summary">
              {t(`management.schedules.services.${service.key}.summary`)}
            </p>

            {/* First of the settings: it answers whether this task runs at all outside its
            interval, which is read before any question about how a run behaves. */}
            {hasStartupToggle && (
              <div className="schedule-detail-row">
                <span className="schedule-detail-label">
                  {t('management.schedules.runOnStartup')}
                </span>
                <div className="schedule-detail-control">
                  <ToggleSwitch
                    options={[
                      {
                        value: 'false',
                        label: t('management.schedules.toggleOff'),
                        activeColor: 'default'
                      },
                      {
                        value: 'true',
                        label: t('management.schedules.toggleOn'),
                        activeColor: 'success'
                      }
                    ]}
                    value={service.runOnStartup ? 'true' : 'false'}
                    onChange={handleRunOnStartupChange}
                    disabled={
                      isDisabled ||
                      service.notificationMode === 'silent' ||
                      service.notificationMode === 'hidden'
                    }
                    title={t('management.schedules.runOnStartupTooltip')}
                    size="sm"
                  />
                </div>
              </div>
            )}

            {isDepotMapping && (
              <div className="schedule-detail-row">
                <Tooltip
                  content={t('management.schedules.services.depotMapping.scanModeHelp')}
                  position="bottom"
                  className="inline-flex flex-shrink-0"
                >
                  <span className="schedule-detail-label">
                    {t('management.schedules.services.depotMapping.scanModeLabel')}
                  </span>
                </Tooltip>
                <div className="schedule-detail-control">
                  <DepotScheduleModeDropdown
                    mode={depotScheduledMode}
                    isDisabled={isDisabled}
                    availability={depotScanModeAvailability}
                    onChange={handleDepotScanModeChange}
                  />
                </div>
                {onNavigateToSteamApi && (
                  <Button variant="subtle" size="sm" onClick={onNavigateToSteamApi}>
                    {t('management.schedules.services.depotMapping.configureSteamApi')}
                  </Button>
                )}
              </div>
            )}

            {/* Same row, label and control the depot mapping card uses for its scan mode, and the
            same position: directly under Run on startup, because both answer how a run behaves
            rather than whether one happens. */}
            {scanMode !== null && (
              <div className="schedule-detail-row">
                <Tooltip
                  content={t('management.schedules.services.gameDetection.scanModeHelp')}
                  position="bottom"
                  className="inline-flex flex-shrink-0"
                >
                  <span className="schedule-detail-label">
                    {t('management.schedules.services.gameDetection.scanModeLabel')}
                  </span>
                </Tooltip>
                <div className="schedule-detail-control">
                  <GameDetectionModeDropdown
                    mode={scanMode}
                    isDisabled={isDisabled}
                    onChange={handleScanModeChange}
                  />
                </div>
              </div>
            )}

            {/* Sits under the mode control because it answers the question that control asks:
            what an incremental run would actually do this time. It is information on request,
            not a gate - the mode dropdown decides what can run from facts that cost nothing.
            The mode is a prop, never a key: it is derived from live progress data, so keying on
            it let an unrelated refresh remount this row inside the open accordion. Dropping a
            stale verdict is handled inside the component instead. */}
            {isDepotMapping && (
              <DepotIncrementalCheck isDisabled={isDisabled} mode={depotScheduledMode} />
            )}

            {/* Only while the server still reports a skipped scan, so the row goes back to its
            usual shape the moment a full scan or a GitHub download clears the condition. */}
            {isDepotMapping && service.pendingFullScan && (
              <div className="schedule-detail-row">
                <Tooltip
                  content={t('management.schedules.services.depotMapping.fullScanRequiredHelp')}
                  position="bottom"
                  className="inline-flex flex-shrink-0"
                >
                  <span className="schedule-detail-label">
                    {t('management.schedules.services.depotMapping.fullScanRequiredLabel')}
                  </span>
                </Tooltip>
                <div className="schedule-detail-control">
                  <Button variant="subtle" size="sm" fullWidth onClick={handleShowFullScanPrompt}>
                    {t('management.schedules.services.depotMapping.showFullScanPrompt')}
                  </Button>
                </div>
              </div>
            )}

            {/* Only while the sign-in is still waiting, so the row goes back to its usual shape as
            soon as the code is approved, canceled or expires. Nothing to click: the approval
            happens on Microsoft's page, so this row carries the sentence itself instead of the
            label-plus-control pair the settings rows use. */}
            {isAwaitingSignIn && (
              <div className="schedule-detail-row">
                <span className="schedule-detail-label">
                  {t('management.schedules.services.xboxMapping.signInWaitingLabel')}
                </span>
                <p className="schedule-detail-summary">
                  {t('management.schedules.services.xboxMapping.signInWaitingHelp')}
                </p>
              </div>
            )}

            {service.supportsNotifications && (
              <div className="schedule-detail-row">
                <Tooltip
                  content={t('management.schedules.notificationsHelp')}
                  position="bottom"
                  className="inline-flex flex-shrink-0"
                >
                  <span className="schedule-detail-label">
                    {t('management.schedules.notificationsLabel')}
                  </span>
                </Tooltip>
                <div className="schedule-detail-control">
                  <EnhancedDropdown
                    options={notificationModeOptions}
                    value={service.notificationMode}
                    onChange={handleNotificationModeChange}
                    disabled={isDisabled}
                    variant="button"
                    className="w-full"
                  />
                </div>
              </div>
            )}

            {service.supportsNotifications && (
              <div className="schedule-detail-row">
                <Tooltip
                  content={t('management.schedules.notificationStyleHelp')}
                  position="bottom"
                  className="inline-flex flex-shrink-0"
                >
                  <span className="schedule-detail-label">
                    {t('management.schedules.notificationStyleLabel')}
                  </span>
                </Tooltip>
                <div className="schedule-detail-control">
                  <EnhancedDropdown
                    options={notificationStyleOptions}
                    value={
                      service.notificationDisplayModeOverridden
                        ? service.notificationDisplayMode
                        : 'default'
                    }
                    onChange={handleNotificationDisplayModeChange}
                    disabled={isDisabled}
                    variant="button"
                    className="w-full"
                  />
                </div>
              </div>
            )}

            {/* Reverse of the management-side "View Schedule" button: jumps to the Eviction
            Detection and Removal card in the Storage section and glows it into view. */}
            {isCacheReconciliation && onNavigateToEvictionSettings && (
              <div className="schedule-detail-nav">
                <Button variant="subtle" size="sm" onClick={onNavigateToEvictionSettings}>
                  {t('management.schedules.services.cacheReconciliation.viewManagement')}
                </Button>
              </div>
            )}
          </CollapsibleRegion>
        )}
      </div>
    </HighlightGlow>
  );
});

interface ScheduledPrefillCardProps {
  service: ServiceScheduleInfo;
  isAdmin: boolean;
  onRunNow: (key: string) => Promise<void>;
  onRunService: (
    platform: ScheduledPrefillServiceId,
    scheduleId: string,
    scheduleName: string
  ) => Promise<void>;
  isRunServicePending: (platform: ScheduledPrefillServiceId, scheduleId: string) => boolean;
  isPendingRun: boolean;
  justCompleted: boolean;
  completedVariant: HighlightGlowVariant;
}

// Scheduled prefill keeps its own full-width card: it carries five independent service
// schedules and container states in ScheduledPrefillScheduleDetail, which doesn't fit a
// single table row.
const ScheduledPrefillCard = memo(function ScheduledPrefillCard({
  service,
  isAdmin,
  onRunNow,
  onRunService,
  isRunServicePending,
  isPendingRun,
  justCompleted,
  completedVariant
}: ScheduledPrefillCardProps) {
  const { t } = useTranslation();
  // Running state flows through the unified activity registry, which holds a finished run visible long
  // enough to be seen; service.isRunning is the pre-seed fallback.
  const activity = useActivityStatus();
  const isRunningDot = activity.isActive('schedule', service.key, 'running') || service.isRunning;
  // Server truth (isRunningDot) catches a run started by the scheduler itself, another browser
  // tab, or already in progress before this page loaded; isPendingRun covers the ~1.5s gap
  // before that flag arrives over SignalR.
  const isRunningOrPending = isRunningDot || isPendingRun;
  // The HasAnyEnabledService gate reports "no services enabled" as interval 0. The dim
  // only wraps the header, not the detail, so its Configure button and warning text (the
  // way out of the disabled state) stay at full opacity - opacity on an ancestor cannot
  // be undone by a descendant's own opacity.
  const isDimmed = service.intervalHours === 0;
  // Scoped to this card's own pending click, same as the table rows - Configure and the
  // per-service interval pickers don't need to block on a genuine run in progress.
  const isDisabled = !isAdmin || isPendingRun;
  const isRunNowDisabled = !isAdmin || isRunningOrPending;

  const handleRunNow = useCallback(() => {
    onRunNow(service.key);
  }, [service.key, onRunNow]);

  const handleRunService = useCallback(
    (platform: ScheduledPrefillServiceId, scheduleId: string, scheduleName: string) => {
      void onRunService(platform, scheduleId, scheduleName);
    },
    [onRunService]
  );

  return (
    <HighlightGlow enabled={justCompleted} variant={completedVariant}>
      <Card className="schedule-card">
        <div className={`schedule-card-body${isDimmed ? ' schedule-card-disabled' : ''}`}>
          <div className="schedule-card-header">
            <div className="schedule-card-title-group">
              <h3 className="schedule-card-name">
                {t(`management.schedules.services.${service.key}.displayName`)}
                <HelpPopover position="left" width={320} aria-label={t('common.help')}>
                  <p className="schedule-help-description">
                    {t(`management.schedules.services.${service.key}.description`)}
                  </p>
                  <HelpNote type="success">
                    {t(`management.schedules.services.${service.key}.gain`)}
                  </HelpNote>
                  <HelpNote type="warning">
                    {t(`management.schedules.services.${service.key}.loss`)}
                  </HelpNote>
                </HelpPopover>
              </h3>
              {/* Short summary on the card, like the table rows above - the full
              description lives only in the (?) popover so it isn't shown twice. */}
              <p className="schedule-card-description">
                {t(`management.schedules.services.${service.key}.summary`)}
              </p>
            </div>
          </div>

          {/* No notification style control here. Scheduled prefill runs five platforms under one
              key and each picks its own style in the Configure modal, beside that platform's
              notification mode. A card-level control would set a value no platform reads. */}
        </div>

        <ScheduledPrefillScheduleDetail
          disabled={isDisabled}
          dimmed={isDimmed}
          onRunNow={handleRunNow}
          runNowLoading={isPendingRun}
          runNowDisabled={isRunNowDisabled || isDimmed}
          isRunning={isRunningDot}
          onRunService={handleRunService}
          isRunServicePending={isRunServicePending}
          /* Permission only. Whether a given row may start is per SERVICE, and each row applies its
             own server-sent running flag: the services run concurrently, so gating every row on the
             schedule-wide flag meant one download blocked starting any of the others by hand. Server
             truth on both counts, because a service whose notifications are silent emits events the
             browser drops, and an event-derived running state would leave its row enabled mid-run. */
          runServiceDisabled={!isAdmin}
        />
      </Card>
    </HighlightGlow>
  );
});

const SchedulesSection: React.FC<SchedulesSectionProps> = ({
  isAdmin,
  onNavigateToEvictionSettings,
  onNavigateToSteamApi
}) => {
  const { t } = useTranslation();
  const {
    defaultMode,
    defaultModeRead,
    defaultModeError,
    retry: retryDefaultMode
  } = useScheduleDisplayModes();
  const { mockMode } = useMockMode();
  const now = useMinuteClock();
  const [schedules, setSchedules] = useState<ServiceScheduleInfo[]>([]);
  const { isLoading, setLoading, markLoaded } = useManagerLoading(true);
  const [error, setError] = useState<string | null>(null);
  // Per-key optimistic pending, not a single shared flag: covers the ~1.5s gap between a Run
  // Now POST resolving and the SignalR SchedulesUpdated push that confirms it server-side, for
  // however many of the 12 rows get clicked, not just the most recent one.
  const { isPending, markStarting, clearPending } = useOptimisticPending<string>();
  const [resetting, setResetting] = useState(false);
  const [runningAll, setRunningAll] = useState(false);
  // Both header buttons fan out across every schedule and neither can be undone, so each asks
  // first rather than acting on the click.
  const [runAllConfirmOpen, setRunAllConfirmOpen] = useState(false);
  const [resetConfirmOpen, setResetConfirmOpen] = useState(false);
  const [runAllError, setRunAllError] = useState<ChangeFailure | null>(null);
  const [resetError, setResetError] = useState<ChangeFailure | null>(null);
  // Map of schedule key -> glow variant. `navigate` is the default (2-pulse attention
  // grab) used by Run Now and external View Schedule navigation. `subtle` is used by
  // Reset to Defaults where every row flashes at once and needs to feel like an
  // acknowledgment rather than an attention-grab.
  const [completedKeys, setCompletedKeys] = useState<Record<string, HighlightGlowVariant>>({});
  const { on, off, isConnected } = useSignalR();
  const { addNotification, runs } = useNotifications();
  const { notifySuccess } = useNotifySuccess();
  const { notifyError } = useErrorHandler();
  const scheduleFlashClear = useTimeoutCallback(1400);
  const {
    progress: picsProgress,
    isProgressKnown,
    refreshProgress,
    updateProgress
  } = usePicsProgress();
  const { status: webApiStatus } = useSteamWebApiStatus();
  const { setupStatus, isSetupStatusKnown } = useSetupStatus();
  const depotScheduledMode = getDepotScheduledScanMode(picsProgress?.crawlIncrementalMode);
  // The progress blob is restored from sessionStorage on a reload, so a non-null picsProgress is
  // not evidence that this page load has an answer - it can predate the API key being added or the
  // mappings being wiped. isProgressKnown turns true only after a good server answer arrives.
  // isSetupStatusKnown, not `setupStatus !== null`: a failed status call falls back to a
  // placeholder that reads as an incomplete setup, so testing for null answered "setup is not
  // finished" whenever the route had simply failed once, and both Steam modes went to
  // "(setup required)" on a fully configured install.
  const isDepotScanModeKnown = isProgressKnown && picsProgress !== null && isSetupStatusKnown;
  const isSetupCompleted = setupStatus?.isCompleted === true;
  // A full scan empties the mapping table at the start and refills it as it goes, so a count read
  // while a crawl is running says nothing about whether a baseline exists. Only the count at rest
  // answers that.
  const hasDepotMappings =
    picsProgress !== null && (picsProgress.isProcessing || picsProgress.depotMappingsFound > 0);
  // Both terms are the server's own cached answer arriving by two routes, so the dropdown judges a
  // full scan on the fact the save route judges it on. Either one settles it: the status route
  // stops answering entirely once it takes a 401, and the progress route carries the same fact. A
  // stored key is deliberately not a third term - a key Steam has rejected is still stored, so
  // reading it as availability offered a full scan that the save route then refused.
  const isSteamWebApiAvailable =
    picsProgress?.isWebApiAvailable === true || webApiStatus?.isFullyOperational === true;
  // Each term is reduced to the boolean it contributes before the object is built. picsProgress is
  // replaced on every PICS push during a crawl, and depending on the object itself gave the rows a
  // new prop identity at the push rate, re-rendering all twelve of them for a counter that changes
  // no answer here.
  const depotScanModeAvailability = useMemo<DepotScanModeAvailability>(
    () => ({
      isKnown: isDepotScanModeKnown,
      isSetupCompleted,
      hasDepotMappings,
      isSteamWebApiAvailable
    }),
    [isDepotScanModeKnown, isSetupCompleted, hasDepotMappings, isSteamWebApiAvailable]
  );

  // Keep a ref in sync with schedules so callbacks can read the latest value without
  // needing `schedules` in their useCallback deps - that would cause every callback to
  // re-create on every optimistic update and propagate new references through memoized
  // children, defeating memo and causing visible dropdown flicker on unrelated toggles.
  const schedulesRef = useRef(schedules);
  useEffect(() => {
    schedulesRef.current = schedules;
  }, [schedules]);

  // Bumped on every SignalR SchedulesUpdated, and by a row change before it is drawn and again when
  // its save answers. fetchSchedules captures this before its request and discards the response if
  // it moved while the GET was in flight, so a full-list GET snapshot (mount, reconnect, post Run
  // All/Reset) can never roll back a fresher live update - e.g. a run START/END dot change delivered
  // during the fetch - or a change the server had not stored yet when it answered.
  const signalrGenerationRef = useRef(0);
  const dropScheduleReads = useCallback(() => {
    signalrGenerationRef.current += 1;
  }, []);
  // Only one GET is ever in flight. A second caller (e.g. the reconnect effect firing right after the
  // mount effect) can't race it - it records a trailing refresh instead, which runs once when the
  // current fetch settles. So two GETs never resolve stale-last, a failing fetch never discards a
  // concurrent successful one, and a reconnect recovery is never dropped. It holds the running
  // fetch, so a second caller, a Retry among them, waits for the pass it joined.
  const isFetchingRef = useRef<Promise<void> | null>(null);
  const pendingRefetchRef = useRef(false);

  const crawlIncrementalModeRef = useRef(picsProgress?.crawlIncrementalMode);
  useEffect(() => {
    crawlIncrementalModeRef.current = picsProgress?.crawlIncrementalMode;
  }, [picsProgress?.crawlIncrementalMode]);

  const fetchSchedules = useCallback(async () => {
    // Mock mode has no scheduler behind it. Anything loaded before the toggle was switched on is
    // a real machine's schedules and next run times, so the list is emptied rather than left.
    if (mockMode) {
      setSchedules([]);
      return;
    }
    if (isFetchingRef.current) {
      // A refresh was requested while one is already in flight (e.g. a reconnect during the mount
      // GET). Record it so exactly one more fetch runs when the current one settles.
      pendingRefetchRef.current = true;
      return isFetchingRef.current;
    }
    isFetchingRef.current = (async () => {
      try {
        do {
          pendingRefetchRef.current = false;
          const generationAtRequest = signalrGenerationRef.current;
          try {
            const data = await ApiService.getSchedules();
            // A SignalR SchedulesUpdated arrived while this GET was in flight - it is fresher than this
            // snapshot, so drop the GET result rather than roll back the live state.
            if (signalrGenerationRef.current === generationAtRequest) {
              setSchedules(readSchedules(data));
              setError(null);
            }
          } catch (err) {
            // A push that landed during this GET already replaced the list with fresher data and
            // cleared the error, so only a failure with no push in between is reported. The render
            // keeps any rows already on screen under the error box.
            if (signalrGenerationRef.current === generationAtRequest) {
              setError(getErrorMessage(err));
            }
          }
          // If another refresh was requested mid-fetch, run one more pass rather than dropping it.
        } while (pendingRefetchRef.current);
      } finally {
        isFetchingRef.current = null;
      }
    })();
    return isFetchingRef.current;
  }, [mockMode]);

  // Initial load
  useEffect(() => {
    setLoading(true);
    fetchSchedules().finally(() => markLoaded());
  }, [fetchSchedules, setLoading, markLoaded]);

  // Subscribe to real-time schedule updates via SignalR
  useEffect(() => {
    const handleSchedulesUpdated = (data: ServiceScheduleInfo[]) => {
      signalrGenerationRef.current += 1;
      // This push is the server truth the optimistic Run Now flag was waiting for, so retire the flag
      // here rather than letting the hook's safety timeout do it. A row is settled once the server
      // reports it running, or once its last-run stamp moves - a run short enough to finish between
      // two pushes never reports isRunning at all, and without that second test its button would keep
      // spinning for seconds after the work was done.
      const previous = schedulesRef.current;
      data.forEach((service) => {
        const before = previous.find((entry) => entry.key === service.key);
        if (
          service.isRunning ||
          (before !== undefined && before.lastRunUtc !== service.lastRunUtc)
        ) {
          clearPending(service.key);
        }
      });
      setSchedules(readSchedules(data));
      setError(null);
    };
    on('SchedulesUpdated', handleSchedulesUpdated);
    return () => off('SchedulesUpdated', handleSchedulesUpdated);
  }, [on, off, clearPending]);

  // Refetch when SignalR reconnects to recover any missed updates
  useReconnectRefetch(isConnected, fetchSchedules);

  const handleIntervalChange = useCallback(
    async (key: string, intervalHours: number) => {
      const displayName = t(`management.schedules.services.${key}.displayName`);
      try {
        const current = schedulesRef.current.find((s) => s.key === key);

        // Any of these requests can fail or lose its answer, so what makes the service run now is
        // replaced only after its replacement is stored.
        // If the user selects "Startup only" (-1), force runOnStartup=true on the backend.
        // Otherwise the service would never run at all: interval=-1 means "no scheduled
        // runs" in the base class loop, so the ONLY way work can happen is via the
        // startup pass - which requires runOnStartup=true.
        if (intervalHours === -1 && current && !current.runOnStartup) {
          await ApiService.setScheduleRunOnStartup(key, true);
        }

        await ApiService.updateSchedule(key, intervalHours);

        // A saved schedule runs in preference to the interval, so it is cleared last: until then the
        // service keeps running by it.
        if (current?.customSchedule) {
          await ApiService.setScheduleCustomSchedule(key, null);
        }

        await fetchSchedules();
      } catch (err) {
        if (isUnansweredError(err)) {
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t('management.schedules.runEvery'),
              target: displayName
            }),
            t('common.errors.changeNoAnswer')
          );
        } else {
          notifyError(t('management.schedules.intervalFailed', { service: displayName }), err);
        }
        // Part of the change may already be stored on the server, so the row is read back.
        void fetchSchedules();
      }
    },
    [fetchSchedules, notifyError, t]
  );

  const handleCustomScheduleChange = useCallback(
    async (
      key: string,
      schedule: CustomSchedule,
      expected?: StoredTiming
    ): Promise<SaveResult<void, StoredTiming>> => {
      // Optimistic so the trigger reads as the custom schedule immediately
      dropScheduleReads();
      setSchedules((prev) =>
        prev.map((s) => (s.key === key ? { ...s, customSchedule: schedule } : s))
      );
      try {
        const result = await ApiService.setScheduleCustomSchedule(key, schedule, expected);
        if (result.status === 'stale') {
          dropScheduleReads();
          setSchedules((prev) =>
            prev.map((s) =>
              s.key === key
                ? {
                    ...s,
                    intervalHours: result.current.intervalHours,
                    customSchedule: result.current.customSchedule ?? null
                  }
                : s
            )
          );
          void fetchSchedules();
          return result;
        }
        dropScheduleReads();
        void fetchSchedules();
        return { status: 'saved', saved: undefined };
      } catch (err) {
        dropScheduleReads();
        // Revert optimistic update by refetching authoritative state
        void fetchSchedules();
        throw err;
      }
    },
    [dropScheduleReads, fetchSchedules]
  );

  const handleRunOnStartupChange = useCallback(
    async (key: string, runOnStartup: boolean) => {
      const displayName = t(`management.schedules.services.${key}.displayName`);
      // Optimistic update so the checkbox state flips immediately even before the server responds
      dropScheduleReads();
      setSchedules((prev) => prev.map((s) => (s.key === key ? { ...s, runOnStartup } : s)));
      try {
        await ApiService.setScheduleRunOnStartup(key, runOnStartup);
        dropScheduleReads();
        await fetchSchedules();
      } catch (err) {
        if (isUnansweredError(err)) {
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t('management.schedules.runOnStartup'),
              target: displayName
            }),
            t('common.errors.changeNoAnswer')
          );
        } else {
          notifyError(t('management.schedules.runOnStartupFailed', { service: displayName }), err);
        }
        dropScheduleReads();
        // Revert optimistic update by refetching authoritative state
        void fetchSchedules();
      }
    },
    [dropScheduleReads, fetchSchedules, notifyError, t]
  );

  const handleNotificationModeChange = useCallback(
    async (key: string, mode: NotificationMode) => {
      const displayName = t(`management.schedules.services.${key}.displayName`);
      // Optimistic update so the dropdown flips immediately even before the server responds
      dropScheduleReads();
      setSchedules((prev) =>
        prev.map((s) => (s.key === key ? { ...s, notificationMode: mode } : s))
      );
      try {
        await ApiService.setScheduleNotificationMode(key, mode);
        dropScheduleReads();
        await fetchSchedules();
      } catch (err) {
        if (isUnansweredError(err)) {
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t('management.schedules.notificationsLabel'),
              target: displayName
            }),
            t('common.errors.changeNoAnswer')
          );
        } else {
          notifyError(
            t('management.schedules.notificationModeFailed', { service: displayName }),
            err
          );
        }
        dropScheduleReads();
        // Revert optimistic update by refetching authoritative state
        void fetchSchedules();
      }
    },
    [dropScheduleReads, fetchSchedules, notifyError, t]
  );

  const handleNotificationDisplayModeChange = useCallback(
    async (key: string, mode: NotificationDisplayMode | 'default') => {
      const displayName = t(`management.schedules.services.${key}.displayName`);
      // Optimistic update so the dropdown flips immediately even before the server responds
      dropScheduleReads();
      setSchedules((prev) =>
        prev.map((s) =>
          s.key === key
            ? {
                ...s,
                notificationDisplayMode: mode === 'default' ? defaultMode : mode,
                notificationDisplayModeOverridden: mode !== 'default'
              }
            : s
        )
      );
      try {
        if (mode === 'default') {
          await ApiService.clearScheduleNotificationDisplayMode(key);
        } else {
          await ApiService.setScheduleNotificationDisplayMode(key, mode);
        }
        dropScheduleReads();
        await fetchSchedules();
      } catch (err) {
        if (isUnansweredError(err)) {
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t('management.schedules.notificationStyleLabel'),
              target: displayName
            }),
            t('common.errors.changeNoAnswer')
          );
        } else {
          notifyError(
            t('management.schedules.notificationStyleFailed', { service: displayName }),
            err
          );
        }
        dropScheduleReads();
        // Revert optimistic update by refetching authoritative state
        void fetchSchedules();
      }
    },
    [defaultMode, dropScheduleReads, fetchSchedules, notifyError, t]
  );

  const handleDefaultNotificationDisplayModeChange = useCallback(
    async (value: string) => {
      if (!isNotificationDisplayMode(value)) return;
      try {
        await ApiService.setGlobalNotificationDisplayMode(value);
        await fetchSchedules();
      } catch (err) {
        if (isUnansweredError(err))
          notifyError(
            t('management.schedules.defaultNotificationStyle'),
            t('common.errors.changeNoAnswer')
          );
        else notifyError(t('management.schedules.defaultNotificationStyleFailed'), err);
      }
    },
    [fetchSchedules, notifyError, t]
  );

  const handleScanModeChange = useCallback(
    async (key: string, mode: GameDetectionScanMode) => {
      const displayName = t(`management.schedules.services.${key}.displayName`);
      // Optimistic update so the dropdown flips immediately even before the server responds
      dropScheduleReads();
      setSchedules((prev) => prev.map((s) => (s.key === key ? { ...s, scanMode: mode } : s)));
      try {
        await ApiService.setScheduleScanMode(key, mode);
        dropScheduleReads();
        await fetchSchedules();
      } catch (err) {
        if (isUnansweredError(err)) {
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t('management.schedules.services.gameDetection.scanModeLabel'),
              target: displayName
            }),
            t('common.errors.changeNoAnswer')
          );
        } else {
          notifyError(
            t('management.schedules.services.gameDetection.scanModeFailed', {
              service: displayName
            }),
            err
          );
        }
        dropScheduleReads();
        // Revert optimistic update by refetching authoritative state
        void fetchSchedules();
      }
    },
    [dropScheduleReads, fetchSchedules, notifyError, t]
  );

  const handleDepotScanModeChange = useCallback(
    async (mode: DepotScheduledScanMode) => {
      // The mode route accepts any well-formed value without checking whether that mode can run,
      // so this is the only thing standing between a stale or programmatic call and a scheduled
      // scan that can only ever skip itself. A click that lands on a stale render has to say why
      // nothing happened, or the control reads as broken.
      const requirement = getDepotScanModeRequirement(mode, depotScanModeAvailability);
      if (requirement) {
        addNotification({
          type: 'generic',
          status: 'failed',
          message: t(requirement.helpKey),
          details: { notificationType: 'error' }
        });
        return;
      }

      const previousMode = crawlIncrementalModeRef.current ?? true;

      updateProgress((prev) =>
        prev
          ? {
              ...prev,
              crawlIncrementalMode: toDepotScheduledScanModePayload(mode)
            }
          : prev
      );

      try {
        await ApiService.setDepotScheduledScanMode(mode);
        await refreshProgress();
      } catch (error: unknown) {
        updateProgress((prev) =>
          prev
            ? {
                ...prev,
                crawlIncrementalMode: previousMode
              }
            : prev
        );
        if (isUnansweredError(error)) {
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t('management.schedules.services.depotMapping.scanModeLabel'),
              target: t('management.schedules.services.depotMapping.displayName')
            }),
            t('common.errors.changeNoAnswer')
          );
        } else {
          const scanModeFailed = t('management.schedules.services.depotMapping.scanModeFailed', {
            service: t('management.schedules.services.depotMapping.displayName')
          });
          notifyError(scanModeFailed, error);
        }
        await refreshProgress();
      }
    },
    [depotScanModeAvailability, updateProgress, refreshProgress, addNotification, notifyError, t]
  );

  const flashAll = useCallback(() => {
    const flashed = Object.fromEntries(
      schedules.map((schedule) => [schedule.key, 'subtle' as const])
    );
    setCompletedKeys(flashed);
    scheduleFlashClear(() => setCompletedKeys({}));
  }, [schedules, scheduleFlashClear]);

  // A failed reset or Run all keeps its dialog open with the reason inside, so it can be retried.
  const handleResetDefaults = useCallback(async () => {
    setResetting(true);
    try {
      await ApiService.resetSchedules();
      // The dialog stays locked until this ends, so it does not wait for the list read.
      void fetchSchedules();

      notifySuccess(t('management.schedules.resetComplete'));

      flashAll();
      setResetConfirmOpen(false);
    } catch (err) {
      const title = t('management.schedules.resetFailed');
      setResetError(failedWith(changeFailure(title, err)));
      notifyError(title, err, { silent: true });
    } finally {
      setResetting(false);
    }
  }, [fetchSchedules, flashAll, notifySuccess, notifyError, t]);

  const handleRunAll = useCallback(async () => {
    setRunningAll(true);
    try {
      const result = await ApiService.runAllSchedules();
      // The dialog stays locked until this ends, so it does not wait for the list read.
      void fetchSchedules();

      flashAll();
      const activeCount = result.alreadyRunningCount ?? 0;
      if (activeCount > 0) {
        addNotification({
          type: 'generic',
          status: 'completed',
          message: t('management.schedules.runAllAlreadyRunning', { count: activeCount }),
          details: { notificationType: 'info' }
        });
      }
      setRunAllConfirmOpen(false);
    } catch (err: unknown) {
      const title = t('management.schedules.runAllFailed');
      setRunAllError(failedWith(changeFailure(title, err)));
      notifyError(title, err, { silent: true });
    } finally {
      setRunningAll(false);
    }
  }, [fetchSchedules, flashAll, addNotification, notifyError, t]);

  const handleRunNow = useCallback(
    async (key: string) => {
      const request = ApiService.triggerSchedule(key);
      markStarting(key, request);

      // Flash the row border immediately on click. Each service key needs its own independent
      // clear timer - a shared single-slot scheduler (useTimeoutCallback) would cancel service
      // A's pending clear the moment the reader clicks Run Now on service B, leaving A's row
      // flashing forever, so this one stays a plain setTimeout.
      setCompletedKeys((prev) => ({ ...prev, [key]: 'navigate' }));
      setTimeout(
        () =>
          setCompletedKeys((prev) => {
            const next = { ...prev };
            delete next[key];
            return next;
          }),
        3000
      );

      try {
        const result = await request;
        // A Run Now draws no popup of its own: a started run, a waiting follow-up and a held run
        // each answer with their own card or row. A skip (a retained hold owns its waiting event)
        // and a run already going with nothing waiting clear the early running state.
        if (
          result.status === 'skipped' ||
          (result.status === 'alreadyRunning' && result.followUpWaiting === false)
        ) {
          clearPending(key);
          setCompletedKeys((prev) => {
            const next = { ...prev };
            delete next[key];
            return next;
          });
        }
      } catch (err: unknown) {
        clearPending(key);
        const unanswered = isUnansweredError(err);
        addNotification({
          type: 'generic',
          status: 'failed',
          message: unanswered
            ? t('common.notifications.runNameWithTarget', {
                title: t('management.schedules.runNow'),
                target: t(`management.schedules.services.${key}.displayName`)
              })
            : t('management.schedules.runNowFailed', {
                service: t(`management.schedules.services.${key}.displayName`)
              }),
          error: unanswered ? t('common.errors.changeNoAnswer') : getErrorMessage(err),
          details: { notificationType: 'error', serviceKey: key }
        });
      }
    },
    [addNotification, markStarting, clearPending, t]
  );

  // One scheduled prefill, started from its own table row. The platform names and the
  // twelve schedule keys share the pending set without colliding, so the same hook covers both.
  const handleRunService = useCallback(
    async (platform: ScheduledPrefillServiceId, scheduleId: string, scheduleName: string) => {
      const pendingKey = `${platform}:${scheduleId}`;
      const request = ApiService.runScheduledPrefillService(platform, scheduleId);
      markStarting(pendingKey, request);

      try {
        // Two outcomes: it started, or this schedule was already running. Neither draws a popup:
        // the schedule's own card answers both. An already-running answer is left pending on
        // purpose: the schedule is running, and clearing it here would re-enable the row before
        // server truth lands.
        await request;
      } catch (err: unknown) {
        clearPending(pendingKey);
        if (isUnansweredError(err)) {
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t('management.schedules.services.scheduledPrefill.config.records.run'),
              target: scheduleName
            }),
            t('common.errors.changeNoAnswer')
          );
          return;
        }
        notifyError(
          t('management.schedules.runNowFailed', {
            service: t(
              `management.schedules.services.scheduledPrefill.config.services.${SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY[platform]}`
            )
          }),
          err
        );
      }
    },
    [notifyError, markStarting, clearPending, t]
  );

  if (isLoading) {
    return (
      <TabPanel tabId="schedules" className="schedules-loading">
        <div className="w-full">
          <LoadingState shape="schedule" rows={5} />
        </div>
      </TabPanel>
    );
  }

  if (error && schedules.length === 0) {
    return (
      <TabPanel tabId="schedules">
        <ErrorBlock
          title={t('management.schedules.fetchError')}
          message={error}
          retryLabel={t('common.retry')}
          onRetry={() => fetchSchedules()}
        />
      </TabPanel>
    );
  }

  const genericSchedules = schedules.filter((service) => service.key !== 'scheduledPrefill');
  const prefillSchedule = schedules.find((service) => service.key === 'scheduledPrefill');

  return (
    <TabPanel tabId="schedules" className="schedules-section">
      <div className="schedules-section-header">
        <div className="flex items-center gap-2 min-w-0">
          <div className="w-1 h-5 rounded-full bg-[var(--theme-accent)]" />
          <h3 className="management-group-label caps-label">{t('management.schedules.title')}</h3>
        </div>
        <div className="schedules-section-actions">
          <div className="flex flex-wrap items-center gap-2 min-w-0 max-sm:flex-col max-sm:items-stretch">
            {defaultModeError ? (
              <FailedReadButton
                label={t('management.schedules.defaultNotificationStyle')}
                error={defaultModeError}
                onRetry={retryDefaultMode}
                className="schedule-default-style-control"
              />
            ) : (
              <Tooltip
                content={
                  mockMode
                    ? t('management.sections.settings.mockModeActive')
                    : `${t('management.schedules.defaultNotificationStyle')}: ${t('management.schedules.defaultNotificationStyleHelp')}`
                }
                position="bottom"
                className="schedule-default-style-control"
              >
                <HeldControl ready={defaultModeRead} className="w-full">
                  <EnhancedDropdown
                    options={getNotificationStyleOptions(t)}
                    value={defaultMode}
                    onChange={handleDefaultNotificationDisplayModeChange}
                    disabled={!isAdmin || mockMode}
                    variant="button"
                    size="md"
                    className="w-full"
                    triggerAriaLabel={t('management.schedules.defaultNotificationStyle')}
                  />
                </HeldControl>
              </Tooltip>
            )}
          </div>
          <DisabledActionGate
            disabled={mockMode}
            reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
            label={t('management.schedules.resetToDefaults')}
            className="block"
          >
            <Button
              variant="default"
              size="md"
              fullWidth
              onClick={() => {
                setResetError(null);
                setResetConfirmOpen(true);
              }}
              disabled={!isAdmin || runningAll || mockMode}
              loading={resetting}
            >
              {t('management.schedules.resetToDefaults')}
            </Button>
          </DisabledActionGate>
          <DisabledActionGate
            disabled={mockMode}
            reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
            label={t('management.schedules.runAll')}
            className="block"
          >
            <Button
              variant="filled"
              color="run"
              size="md"
              fullWidth
              onClick={() => {
                setRunAllError(null);
                setRunAllConfirmOpen(true);
              }}
              disabled={!isAdmin || resetting || mockMode}
              loading={runningAll}
            >
              {t('management.schedules.runAll')}
            </Button>
          </DisabledActionGate>
        </div>
      </div>

      {error && (
        <ErrorBlock
          title={t('management.schedules.fetchError')}
          message={error}
          retryLabel={t('common.retry')}
          onRetry={() => fetchSchedules()}
        />
      )}

      {genericSchedules.length > 0 && (
        <div className="schedule-table">
          <div className="schedule-table-cols schedule-table-head caps-label">
            <span>{t('management.schedules.taskColumn')}</span>
            <span>{t('management.schedules.lastRun')}</span>
            <span>{t('management.schedules.nextRun')}</span>
            <span>{t('management.schedules.runEvery')}</span>
            <span aria-hidden="true" />
          </div>
          {genericSchedules.map((service) => (
            <ScheduleRow
              key={service.key}
              service={service}
              now={now}
              isAdmin={isAdmin}
              onIntervalChange={handleIntervalChange}
              onCustomScheduleChange={handleCustomScheduleChange}
              onRunOnStartupChange={handleRunOnStartupChange}
              depotScheduledMode={
                service.key === 'depotMapping' ? depotScheduledMode : 'incremental'
              }
              depotScanModeAvailability={depotScanModeAvailability}
              onDepotScanModeChange={handleDepotScanModeChange}
              onScanModeChange={handleScanModeChange}
              onRunNow={handleRunNow}
              isPendingRun={isPending(service.key)}
              ownScanRunActive={hasScheduleScanRun(runs, service.runNowScanType ?? null)}
              justCompleted={!!completedKeys[service.key]}
              completedVariant={completedKeys[service.key] ?? 'navigate'}
              onNavigateToEvictionSettings={
                service.key === 'cacheReconciliation' ? onNavigateToEvictionSettings : undefined
              }
              onNavigateToSteamApi={
                service.key === 'depotMapping' ? onNavigateToSteamApi : undefined
              }
              onNotificationModeChange={handleNotificationModeChange}
              onNotificationDisplayModeChange={handleNotificationDisplayModeChange}
              defaultMode={defaultModeRead ? defaultMode : null}
            />
          ))}
        </div>
      )}

      {prefillSchedule && (
        <ScheduledPrefillCard
          service={prefillSchedule}
          isAdmin={isAdmin}
          onRunNow={handleRunNow}
          onRunService={handleRunService}
          isRunServicePending={(platform, scheduleId) => isPending(`${platform}:${scheduleId}`)}
          isPendingRun={isPending(prefillSchedule.key)}
          justCompleted={!!completedKeys[prefillSchedule.key]}
          completedVariant={completedKeys[prefillSchedule.key] ?? 'navigate'}
        />
      )}

      <ScheduleHistory />

      <ConfirmationModal
        opened={runAllConfirmOpen}
        onClose={() => setRunAllConfirmOpen(false)}
        onConfirm={() => void handleRunAll()}
        title={t('management.schedules.runAllConfirmTitle')}
        confirmLabel={t('management.schedules.runAllConfirmButton')}
        confirmColor="run"
        loading={runningAll}
      >
        <p className="text-sm text-themed-muted">
          {t('management.schedules.runAllConfirmBody', { count: schedules.length })}
        </p>
        {runAllError !== null && (
          <Alert key={runAllError.attempt} color="error" icon={null} title={runAllError.title}>
            {runAllError.text}
          </Alert>
        )}
      </ConfirmationModal>

      <ConfirmationModal
        opened={resetConfirmOpen}
        onClose={() => setResetConfirmOpen(false)}
        onConfirm={() => void handleResetDefaults()}
        title={t('management.schedules.resetConfirmTitle')}
        confirmLabel={t('management.schedules.resetConfirmButton')}
        confirmColor="red"
        loading={resetting}
      >
        <p className="text-sm text-themed-muted">{t('management.schedules.resetConfirmBody')}</p>
        {resetError !== null && (
          <Alert key={resetError.attempt} color="error" icon={null} title={resetError.title}>
            {resetError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </TabPanel>
  );
};

export default SchedulesSection;
