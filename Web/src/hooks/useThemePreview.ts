// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useState } from 'react';
import themeService from '@services/theme.service';
import { APP_EVENTS } from '@utils/constants';

/** The theme this window previews, or null; a preview that another window shows does not count. */
export const useThemePreview = (): string | null => {
  const [previewTheme, setPreviewTheme] = useState<string | null>(() =>
    themeService.getPreviewShownHere()
  );

  useEffect(() => {
    const readPreviewTheme = () => setPreviewTheme(themeService.getPreviewShownHere());
    window.addEventListener(APP_EVENTS.THEME_PREVIEW_CHANGE, readPreviewTheme);
    return () => window.removeEventListener(APP_EVENTS.THEME_PREVIEW_CHANGE, readPreviewTheme);
  }, []);

  return previewTheme;
};
