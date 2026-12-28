// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useRef, useCallback } from 'react';
import { useTranslation } from 'react-i18next';
import { Settings2 } from 'lucide-react';
import '../managementSectionContent.css';
import ApiService from '@services/api.service';
import { type AuthMode } from '@services/auth.service';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useSectionExpanded } from '@hooks/useSectionExpanded';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { AccordionSection } from '@components/ui/AccordionSection';
import { SectionErrorChip } from '@components/ui/SectionHeaderActions';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { EnhancedDropdown, type DropdownOption } from '@components/ui/EnhancedDropdown';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { HelpPopover } from '@components/ui/HelpPopover';
import { Alert } from '@components/ui/Alert';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { formatBytes } from '@utils/formatters';
import { getChangeErrorMessage, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';

// The manual sizes offered: the powers of two from 1 MiB to 64 MiB that the server also tries.
const MANUAL_SLICE_SIZES = [1, 2, 4, 8, 16, 32, 64].map(
  (mebibytes: number): number => mebibytes * 1024 * 1024
);

interface CacheSettingsProps {
  authMode: AuthMode;
  mockMode: boolean;
  onError: (message: string, error?: unknown) => void;
}

const CacheSettings: React.FC<CacheSettingsProps> = ({ authMode, mockMode, onError }) => {
  const { t } = useTranslation();
  const signalR = useSignalR();
  // Null is Auto: the cache files' own slice size is read on every scan. Undefined is not loaded
  // yet, so the control never shows or saves a value the server did not send.
  const [sliceSize, setSliceSize] = useState<number | null | undefined>(undefined);
  const [sliceSizeLoadError, setSliceSizeLoadError] = useState<string | null>(null);
  const [sliceSizeLoading, setSliceSizeLoading] = useState(false);
  const sliceSizeChangeInProgressRef = useRef(false);
  const [savingSliceSize, setSavingSliceSize] = useState(false);
  // The mount, reconnect, change-event and Retry reads can overlap; only the newest one writes.
  const sliceSizeRequestRef = useRef(0);
  // Server change announcements received while a save is in flight trigger a newer read; the slow
  // save answer writes only when no change announcement arrived after it left.
  const sliceSizePushesRef = useRef(0);
  const [removalMode, setRemovalMode] = useState<'thorough' | 'fast' | undefined>(undefined);
  const [removalModeLoadError, setRemovalModeLoadError] = useState<string | null>(null);
  const [removalModeLoading, setRemovalModeLoading] = useState(false);
  const [savingRemovalMode, setSavingRemovalMode] = useState(false);
  const [fastConfirmOpen, setFastConfirmOpen] = useState(false);
  const [fastConfirmError, setFastConfirmError] = useState<FailureAttempt | null>(null);
  const removalModeChangeInProgressRef = useRef(false);
  const removalModeRequestRef = useRef(0);
  const removalModePushesRef = useRef(0);
  const [sectionExpanded, setSectionExpanded] = useSectionExpanded(
    'management-cache-settings-expanded',
    true
  );
  useAccordionGroupItem('storage-cache-settings', sectionExpanded, () =>
    setSectionExpanded((prev) => !prev)
  );

  const loadSliceSize = useCallback(() => {
    const request = ++sliceSizeRequestRef.current;
    setSliceSizeLoading(true);
    return ApiService.getCacheSliceSize()
      .then((bytes: number | null) => {
        if (request !== sliceSizeRequestRef.current) return;
        setSliceSize(bytes);
        setSliceSizeLoadError(null);
      })
      .catch((err: unknown) => {
        console.error('Failed to load cache slice size:', err);
        if (request !== sliceSizeRequestRef.current) return;
        setSliceSizeLoadError(getErrorMessage(err));
      })
      .finally(() => {
        if (request === sliceSizeRequestRef.current) setSliceSizeLoading(false);
      });
  }, []);
  useEffect(() => {
    loadSliceSize();
  }, [loadSliceSize]);
  useReconnectRefetch(signalR.isConnected, loadSliceSize);
  // A save from another tab, another admin or the PATCH request would otherwise leave this page on
  // the size it loaded.
  useEffect(() => {
    const handleSliceSizeChanged = () => {
      sliceSizePushesRef.current += 1;
      void loadSliceSize();
    };
    signalR.on('CacheSliceSizeChanged', handleSliceSizeChanged);
    return () => {
      signalR.off('CacheSliceSizeChanged', handleSliceSizeChanged);
    };
  }, [signalR, loadSliceSize]);

  const loadRemovalMode = useCallback(() => {
    const request = ++removalModeRequestRef.current;
    setRemovalModeLoading(true);
    return ApiService.getCacheRemovalMode()
      .then((mode: 'thorough' | 'fast') => {
        if (request !== removalModeRequestRef.current) return;
        setRemovalMode(mode);
        setRemovalModeLoadError(null);
      })
      .catch((err: unknown) => {
        console.error('Failed to load cache removal mode:', err);
        if (request !== removalModeRequestRef.current) return;
        setRemovalModeLoadError(getErrorMessage(err));
      })
      .finally(() => {
        if (request === removalModeRequestRef.current) setRemovalModeLoading(false);
      });
  }, []);
  useEffect(() => {
    loadRemovalMode();
  }, [loadRemovalMode]);
  useReconnectRefetch(signalR.isConnected, loadRemovalMode);
  useEffect(() => {
    const handleRemovalModeChanged = () => {
      removalModePushesRef.current += 1;
      void loadRemovalMode();
    };
    signalR.on('CacheRemovalModeChanged', handleRemovalModeChanged);
    return () => {
      signalR.off('CacheRemovalModeChanged', handleRemovalModeChanged);
    };
  }, [signalR, loadRemovalMode]);

  const persistRemovalMode = async (mode: 'thorough' | 'fast') => {
    const pushesBefore = removalModePushesRef.current;
    const requestBefore = removalModeRequestRef.current;
    await ApiService.setCacheRemovalMode(mode);
    if (removalModePushesRef.current === pushesBefore) {
      // A read sent while the save was out may carry another admin's newer save, on either side of
      // this answer, so the card reads again and that read decides.
      const readSent = removalModeRequestRef.current !== requestBefore;
      removalModeRequestRef.current += 1;
      setRemovalMode(mode);
      if (readSent) void loadRemovalMode();
    }
  };

  const handleRemovalModeSelect = async (value: string) => {
    if (value !== 'thorough' && value !== 'fast') {
      return;
    }
    if (value === removalMode || removalModeChangeInProgressRef.current) {
      return;
    }
    if (value === 'fast') {
      setFastConfirmError(null);
      setFastConfirmOpen(true);
      return;
    }

    removalModeChangeInProgressRef.current = true;
    setSavingRemovalMode(true);
    try {
      await persistRemovalMode('thorough');
    } catch (err: unknown) {
      console.error('Failed to update cache removal mode:', err);
      if (isUnansweredError(err))
        onError(t('management.cacheRemovalMode.label'), t('common.errors.changeNoAnswer'));
      else onError(t('management.cacheRemovalMode.saveFailed'), err);
    } finally {
      removalModeChangeInProgressRef.current = false;
      setSavingRemovalMode(false);
    }
  };

  const handleConfirmFast = async () => {
    if (removalModeChangeInProgressRef.current) {
      return;
    }
    removalModeChangeInProgressRef.current = true;
    setSavingRemovalMode(true);
    try {
      await persistRemovalMode('fast');
      setFastConfirmError(null);
      setFastConfirmOpen(false);
    } catch (err: unknown) {
      console.error('Failed to update cache removal mode:', err);
      setFastConfirmError(failedAttempt(getChangeErrorMessage(err)));
    } finally {
      removalModeChangeInProgressRef.current = false;
      setSavingRemovalMode(false);
    }
  };

  const handleSliceSizeChange = async (value: string) => {
    const bytes = value === 'auto' ? null : Number(value);
    if (bytes === sliceSize || sliceSizeChangeInProgressRef.current) {
      return;
    }
    sliceSizeChangeInProgressRef.current = true;
    setSavingSliceSize(true);

    try {
      const pushesBefore = sliceSizePushesRef.current;
      const requestBefore = sliceSizeRequestRef.current;
      await ApiService.setCacheSliceSize(bytes);
      if (sliceSizePushesRef.current === pushesBefore) {
        // Same as the removal mode save: a read sent meanwhile is followed by a fresh one.
        const readSent = sliceSizeRequestRef.current !== requestBefore;
        sliceSizeRequestRef.current += 1;
        setSliceSize(bytes);
        if (readSent) void loadSliceSize();
      }
    } catch (err: unknown) {
      console.error('Failed to update cache slice size:', err);
      if (isUnansweredError(err))
        onError(t('management.cacheSliceSize.label'), t('common.errors.changeNoAnswer'));
      else onError(t('management.sections.displayPreferences.saveFailed'), err);
    } finally {
      sliceSizeChangeInProgressRef.current = false;
      setSavingSliceSize(false);
    }
  };

  const sliceSizeOptions: DropdownOption[] = [
    { value: 'auto', label: t('management.cacheSliceSize.auto') },
    // The API stores any whole number of MiB, so a size outside the list gets its own option.
    ...(sliceSize == null || MANUAL_SLICE_SIZES.includes(sliceSize)
      ? MANUAL_SLICE_SIZES
      : [...MANUAL_SLICE_SIZES, sliceSize].sort((a: number, b: number): number => a - b)
    ).map(
      (bytes: number): DropdownOption => ({ value: String(bytes), label: formatBytes(bytes, 0) })
    )
  ];

  const controlsDisabled = mockMode || authMode !== 'authenticated';
  const savingThorough = savingRemovalMode && !fastConfirmOpen;

  return (
    <AccordionSection
      title={t('management.cacheSliceSize.cardTitle')}
      icon={Settings2}
      isExpanded={sectionExpanded}
      onToggle={() => setSectionExpanded((prev) => !prev)}
      badge={
        (sliceSizeLoadError !== null || removalModeLoadError !== null) &&
        !sectionExpanded && <SectionErrorChip />
      }
    >
      <div className="space-y-6">
        <div className="space-y-3">
          <div>
            <p className="mgmt-subhead caps-label">{t('management.cacheSliceSize.label')}</p>
            <p className="text-xs text-themed-muted mt-1">
              {t('management.cacheSliceSize.description')}
            </p>
          </div>
          {sliceSizeLoadError ? (
            <ErrorBlock
              title={t('management.cacheSliceSize.loadFailed')}
              message={sliceSizeLoadError}
              retryLabel={t('common.retry')}
              onRetry={loadSliceSize}
              retrying={sliceSizeLoading}
            />
          ) : sliceSize === undefined ? (
            // Same height as the dropdown that replaces it, so the cards below do not move.
            <div className="min-h-10 max-sm:min-h-11 flex items-center">
              <LoadingSpinner inline size="xs" />
            </div>
          ) : (
            <div className="w-full sm:w-60" aria-busy={savingSliceSize}>
              <EnhancedDropdown
                variant="button"
                options={sliceSizeOptions}
                value={sliceSize === null ? 'auto' : String(sliceSize)}
                onChange={handleSliceSizeChange}
                prefix={sliceSize === null ? undefined : t('management.cacheSliceSize.manual')}
                disabled={controlsDisabled}
                dropdownTitle={t('management.cacheSliceSize.label')}
                triggerAriaLabel={t('management.cacheSliceSize.label')}
                compactMode={true}
              />
            </div>
          )}
        </div>

        <div className="space-y-3">
          <div>
            <p className="mgmt-subhead caps-label">{t('management.cacheRemovalMode.label')}</p>
            <p className="text-xs text-themed-muted mt-1">
              {t('management.cacheRemovalMode.description')}
              <span className="inline-flex align-middle ml-2">
                <HelpPopover aria-label={t('management.cacheRemovalMode.helpAriaLabel')}>
                  <p>{t('management.cacheRemovalMode.helpThorough')}</p>
                  <p className="mt-2">{t('management.cacheRemovalMode.helpNoLog')}</p>
                </HelpPopover>
              </span>
            </p>
          </div>
          {removalModeLoadError ? (
            <ErrorBlock
              title={t('management.cacheRemovalMode.loadFailed')}
              message={removalModeLoadError}
              retryLabel={t('common.retry')}
              onRetry={loadRemovalMode}
              retrying={removalModeLoading}
            />
          ) : removalMode === undefined ? (
            // Same height as the segmented control that replaces it, so the cards below do not move.
            <div className="min-h-10 max-sm:min-h-11 flex items-center">
              <LoadingSpinner inline size="xs" />
            </div>
          ) : (
            <div className="w-full sm:w-60" aria-busy={savingThorough}>
              <SegmentedControl
                options={[
                  {
                    value: 'thorough',
                    label: (
                      <span className="inline-grid place-items-center">
                        <span
                          className={`col-start-1 row-start-1${savingThorough ? ' invisible' : ''}`}
                        >
                          {t('management.cacheRemovalMode.thorough')}
                        </span>
                        {savingThorough && (
                          <span className="col-start-1 row-start-1 flex items-center justify-center">
                            <LoadingSpinner inline size="xs" />
                          </span>
                        )}
                      </span>
                    ),
                    disabled: controlsDisabled
                  },
                  {
                    value: 'fast',
                    label: t('management.cacheRemovalMode.fast'),
                    disabled: controlsDisabled
                  }
                ]}
                value={removalMode}
                onChange={handleRemovalModeSelect}
                size="md"
                fullWidth={true}
                showLabels={true}
              />
            </div>
          )}
        </div>
      </div>

      <ConfirmationModal
        opened={fastConfirmOpen}
        onClose={() => {
          if (!savingRemovalMode) {
            setFastConfirmOpen(false);
          }
        }}
        onConfirm={handleConfirmFast}
        title={t('management.cacheRemovalMode.fastConfirmTitle')}
        confirmColor="yellow"
        loading={savingRemovalMode}
      >
        <div className="space-y-3 max-w-[70ch]">
          <p className="text-sm text-themed-secondary">
            {t('management.cacheRemovalMode.fastConfirmLead')}
          </p>
          <ul className="list-disc pl-5 space-y-1.5 text-sm text-themed-secondary">
            <li>{t('management.cacheRemovalMode.fastBulletNoLog')}</li>
            <li>{t('management.cacheRemovalMode.fastBulletFirstSliceEvicted')}</li>
            <li>{t('management.cacheRemovalMode.fastBulletNonStandardSlice')}</li>
          </ul>
          {fastConfirmError && (
            <Alert color="error" icon={null} key={fastConfirmError.attempt}>
              {fastConfirmError.text}
            </Alert>
          )}
        </div>
      </ConfirmationModal>
    </AccordionSection>
  );
};

export default CacheSettings;
