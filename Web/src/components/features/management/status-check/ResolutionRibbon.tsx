// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';
import { Tooltip } from '@components/ui/Tooltip';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { RIBBON_SEGMENT_LEVEL } from '@utils/statusVariant';
import type { RibbonSegment } from './types';

interface ResolutionRibbonProps {
  segments: RibbonSegment[];
  /** Segments only navigate somewhere once per-service results exist. */
  interactive: boolean;
  onSegmentClick: (service: string) => void;
}

const ResolutionRibbon: React.FC<ResolutionRibbonProps> = ({
  segments,
  interactive,
  onSegmentClick
}) => {
  const { t } = useTranslation();

  return (
    <div
      className="status-check-ribbon"
      role="group"
      aria-label={t('management.sections.statusCheck.ribbonLabel')}
    >
      {segments.map((segment) => {
        const label = `${formatServiceLabel(segment.service)}: ${t(
          `management.sections.statusCheck.segmentStatus.${segment.status}`
        )}`;
        const level = RIBBON_SEGMENT_LEVEL[segment.status];
        const pulseClass =
          segment.status === 'scanning' ? ' status-check-ribbon-segment--pulsing' : '';
        return (
          <Tooltip
            key={segment.service}
            content={label}
            className="status-check-ribbon-segment-wrap"
          >
            <Button
              type="button"
              variant="transparent"
              size="xs"
              className={`status-check-ribbon-segment focus-ring status-check-ribbon-segment--${level}${pulseClass}`}
              aria-label={label}
              disabled={!interactive}
              onClick={() => onSegmentClick(segment.service)}
            />
          </Tooltip>
        );
      })}
    </div>
  );
};

export default ResolutionRibbon;
