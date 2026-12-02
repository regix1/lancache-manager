import assert from 'node:assert/strict';
import test from 'node:test';
import { serviceBadge } from './game-card.mjs';

/**
 * A cache-domains list can name Blizzard's service `blizzard-eu` or `battlenet`, and detection keeps
 * that name on the game. On Management > Game Detection such a card is still a Blizzard game, so its
 * service badge is the Blizzard one: the Blizzard color class and the "Blizzard" label.
 */

test('a Blizzard game under another service name draws the Blizzard badge', () => {
  const blizzard = serviceBadge('blizzard');
  const drawn = Object.fromEntries(
    ['blizzard-eu', 'battlenet'].map((service) => [service, serviceBadge(service)])
  );
  assert.deepEqual(drawn, { 'blizzard-eu': blizzard, battlenet: blizzard });
});
