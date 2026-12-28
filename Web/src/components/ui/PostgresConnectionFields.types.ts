// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

export interface PostgresConnectionValues {
  host: string;
  port: string;
  database: string;
  username: string;
  password: string;
}

export type PostgresConnectionField = keyof PostgresConnectionValues;

/** Already-translated label for each field. The two callers use different i18n namespaces. */
export type PostgresConnectionLabels = Record<PostgresConnectionField, string>;
