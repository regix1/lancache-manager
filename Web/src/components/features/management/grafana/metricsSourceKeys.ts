// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { MetricsSecurityResponse } from './GrafanaEndpoints.types';

/** The line that says where the `/metrics` access rule comes from, for each `source` the server sends. */
export const METRICS_SOURCE_KEYS: Record<MetricsSecurityResponse['source'], string> = {
  ui: 'management.grafana.metricsToggle.source.ui',
  config: 'management.grafana.metricsToggle.source.config',
  default: 'management.grafana.metricsToggle.source.default'
};
