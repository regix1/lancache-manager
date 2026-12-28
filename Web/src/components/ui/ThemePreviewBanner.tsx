// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useState } from 'react';
import { Eye } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import themeService from '@services/theme.service';
import { Button } from '@components/ui/Button';
import { Tooltip } from '@components/ui/Tooltip';
import { useErrorHandler } from '@/hooks/useErrorHandler';
import { useThemePreview } from '@hooks/useThemePreview';

interface ThemePreviewBannerProps {
  iconOnly?: boolean;
}

/**
 * Header control shown on every page while a theme preview is active, so the
 * preview can be exited from anywhere instead of only Management > Theme.
 */
export default function ThemePreviewBanner({ iconOnly = false }: ThemePreviewBannerProps) {
  const { t } = useTranslation();
  const { notifyError } = useErrorHandler();
  const previewId = useThemePreview();
  // Null while the previewed theme has no name to show: not loaded yet, deleted, unreadable, or
  // its read failed
  const [previewName, setPreviewName] = useState<string | null>(null);
  const [exiting, setExiting] = useState(false);

  useEffect(() => {
    if (!previewId) {
      setPreviewName(null);
      return;
    }
    let mounted = true;
    themeService
      .getTheme(previewId)
      .then((theme) => {
        if (mounted) setPreviewName(theme === null ? null : theme.meta.name);
      })
      .catch((err: unknown) => {
        if (!mounted) return;
        setPreviewName(null);
        notifyError(t('management.themes.notifications.loadFailed'), err);
      });
    return () => {
      mounted = false;
    };
  }, [previewId, notifyError, t]);

  if (!previewId) return null;

  const exitPreview = async () => {
    setExiting(true);
    try {
      await themeService.stopPreview();
    } catch (err: unknown) {
      notifyError(t('management.themes.notifications.previewFailed'), err);
    } finally {
      // The clear above hides this button, but if restoring the theme threw it stays on screen and
      // has to be clickable again
      setExiting(false);
    }
  };

  const label = t('management.themes.actions.stopPreview');

  return (
    <Tooltip
      content={
        previewName === null
          ? t('management.themes.previewActive')
          : t('management.themes.previewingBanner', { name: previewName })
      }
    >
      <Button
        variant="filled"
        color="stop"
        size={iconOnly ? 'sm' : 'md'}
        onClick={exitPreview}
        loading={exiting}
        aria-label={label}
        leftSection={<Eye className="w-4 h-4" />}
        className={iconOnly ? 'theme-preview-exit' : 'min-h-10'}
      >
        {!iconOnly && label}
      </Button>
    </Tooltip>
  );
}
