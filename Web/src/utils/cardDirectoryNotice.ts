// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { NginxReopenGate } from './nginxReopenAvailability';

interface CardNoticeConditions {
  cacheWrite: boolean; // writes the cache dir  -> cache read-only (#1) + cache missing (#7)
  cacheRead: boolean; // reads the cache dir   -> cache missing (#7) only (read-only is fine)
  logsWrite: boolean; // rewrites the logs dir -> logs read-only (#2) + logs missing (#8)
  nginx: boolean; // rewrites logs and must reopen nginx -> nginx-reopen notice
}

interface CardNoticeLiveState {
  cacheReadOnly: boolean;
  logsReadOnly: boolean;
  cacheDiskFull: boolean;
  logsDiskFull: boolean;
  cacheExist: boolean;
  logsExist: boolean;
  checkingPermissions: boolean;
  nginxReopenGate: NginxReopenGate;
}

export function isCardDiskActionBlocked(
  conditions: CardNoticeConditions,
  live: CardNoticeLiveState
): boolean {
  if (live.checkingPermissions) return false;
  if ((conditions.cacheWrite || conditions.cacheRead) && !live.cacheExist) return true;
  if (conditions.logsWrite && !live.logsExist) return true;
  if (conditions.cacheWrite && live.cacheReadOnly) return true;
  if (conditions.logsWrite && live.logsReadOnly) return true;
  // A full logs disk refuses the new file a log rewrite writes; a full cache disk still allows deletes.
  if (conditions.logsWrite && live.logsDiskFull) return true;
  return false;
}

export type CardNoticeColor = 'error' | 'warning';

export type CardNoticeBody =
  | { kind: 'ro'; prefixKey: string; suffixKey: string }
  | { kind: 'text'; key: string }
  | { kind: 'raw'; messageKey: string };

export interface CardNotice {
  color: CardNoticeColor;
  titleKey: string;
  body: CardNoticeBody;
}

export function resolveCardNotice(
  conditions: CardNoticeConditions,
  live: CardNoticeLiveState
): CardNotice | null {
  if (live.checkingPermissions) {
    return null;
  }

  const needCachePresent = conditions.cacheWrite || conditions.cacheRead;

  if (needCachePresent && !live.cacheExist) {
    return {
      color: 'error',
      titleKey: 'management.directoryNotice.cacheMissingTitle',
      body: { kind: 'text', key: 'management.directoryNotice.missingDescription' }
    };
  }

  if (conditions.logsWrite && !live.logsExist) {
    return {
      color: 'error',
      titleKey: 'management.directoryNotice.logsMissingTitle',
      body: { kind: 'text', key: 'management.directoryNotice.missingDescription' }
    };
  }

  if (conditions.cacheWrite && live.cacheReadOnly) {
    return {
      color: 'warning',
      titleKey: 'management.directoryNotice.cacheReadOnlyTitle',
      body: {
        kind: 'ro',
        prefixKey: 'management.directoryNotice.readOnlyPrefix',
        suffixKey: 'management.directoryNotice.readOnlySuffix'
      }
    };
  }

  if (conditions.logsWrite && live.logsReadOnly) {
    return {
      color: 'warning',
      titleKey: 'management.directoryNotice.logsReadOnlyTitle',
      body: {
        kind: 'ro',
        prefixKey: 'management.directoryNotice.readOnlyPrefix',
        suffixKey: 'management.directoryNotice.readOnlySuffix'
      }
    };
  }

  if (conditions.cacheWrite && live.cacheDiskFull) {
    return {
      color: 'warning',
      titleKey: 'management.directoryNotice.cacheDiskFullTitle',
      body: { kind: 'text', key: 'management.directoryNotice.cacheDiskFullDescription' }
    };
  }

  if (conditions.logsWrite && live.logsDiskFull) {
    return {
      color: 'warning',
      titleKey: 'management.directoryNotice.logsDiskFullTitle',
      body: { kind: 'text', key: 'management.directoryNotice.logsDiskFullDescription' }
    };
  }

  if (conditions.nginx && !live.nginxReopenGate.available && live.nginxReopenGate.messageKey) {
    return {
      color: 'warning',
      titleKey: 'management.nginxReopen.alertTitle',
      body: { kind: 'raw', messageKey: live.nginxReopenGate.messageKey }
    };
  }

  return null;
}
