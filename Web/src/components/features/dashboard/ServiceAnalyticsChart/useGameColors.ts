// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useState } from 'react';
import { APP_EVENTS } from '@utils/constants';

const GAME_COLOR_VARS = Array.from({ length: 20 }, (_, i) => `--theme-game-${i + 1}`);
const GAME_OTHER_VAR = '--theme-game-other';

interface GameColors {
  getGameColors: (count: number) => string[];
  getOtherColor: () => string;
}

export function useGameColors(): GameColors {
  const [colors, setColors] = useState<string[]>([]);
  const [otherColor, setOtherColor] = useState('');

  useEffect(() => {
    const resolveColors = () => {
      const computed = getComputedStyle(document.documentElement);
      const resolved = GAME_COLOR_VARS.map((cssVar) =>
        computed.getPropertyValue(cssVar).trim()
      ).filter(Boolean);

      const other = computed.getPropertyValue(GAME_OTHER_VAR).trim();

      setColors(resolved);
      setOtherColor(other);
    };

    resolveColors();
    window.addEventListener(APP_EVENTS.THEME_CHANGE, resolveColors);
    return () => window.removeEventListener(APP_EVENTS.THEME_CHANGE, resolveColors);
  }, []);

  const getGameColors = useCallback(
    (count: number): string[] => {
      if (count <= 0) return [];
      return colors.slice(0, Math.min(count, colors.length));
    },
    [colors]
  );

  const getOtherColor = useCallback(() => otherColor, [otherColor]);

  return { getGameColors, getOtherColor };
}
