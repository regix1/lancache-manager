// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

const SERVICE_DISPLAY_NAME_ALIASES: Record<string, string> = {
  xboxlive: 'Xbox',
  microsoft: 'Xbox'
};

/**
 * Folds known Xbox aliases (xboxlive, microsoft) to "Xbox" and returns any
 * other raw service name unchanged. Mirrors the alias set used by the
 * backend's ServiceBreakdownMerger._xboxAliases. The base of the filter key
 * and of `formatServiceLabel`; a drawn name uses `formatServiceLabel`.
 */
function getServiceDisplayName(serviceName: string): string {
  const alias = SERVICE_DISPLAY_NAME_ALIASES[serviceName.toLowerCase()];
  return alias ?? serviceName;
}

/**
 * Key to group/filter raw service names by their folded display name (e.g.
 * "xbox" and "xboxlive" both key to "xbox") so service filter dropdowns show
 * one entry per displayed name instead of one per raw alias.
 */
export function getServiceFilterKey(serviceName: string): string {
  return getServiceDisplayName(serviceName).toLowerCase();
}

/**
 * True when a raw service name is Blizzard's. A cache-domains setup can name it
 * `blizzard-eu`, `battlenet` or `battle.net`, not only `blizzard`. Mirrors the
 * log processor's is_blizzard_service and the backend's BannerSource.NormalizeService.
 */
export function isBlizzardService(serviceName: string): boolean {
  const serviceLower = serviceName.toLowerCase();
  return serviceLower.includes('blizzard') || serviceLower.includes('battle');
}

/**
 * Names that capitalizing the key spells wrong: a two-word store name. Kept out of the alias map
 * above, because `getServiceFilterKey` is built from that map and is the filter key the server
 * matches on.
 */
const SERVICE_LABELS: Record<string, string> = {
  epicgames: 'Epic Games'
};

/**
 * Display label for a raw service name: alias-folded and capitalized, or its
 * written name when capitalizing would spell it wrong. Use this where the label
 * goes somewhere the `capitalize` CSS class cannot reach, such as a dropdown
 * option string or an interpolated i18n value.
 */
export function formatServiceLabel(serviceName: string): string {
  const display = getServiceDisplayName(serviceName);
  const label = SERVICE_LABELS[display.toLowerCase()];
  return label ?? display.charAt(0).toUpperCase() + display.slice(1);
}

/**
 * A download row's title: the shared title helper names an untitled download by its service's
 * filter key, and a row draws that service's label in its place. Any other title is returned as is.
 */
export function formatDownloadTitle(title: string, serviceName: string): string {
  return title === getServiceFilterKey(serviceName) ? formatServiceLabel(serviceName) : title;
}
