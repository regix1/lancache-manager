// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';
import { HelpPopover } from '@components/ui/HelpPopover';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { useMockMode } from '@contexts/useMockMode';
import { formatRelativeTime } from '@utils/formatters';
import type { StatusCheckDomainsSource } from '@services/api.service';
import { formatRepoShortName } from './helpers';

interface DomainSourceFooterProps {
  source: StatusCheckDomainsSource | null;
  onRefresh: () => void;
  refreshing: boolean;
  refreshError: string | null;
  /** The refresh got no answer, so `refreshError` stands without a word that it failed. */
  refreshUnanswered: boolean;
  reloadError: string | null;
}

const DomainSourceFooter: React.FC<DomainSourceFooterProps> = ({
  source,
  onRefresh,
  refreshing,
  refreshError,
  refreshUnanswered,
  reloadError
}) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const keys = 'management.sections.statusCheck';

  const parts = source
    ? [
        source.repoUrl && source.branch
          ? t(`${keys}.footerSource`, {
              repo: formatRepoShortName(source.repoUrl),
              branch: source.branch
            })
          : t(`${keys}.footerSourceUnknown`),
        source.fetchedAtUtc && source.fromCache
          ? t(`${keys}.footerCachedCopy`, { time: formatRelativeTime(source.fetchedAtUtc) })
          : source.fetchedAtUtc
            ? t(`${keys}.footerFetched`, { time: formatRelativeTime(source.fetchedAtUtc) })
            : source.fromCache
              ? t(`${keys}.footerFromCache`)
              : null,
        source.noFetch ? t(`${keys}.footerNoFetch`) : null
      ].filter((part): part is string => part !== null)
    : null;
  // Built-in defaults are the usual case and go unsaid; a container or file is named behind the
  // help icon at the end of the line.
  const envHelp = !source
    ? null
    : source.envSource === 'dockerInspect'
      ? { label: t(`${keys}.footerEnvDockerLabel`), text: t(`${keys}.footerEnvDocker`) }
      : source.envSource === 'envFile' && source.envFilePath
        ? {
            label: t(`${keys}.footerEnvPathLabel`),
            text: t(`${keys}.footerEnvPath`, { path: source.envFilePath })
          }
        : null;

  return (
    <div>
      <div className="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-between">
        {/* Breaks inside a word only for a token too long for a line. */}
        <p className="mgmt-scanmeta min-w-0 status-check-help-line">
          {parts
            ? t(`${keys}.footerLine`, { parts: parts.join(t(`${keys}.footerSeparator`)) })
            : t(`${keys}.footerNotLoaded`)}
          {envHelp && (
            <HelpPopover width={320} aria-label={envHelp.label}>
              {envHelp.text}
            </HelpPopover>
          )}
        </p>
        <DisabledActionGate
          disabled={mockMode}
          reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
          label={t(`${keys}.refreshList`)}
          className="block flex-shrink-0"
        >
          <Button
            variant="subtle"
            size="xs"
            fullWidth
            loading={refreshing}
            disabled={mockMode}
            onClick={onRefresh}
          >
            {t(`${keys}.refreshList`)}
          </Button>
        </DisabledActionGate>
      </div>
      {refreshError && (
        <p className="text-xs text-themed-warning mt-1" role="alert">
          {refreshUnanswered ? refreshError : t(`${keys}.refreshFailed`, { error: refreshError })}
        </p>
      )}
      {reloadError && (
        <p className="text-xs text-themed-warning mt-1" role="alert">
          {t(`${keys}.reloadFailed`, { error: reloadError })}
        </p>
      )}
      {!refreshError && source?.stageKey && (
        <p className="text-xs text-themed-warning mt-1" role="alert">
          {t(`${keys}.footerError`, { error: t(source.stageKey, source.context ?? {}) })}
        </p>
      )}
    </div>
  );
};

export default DomainSourceFooter;
