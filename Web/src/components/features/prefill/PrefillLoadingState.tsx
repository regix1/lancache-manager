// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useTranslation } from 'react-i18next';
import { Card, CardContent } from '../../ui/Card';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { formatBytes } from '@utils/formatters';
import type { SessionStartResponse } from './types';

interface PrefillLoadingStateProps {
  status: 'checking' | 'creating';
  serviceId: string;
  start?: SessionStartResponse | null;
  connectionLost?: boolean;
}

// Full literal class names so Tailwind's content scanner keeps these @layer components
// rules in the production build. Building them dynamically (e.g. `prefill-loading-spinner--${x}`)
// hides the class strings from the scanner, which then purges the color/background rules and
// the spinner renders with no accent color (white).
const LOADING_ICON_CLASS: Record<'steam' | 'epic' | 'battlenet' | 'riot' | 'xbox', string> = {
  steam: 'prefill-loading-icon--steam',
  epic: 'prefill-loading-icon--epic',
  battlenet: 'prefill-loading-icon--battlenet',
  riot: 'prefill-loading-icon--riot',
  xbox: 'prefill-loading-icon--xbox'
};

const LOADING_SPINNER_CLASS: Record<'steam' | 'epic' | 'battlenet' | 'riot' | 'xbox', string> = {
  steam: 'prefill-loading-spinner--steam',
  epic: 'prefill-loading-spinner--epic',
  battlenet: 'prefill-loading-spinner--battlenet',
  riot: 'prefill-loading-spinner--riot',
  xbox: 'prefill-loading-spinner--xbox'
};

export function PrefillLoadingState({
  status,
  serviceId,
  start = null,
  connectionLost = false
}: PrefillLoadingStateProps) {
  const { t } = useTranslation();
  const accent: 'steam' | 'epic' | 'battlenet' | 'riot' | 'xbox' =
    serviceId === 'epic'
      ? 'epic'
      : serviceId === 'battlenet'
        ? 'battlenet'
        : serviceId === 'riot'
          ? 'riot'
          : serviceId === 'xbox'
            ? 'xbox'
            : 'steam';

  const title =
    status !== 'creating'
      ? t('prefill.loading.lookingForSession')
      : start?.step === 'DownloadingImage'
        ? t('prefill.loading.downloadingImage')
        : start?.step === 'StartingContainer'
          ? t('prefill.loading.startingContainer')
          : t('prefill.loading.creatingSession');

  const detail =
    status === 'creating' && connectionLost
      ? t('prefill.loading.connectionLost')
      : status === 'creating' && start?.step === 'DownloadingImage'
        ? start.downloadedBytes !== null && start.downloadedBytes > 0
          ? t('prefill.loading.downloadedSoFar', { size: formatBytes(start.downloadedBytes) })
          : t('prefill.loading.mayTakeMoment')
        : status === 'creating' &&
            start?.step === 'StartingContainer' &&
            start.downloadedBytes !== null
          ? t('prefill.loading.olderImage')
          : t('prefill.loading.mayTakeMoment');

  // 'checking' (looking for an existing session) is the neutral initial step to get onto the page,
  // so it uses the theme accent; 'creating' is actively spinning up THIS service, so it keeps the
  // service's own loading color.
  const isInitialCheck = status === 'checking';
  const iconBoxClass = isInitialCheck
    ? 'bg-[var(--theme-accent-subtle)]'
    : LOADING_ICON_CLASS[accent];
  const spinnerColorClass = isInitialCheck ? 'text-themed-accent' : LOADING_SPINNER_CLASS[accent];

  return (
    <div className="animate-fade-in">
      <Card className="max-w-2xl mx-auto">
        <CardContent className="py-12">
          <div className="flex flex-col items-center justify-center gap-4">
            <div
              className={`w-16 h-16 rounded-xl flex items-center justify-center ${iconBoxClass}`}
            >
              <LoadingSpinner inline size="xl" className={spinnerColorClass} />
            </div>
            <div className="text-center">
              <p
                role="status"
                className="text-lg font-medium text-themed-primary min-h-14 sm:min-h-7"
              >
                {title}
              </p>
              <p className="text-sm text-themed-muted mt-1 min-h-10">{detail}</p>
            </div>
          </div>
        </CardContent>
      </Card>
    </div>
  );
}
