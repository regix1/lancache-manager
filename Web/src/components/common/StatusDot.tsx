import React from 'react';
import type { StatusLevel } from '@components/ui/Badge.types';

interface StatusDotProps {
  /**
   * Presence state - 'active' = green, 'away' = amber, 'inactive' = muted.
   * Mutually exclusive with `tone`.
   */
  state?: 'active' | 'away' | 'inactive';
  /**
   * Seriousness level for a point-in-time status, not live presence - e.g. a container's current
   * running (`info`, blue) or stopped (`neutral`, gray) state. `info` means in progress (blue),
   * while `success` (green) means finished well and `state="active"` means live presence.
   * Mutually exclusive with `state`.
   */
  tone?: Exclude<StatusLevel, 'waiting' | 'repairing'>;
  /** Accessible label describing what the dot represents (e.g. "Running", "Idle"). */
  label: string;
  className?: string;
}

/**
 * Shared status/presence dot. Reuses the app-wide `.status-dot` base (styles/utilities/patterns.css)
 * so every "running/active" indicator looks identically still. Exactly one of `state`/`tone`
 * is supplied by the caller, typically `state` from useActivityStatus for live presence, or `tone` for
 * a static severity reading - either way, a single set of dot styles drives the whole app.
 */
const StatusDot: React.FC<StatusDotProps> = ({ state, tone, label, className }) => (
  <span
    className={`status-dot ${state ?? tone ?? ''}${className ? ` ${className}` : ''}`}
    role="img"
    aria-label={label}
  />
);

export default StatusDot;
