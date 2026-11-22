import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn, inert, textsIn, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * Management > Logs & Cache, Log sources. The section's first positions read raises the loading
 * skeleton. A newer read starts before it answers: the socket comes up after the section mounted
 * (a page reload), or a processing-complete push lands. Only the newest read writes the positions,
 * so while it waits the section keeps its skeleton up, and no row reads "position unknown". Once
 * the newest read answers, the rows show its positions.
 *
 * A read that fails is no different: a failure of a read a newer one replaced never reaches the
 * screen, so the skeleton stays up with no error box while the newer read waits, and only the
 * newest read's own failure fills the box, with the skeleton down.
 *
 * The shipped section runs on the shared hook store with its shipped reconnect and selection hooks,
 * each positions read held until the test answers it. Both triggers are run with the two reads
 * answering in both orders, each read answering or failing.
 */

const COMPONENT = 'src/components/features/management/datasources/DatasourcesInfo.tsx';
const RECONNECT = 'src/hooks/useReconnectRefetch.ts';
const SELECTION = 'src/hooks/useSelectionSet.ts';
const UNKNOWN = 'management.datasources.position.unknown';
const PROGRESS = 'management.datasources.position.progress';

const LoadingState = inert('LoadingState');
const ErrorBlock = inert('ErrorBlock');

const source = {
  name: 'default',
  cachePath: '/cache',
  logsPath: '/logs',
  cacheWritable: true,
  logsWritable: true,
  enabled: true
};

const positions = [
  {
    datasource: 'default',
    position: 400,
    totalLines: 1000,
    logPath: '/logs/access.log',
    enabled: true,
    sourceCount: 1
  }
];

const triggers = [
  {
    name: 'the socket comes up after the section mounted',
    connectedAtMount: false,
    start: (section) => {
      section.hub.isConnected = true;
    }
  },
  {
    name: 'a processing-complete push lands during the first read',
    connectedAtMount: true,
    start: (section) => section.hub.deliver('LogProcessingComplete', {})
  }
];

// The reads by when they started: 0 is the first read, 1 the newer one.
const orders = [
  [0, 1],
  [1, 0]
];

/**
 * The shipped Log sources section, expanded, for an admin, over one log source.
 *
 * @param {boolean} connectedAtMount Whether the socket is up when the section mounts.
 * @returns {object} The section's `heldPage` (its `reads` are the held positions reads), its `hub`,
 *   `screen()`, which draws it once and says what it shows, and `failure()`, which draws it once
 *   and returns the message its error box shows, or null when it shows none.
 */
const mountSection = (connectedAtMount) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  hub.isConnected = connectedAtMount;
  let section;
  const Section = make(
    COMPONENT,
    'DatasourcesManager',
    withStubs(COMPONENT, {
      React: { ...React, ...hooks },
      ...hooks,
      LoadingState,
      ErrorBlock,
      useTranslation: () => ({ t: (key) => key }),
      useConfig: () => ({
        config: { dataSources: [source] },
        refreshConfig: async () => undefined,
        updateConfig: () => undefined
      }),
      useDirectoryPermissionsContext: () => ({ checkingPermissions: false }),
      useSelectionSet: make(SELECTION, 'useSelectionSet', hooks),
      useHeldValue: (value) => value,
      useOperationBusy: () => false,
      useSectionExpanded: () => [true, () => undefined],
      useAccordionGroupItem: () => undefined,
      useSignalR: () => hub,
      useReconnectRefetch: make(RECONNECT, 'useReconnectRefetch', hooks),
      ApiService: {
        getLogPositions: (...args) => section.held('getLogPositions')(...args),
        getFetchOptions: (init) => init
      },
      API_BASE: '/api',
      // The reset-running read answers at once, so only the positions reads are held.
      fetch: async () => ({ ok: true, json: async () => ({ running: false }) }),
      setInterval: () => 0,
      clearInterval: () => undefined,
      getErrorMessage: (error) => error.message,
      formatCount: (value) => String(value),
      formatBytes: (value) => String(value),
      noAutofill: {}
    })
  );
  const drawOnce = () => draw(() => Section({ isAdmin: true, mockMode: false }));
  section = { ...heldPage(drawOnce, unmount), hub };
  section.screen = () => {
    const tree = drawOnce();
    const texts = textsIn(tree);
    return {
      skeleton: elementsIn(tree).some((element) => element.type === LoadingState),
      unknownRows: texts.filter((text) => text === UNKNOWN).length,
      positionRows: texts.filter((text) => text === PROGRESS).length
    };
  };
  section.failure = () =>
    elementsIn(drawOnce()).find((element) => element.type === ErrorBlock)?.props.message ?? null;
  return section;
};

test('the Log sources skeleton stays up until the newest positions read answers', async () => {
  for (const trigger of triggers) {
    for (const order of orders) {
      const label = `(${trigger.name}; ${order[0] === 0 ? 'first' : 'newer'} read answers first)`;
      const section = mountSection(trigger.connectedAtMount);
      try {
        await section.settle();
        assert.equal(section.reads.length, 1, `${label} the section sent no first positions read`);
        assert.equal(section.screen().skeleton, true, `${label} the first read raised no skeleton`);

        trigger.start(section);
        await section.settle();
        assert.equal(section.reads.length, 2, `${label} the section sent no newer positions read`);

        let newestAnswered = false;
        for (const read of order) {
          section.reads[read].resolve(positions);
          newestAnswered ||= read === 1;
          await section.settle();
          const shown = section.screen();
          if (newestAnswered) {
            assert.deepEqual(
              shown,
              { skeleton: false, unknownRows: 0, positionRows: 1 },
              `${label} after the newest read answered, the rows do not show its positions`
            );
          } else {
            assert.deepEqual(
              shown,
              { skeleton: true, unknownRows: 0, positionRows: 0 },
              `${label} the first read lowered the skeleton while the newer read was waiting, so the rows read "position unknown" until it answers`
            );
          }
        }
      } finally {
        section.unmount();
      }
    }
  }
});

// Each read's ending, by when it started: an answer, or a failure with its own message.
const failingEndings = [
  ['fails', 'answers'],
  ['answers', 'fails'],
  ['fails', 'fails']
];
const messageOf = (read) => `positions read ${read} failed`;

test('a failed Log sources read shows its error only when it is the newest read', async () => {
  for (const trigger of triggers) {
    for (const order of orders) {
      for (const endings of failingEndings) {
        const label = `(${trigger.name}; ${order[0] === 0 ? 'first' : 'newer'} read ends first; first read ${endings[0]}, newer read ${endings[1]})`;
        const section = mountSection(trigger.connectedAtMount);
        try {
          await section.settle();
          trigger.start(section);
          await section.settle();
          assert.equal(
            section.reads.length,
            2,
            `${label} the section sent no newer positions read`
          );

          let newestEnded = false;
          for (const read of order) {
            if (endings[read] === 'fails') section.reads[read].reject(new Error(messageOf(read)));
            else section.reads[read].resolve(positions);
            newestEnded ||= read === 1;
            await section.settle();
            const shown = { skeleton: section.screen().skeleton, failure: section.failure() };
            if (!newestEnded) {
              assert.deepEqual(
                shown,
                { skeleton: true, failure: null },
                `${label} the replaced first read's ending reached the screen while the newer read was waiting`
              );
            } else if (endings[1] === 'fails') {
              assert.deepEqual(
                shown,
                { skeleton: false, failure: messageOf(1) },
                `${label} after the newest read failed, the error box does not show its failure with the skeleton down`
              );
            } else {
              assert.deepEqual(
                shown,
                { skeleton: false, failure: null },
                `${label} after the newest read answered, an error box still shows`
              );
            }
          }
        } finally {
          section.unmount();
        }
      }
    }
  }
});

test('a replaced refresh that fails leaves the screen to the newest refresh', async () => {
  // The first read, then two pushes: the first refresh is replaced by the second before it fails.
  for (const firstEnding of ['answers', 'fails']) {
    const label = `(first read ${firstEnding})`;
    const section = mountSection(true);
    try {
      await section.settle();
      section.hub.deliver('LogProcessingComplete', {});
      await section.settle();
      section.hub.deliver('LogProcessingComplete', {});
      await section.settle();
      assert.equal(section.reads.length, 3, `${label} the two pushes did not send two refreshes`);

      section.reads[1].reject(new Error(messageOf(1)));
      await section.settle();
      assert.deepEqual(
        { skeleton: section.screen().skeleton, failure: section.failure() },
        { skeleton: true, failure: null },
        `${label} the replaced refresh's failure reached the screen while the newest refresh was waiting`
      );

      if (firstEnding === 'fails') section.reads[0].reject(new Error(messageOf(0)));
      else section.reads[0].resolve(positions);
      section.reads[2].resolve(positions);
      await section.settle();
      assert.deepEqual(
        {
          ...section.screen(),
          failure: section.failure()
        },
        { skeleton: false, unknownRows: 0, positionRows: 1, failure: null },
        `${label} after the newest refresh answered, the rows do not show its positions`
      );
    } finally {
      section.unmount();
    }
  }
});
