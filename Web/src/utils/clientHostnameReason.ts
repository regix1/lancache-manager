// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { ClientHostnamesReason } from '@services/api.service';

// One i18n key per reason, or null when nothing should render. A Record keyed by every member of
// ClientHostnamesReason forces this map to stay exhaustive - adding a reason to the union without
// adding it here fails the build instead of silently rendering nothing.
const reasonTranslationKeys: Readonly<Record<ClientHostnamesReason, string | null>> = {
  none: null,
  noClients: null,
  noResolver: 'management.sections.clients.hostnames.reasonNoResolver',
  noRecords: 'management.sections.clients.hostnames.reasonNoRecords',
  resolverTimeout: 'management.sections.clients.hostnames.reasonResolverTimeout',
  // The status line and its help already say some addresses have no name and why.
  someUnnamed: null,
  stillLooking: 'management.sections.clients.hostnames.reasonStillLooking',
  tooManyClients: 'management.sections.clients.hostnames.reasonTooManyClients'
};

export function getClientHostnameReasonKey(reason: ClientHostnamesReason): string | null {
  return reasonTranslationKeys[reason];
}
