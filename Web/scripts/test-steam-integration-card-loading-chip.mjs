import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { passThrough, textsIn, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * `SteamIntegrationCard` must omit the Steam auth mode header chip while `useSteamAuth().isLoading`
 * is still true, rather than flashing `management.steamAuth.anonymous` before the status read settles.
 */

const CARD = 'src/components/features/management/steam/SteamIntegrationCard.tsx';
const ANONYMOUS_KEY = 'management.steamAuth.anonymous';
const CONNECTED_KEY = 'management.steamAuth.connected';

test('SteamIntegrationCard omits the Steam auth chip while useSteamAuth().isLoading is true', () => {
  const { hooks, draw, unmount } = hookStore();
  let steamAuth = {
    steamAuthMode: 'anonymous',
    isLoading: true,
    error: null,
    refreshSteamAuth: () => Promise.resolve()
  };

  const Card = make(
    CARD,
    'SteamIntegrationCard',
    withStubs(CARD, {
      React: { ...React, ...hooks },
      ...hooks,
      SectionHeaderActions: passThrough,
      SectionHeaderChip: passThrough,
      useTranslation: () => ({ t: (key) => key }),
      useSteamAuth: () => steamAuth,
      useSteamWebApiStatus: () => ({ status: null, loading: true, error: null }),
      useAccordionGroupItem: () => undefined
    })
  );

  const badgeTexts = () => {
    const accordion = draw(() =>
      Card({
        authMode: 'authenticated',
        mockMode: false,
        onError: () => undefined,
        onSuccess: () => undefined
      })
    );
    return textsIn(accordion.props.badge);
  };

  try {
    const loadingChips = badgeTexts();
    assert.ok(
      !loadingChips.includes(ANONYMOUS_KEY) && !loadingChips.includes(CONNECTED_KEY),
      `Steam auth chip must be omitted while isLoading is true, got: ${JSON.stringify(loadingChips)}`
    );

    steamAuth = { ...steamAuth, isLoading: false, steamAuthMode: 'anonymous' };
    assert.ok(badgeTexts().includes(ANONYMOUS_KEY));

    steamAuth = { ...steamAuth, isLoading: false, steamAuthMode: 'authenticated' };
    assert.ok(badgeTexts().includes(CONNECTED_KEY));
  } finally {
    unmount();
  }
});
