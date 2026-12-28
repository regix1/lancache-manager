// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { type ElementType } from 'react';

// Theme color values - all optional as not all themes define every color
export interface ThemeColors {
  // Core colors
  primaryColor?: string;
  secondaryColor?: string;
  accentColor?: string;
  // Backgrounds
  bgPrimary?: string;
  bgSecondary?: string;
  bgTertiary?: string;
  bgHover?: string;
  // Text
  textPrimary?: string;
  textSecondary?: string;
  textMuted?: string;
  textAccent?: string;
  textPlaceholder?: string;
  // And many more optional color properties...
  [key: string]: string | undefined;
}

export interface Theme {
  meta: {
    id: string;
    name: string;
    description?: string;
    author?: string;
    version?: string;
    isDark?: boolean;
    sharpCorners?: boolean;
    disableFocusOutlines?: boolean;
    isCommunityTheme?: boolean; // Marks themes imported from community
    basedOn?: string; // Original theme ID if this is a custom version
  };
  colors: ThemeColors;
  css?: { content?: string };
  /** Version hash of the theme file on the server; built-in themes have none. */
  fileVersion?: string;
  /** Name of the theme file on the server; a theme without one is `<id>.toml`. */
  fileName?: string;
}

/** A theme file as held on the server, paired with the version hash of its text. */
export interface ThemeFile {
  version?: string;
  content: string;
}

/** What the server answers to a stored theme file. */
export interface StoredTheme {
  themeId: string;
  version: string;
}

export interface ColorGroup {
  name: string;
  icon: ElementType;
  colors: ColorDefinition[];
}

export interface ColorDefinition {
  key: string;
  supportsAlpha?: boolean;
  pages?: string[];
}

export interface PageGroup {
  name: string;
  icon: ElementType;
}

export interface ThemeManagerProps {
  isAdmin: boolean;
}

/** Editable theme form data - flattened theme with metadata and colors */
export interface EditableTheme {
  name: string;
  description: string;
  author: string;
  version: string;
  isDark: boolean;
  customCSS: string;
  /** Color values accessed by key (e.g., primaryColor, bgPrimary, etc.) */
  [colorKey: string]: string | boolean;
}
