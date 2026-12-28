// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/** The form that `/api/themes/upload` reads, for the text of one theme file. */
export function uploadBody(toml: string, fileName: string): FormData {
  const body = new FormData();
  body.append('file', new File([toml], fileName, { type: 'application/toml' }));
  return body;
}
