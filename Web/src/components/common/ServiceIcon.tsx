// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { isBlizzardService } from '@utils/serviceDisplayName';
import { SteamIcon } from '@components/ui/SteamIcon';
import { WsusIcon } from '@components/ui/WsusIcon';
import { RiotIcon } from '@components/ui/RiotIcon';
import { EpicIcon } from '@components/ui/EpicIcon';
import { EAIcon } from '@components/ui/EAIcon';
import { BlizzardIcon } from '@components/ui/BlizzardIcon';
import { BattleNetIcon } from '@components/ui/BattleNetIcon';
import { XboxIcon } from '@components/ui/XboxIcon';
import { UnknownServiceIcon } from '@components/ui/UnknownServiceIcon';

// The largest size that draws Blizzard's square mark instead of its wordmark.
const SQUARE_MARK_MAX_PX = 20;

interface ServiceIconProps {
  /** The service name a download carries, in any case. */
  service: string;
  /** Icon width and height in pixels. */
  size: number;
}

/**
 * The brand icon of a download's service, tinted in the service's theme color. A service with no
 * icon of its own gets the unknown-service icon.
 */
export const ServiceIcon = ({ service, size }: ServiceIconProps) => {
  const serviceLower = service.toLowerCase();
  if (isBlizzardService(serviceLower)) {
    // At 20px and under the wordmark's letters are too small to read, so the square mark draws.
    return size <= SQUARE_MARK_MAX_PX ? (
      <BattleNetIcon size={size} className="text-[var(--theme-blizzard)]" />
    ) : (
      <BlizzardIcon size={size} className="opacity-80 text-[var(--theme-blizzard)]" />
    );
  }

  switch (serviceLower) {
    case 'steam':
      return <SteamIcon size={size} className="opacity-80 text-[var(--theme-steam)]" />;
    case 'wsus':
    case 'windows':
      return <WsusIcon size={size} className="opacity-80 text-[var(--theme-wsus)]" />;
    case 'riot':
    case 'riotgames':
      return <RiotIcon size={size} className="opacity-80 text-[var(--theme-riot)]" />;
    case 'epic':
    case 'epicgames':
      return <EpicIcon size={size} className="opacity-80 text-[var(--theme-epic)]" />;
    case 'origin':
    case 'ea':
      return <EAIcon size={size} className="opacity-80 text-[var(--theme-origin)]" />;
    case 'xbox':
    case 'xboxlive':
      return <XboxIcon size={size} className="opacity-80 text-[var(--theme-xbox)]" />;
    default:
      return (
        <UnknownServiceIcon size={size} className="opacity-80 text-[var(--theme-text-secondary)]" />
      );
  }
};
