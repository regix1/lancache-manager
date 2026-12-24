import {
  Clock,
  Download,
  Trash2,
  RefreshCw,
  Gamepad2,
  TrendingUp,
  ShoppingCart,
  Database,
  type LucideIcon
} from 'lucide-react';
import i18n from '@/i18n';
import type { DropdownOption } from '@components/ui/EnhancedDropdown';
import type { MultiSelectOption } from '@components/ui/MultiSelectDropdown';
import type { PrefillLoginEnding } from '@/types';
import type { NetworkDiagnostics } from '@services/api.service';
import type { DaemonSessionStatus, DaemonAuthState } from '@/types/operations';
import type { PrefillRun } from './hooks/prefillTypes';
import type { EstimateReasonCode } from './estimateText';
import { MAX_THREAD_VALUE, STATIC_THREAD_VALUES } from './hooks/prefillConstants';

export interface PrefillSessionDto {
  runs?: PrefillRun[];
  daemonInstanceId?: string | null;
  features?: string[];
  maxConcurrentRuns?: number;
  activeRunCount?: number;
  recovering?: boolean;
  id: string;
  userId: string;
  containerId: string;
  containerName: string;
  /**
   * Lifecycle status of the underlying daemon container (NOT the persisted PrefillSession
   * from the admin API - that one uses `PrefillSessionStatus` with different values).
   * Wire values: `'Active' | 'Canceled' | 'Failed'` per backend `DaemonSessionStatus`.
   */
  status: DaemonSessionStatus;
  createdAt: string;
  expiresAt: string;
  authState: DaemonAuthState;
  /** The session's current sign-in attempt number. */
  loginAttempt: number;
  loginEnding?: PrefillLoginEnding;
  networkDiagnostics?: NetworkDiagnostics;
}

export interface PrefillPanelProps {
  onSessionEnd?: () => void;
}

/** One app row of a size estimate, as returned by the daemon's selected-apps status. */
export interface EstimatedSizeApp {
  appId: string;
  name: string;
  downloadSize: number;
  /** The game is already in the cache at its current version, so it downloads nothing. */
  isUpToDate: boolean;
  isUnsupportedOs?: boolean;
  /** Why the daemon could not size the game; absent from an older daemon image. */
  unavailableReasonCode?: EstimateReasonCode;
}

/** Size-estimate state shared by the panel and the confirmation modal. */
export interface EstimatedSize {
  bytes: number;
  loading: boolean;
  error?: string;
  apps?: EstimatedSizeApp[];
  message?: string;
}

export type CommandType =
  | 'select-apps'
  | 'prefill'
  | 'prefill-all'
  | 'prefill-recent'
  | 'prefill-recent-purchased'
  | 'prefill-top'
  | 'prefill-force'
  | 'clear-temp'
  | 'clear-cache-data';

export interface CommandButton {
  id: CommandType;
  /** Icon component reference (rendered by the consumer; storing the component, not JSX,
   *  keeps this a pure .ts module so it satisfies the Fast-Refresh / "no JSX in data" rule). */
  icon: LucideIcon;
  variant?: 'default' | 'outline' | 'filled' | 'subtle';
  requiresLogin?: boolean;
  authOnly?: boolean; // Only show for authenticated users (not guests)
  color?: 'blue' | 'green' | 'red' | 'yellow' | 'purple' | 'gray' | 'orange' | 'default';
}

// Grouped command buttons for better organization.
// Note: ALL commands require login - nothing works without Steam auth.
// Labels/descriptions are resolved via i18n in the consumer (keyed by `id`).
export const PREFILL_COMMANDS: CommandButton[] = [
  {
    id: 'prefill',
    icon: Download,
    variant: 'filled',
    color: 'green'
  },
  {
    id: 'prefill-all',
    icon: Gamepad2,
    variant: 'outline'
  },
  {
    id: 'prefill-recent',
    icon: Clock,
    variant: 'outline'
  },
  {
    id: 'prefill-recent-purchased',
    icon: ShoppingCart,
    variant: 'outline'
  },
  {
    id: 'prefill-top',
    icon: TrendingUp,
    variant: 'outline'
  }
];

export const UTILITY_COMMANDS: CommandButton[] = [
  {
    id: 'prefill-force',
    icon: RefreshCw,
    variant: 'outline'
  },
  {
    id: 'clear-temp',
    icon: Trash2,
    variant: 'outline',
    color: 'red'
  },
  {
    id: 'clear-cache-data',
    icon: Database,
    variant: 'outline',
    color: 'red',
    authOnly: true
  }
];

// Operating system options for prefill (multi-select)
export const OS_OPTIONS: MultiSelectOption[] = [
  { value: 'windows', label: '', description: '' },
  { value: 'linux', label: '', description: '' },
  { value: 'macos', label: '', description: '' }
];

// Prefill panel defaults as the server returns them, resolved for the calling session
export interface PrefillDefaults {
  operatingSystems: string[];
  maxConcurrency: string;
  maxThreadLimit: number | null;
  autoMaxConcurrency: number;
  /** Steam download mode: `full` or `incremental`. */
  mode: string;
}

// Build dynamic thread options based on optional guest thread limit
export function getThreadOptions(maxThreadLimit?: number | null): DropdownOption[] {
  const effectiveCap = maxThreadLimit ?? MAX_THREAD_VALUE;
  return [
    {
      value: 'auto',
      label: '',
      description: ''
    },
    ...STATIC_THREAD_VALUES.map(
      (n: number): DropdownOption => ({
        value: String(n),
        label: '',
        description: '',
        disabled: n > effectiveCap
      })
    )
  ];
}

// Utility functions
export function formatTimeRemaining(seconds: number): string {
  const t = i18n.t.bind(i18n);
  if (seconds <= 0) return t('prefill.timeRemaining.expiring');
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  const secs = seconds % 60;
  if (hours > 0) {
    return t('prefill.timeRemaining.hoursMinutes', { hours, minutes });
  }
  if (minutes > 0) {
    return t('prefill.timeRemaining.minutesSeconds', { minutes, seconds: secs });
  }
  return t('prefill.timeRemaining.seconds', { seconds: secs });
}

// Short download ETA formatter. Distinct from formatTimeRemaining (which carries SESSION-expiry
// semantics and returns "Expiring..." at <= 0). For a download ETA, <= 0 means "almost done", so
// it returns a "< 1s" string instead of a misleading expiry label.
export function formatEtaShort(seconds: number): string {
  const t = i18n.t.bind(i18n);
  if (seconds <= 0) return t('prefill.progress.etaLessThanSecond');
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  const secs = seconds % 60;
  if (hours > 0) {
    return t('prefill.progress.etaHoursMinutes', { hours, minutes });
  }
  if (minutes > 0) {
    return t('prefill.progress.etaMinutesSeconds', { minutes, seconds: secs });
  }
  return t('prefill.progress.etaSeconds', { seconds: secs });
}

export function formatDurationFromSeconds(seconds: number): string {
  const t = i18n.t.bind(i18n);
  if (seconds <= 0) return t('prefill.duration.zero');
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  const secs = seconds % 60;
  if (hours > 0) {
    return t('prefill.duration.hoursMinutesSeconds', { hours, minutes, seconds: secs });
  }
  if (minutes > 0) {
    return t('prefill.duration.minutesSeconds', { minutes, seconds: secs });
  }
  return t('prefill.duration.seconds', { seconds: secs });
}

// Re-export formatBytes from central location for backward compatibility
export { formatBytes } from '@utils/formatters';
