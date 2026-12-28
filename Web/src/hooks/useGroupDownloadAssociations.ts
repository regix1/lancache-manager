// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect } from 'react';

/**
 * Loads the event tags for a group's sessions. Takes the ids because a collapsed group carries
 * only its newest session, and the badges it draws cover the whole membership.
 */
export function useGroupDownloadAssociations(
  downloadIds: number[],
  fetchAssociations: (downloadIds: number[]) => Promise<void>,
  refreshVersion: number
): void {
  useEffect(() => {
    fetchAssociations(downloadIds);
  }, [downloadIds, fetchAssociations, refreshVersion]);
}
