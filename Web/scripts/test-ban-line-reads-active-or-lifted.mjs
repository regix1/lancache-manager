import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { mount } from './component-hooks.mjs';
import { appTranslator, compileToUrl } from './transpile-module.mjs';

// A ban lasts until an admin lifts it, so its line on the Prefill Sessions page reads Active or Lifted
// and names no end date, in every language.

const { BAN_LEVEL } = await import(await compileToUrl('../src/utils/statusVariant.ts'));

const END_DATE = '2020-02-01T08:00:00Z';
const LIFTED_AT = '2020-01-15T08:00:00Z';

/** The status word of `ban`'s line and all the text the line shows, in language `lng`. */
const banLine = (ban, lng) => {
  let status = null;
  const card = mount(
    'src/components/features/management/sections/PrefillSessionsSection.tsx',
    'BannedUserCard',
    {
      BAN_LEVEL,
      useTranslation: () => ({ t: appTranslator.getFixedT(lng) }),
      StatusDot: ({ label }) => {
        status = label;
        return null;
      },
      FormattedTimestamp: ({ timestamp }) => timestamp,
      Button: ({ children }) => React.createElement('button', null, children)
    }
  );
  const text = renderToStaticMarkup(
    card.draw({ ban, isAdmin: true, onLiftBan: () => undefined, isLifting: false })
  );
  card.unmount();
  return { status, text };
};

test('a ban line reads Active or Lifted and shows no end date', () => {
  const failures = [];
  for (const [lng, active, lifted] of [
    ['en', 'Active', 'Lifted'],
    ['zh', '活跃', '已解除']
  ]) {
    for (const [isActive, isLifted] of [
      [true, false],
      [false, true],
      [false, false]
    ]) {
      const { status, text } = banLine(
        {
          id: 1,
          username: 'banned-player',
          bannedAtUtc: '2020-01-01T08:00:00Z',
          expiresAtUtc: END_DATE,
          liftedAtUtc: isLifted ? LIFTED_AT : undefined,
          isActive,
          isLifted
        },
        lng
      );
      const name = `${lng}, isActive ${isActive}, isLifted ${isLifted}`;
      assert.ok(text.includes('banned-player'), `${name}: the line was not drawn`);
      assert.equal(text.includes(LIFTED_AT), isLifted, `${name}: the lift time`);
      const expected = isActive ? [active] : isLifted ? [lifted] : [active, lifted];
      if (!expected.includes(status)) failures.push(`${name}: the line reads "${status}"`);
      if (text.includes(END_DATE)) failures.push(`${name}: the line shows an end date`);
    }
  }
  assert.deepEqual(failures, []);
});
