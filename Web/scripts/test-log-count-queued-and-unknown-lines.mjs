import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, turn } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, inert, ofType, textsIn } from './component-tree.mjs';
import { mountSection } from './log-sources-section.mjs';
import {
  countsRow,
  heldTimers,
  logRemovalManagerOn,
  mountLogRemoval,
  readSentOn
} from './removal-managers.mjs';
import { make } from './transpile-module.mjs';

const VARIANT_BY_STATUS = make('src/utils/statusVariant.ts', 'VARIANT_BY_STATUS', {});
const Badge = inert('Badge');
const DatasourceListItem = inert('DatasourceListItem');
const LoadingState = inert('LoadingState');
const EmptyState = inert('EmptyState');
const ErrorBlock = inert('ErrorBlock');
const SectionErrorChip = inert('SectionErrorChip');

test('LogRemovalManager renders only the Queued badge from statusVariant when counts are queued', async () => {
  const { hooks, draw, unmount } = hookStore();
  const Manager = logRemovalManagerOn(hooks, heldTimers(), {
    Badge,
    DatasourceListItem,
    LoadingState,
    EmptyState,
    ErrorBlock,
    SectionErrorChip,
    VARIANT_BY_STATUS,
    ApiService: {
      getServiceLogCountsByDatasource: async () => [
        {
          datasource: 'alpha',
          logsPath: '/logs/alpha',
          logsWritable: true,
          logsDiskFull: false,
          enabled: true,
          countFailed: false,
          countQueued: true,
          serviceCounts: {},
          unreadableLogs: []
        }
      ]
    }
  });

  const render = () =>
    draw(() => Manager({ authMode: 'authenticated', mockMode: false, onError: () => undefined }));
  try {
    render();
    for (let i = 0; i < 4; i++) {
      await turn();
    }
    const tree = render();
    const elements = elementsIn(tree);
    assert.equal(
      elements.some((el) => el.type === LoadingState),
      false,
      'spinner stayed visible on queued counts'
    );
    assert.equal(
      elements.some((el) => el.type === EmptyState),
      false,
      'empty state rendered for queued counts'
    );
    assert.equal(
      elements.some((el) => el.type === ErrorBlock),
      false,
      'error block rendered for queued counts'
    );
    assert.equal(
      elements.some((el) => el.type === SectionErrorChip),
      false,
      'error chip rendered for queued counts'
    );

    const row = elements.find((el) => el.type === DatasourceListItem);
    assert.ok(row, 'datasource row was not rendered for queued counts');
    assert.equal(
      row.props.statusBadge,
      undefined,
      'queued row should not duplicate text in statusBadge'
    );
    assert.equal(
      row.props.children,
      null,
      'queued row should render only the badge with no expanded alert'
    );

    const badges = elementsIn(row.props.statusIcons).filter((el) => el.type === Badge);
    assert.equal(badges.length, 1, 'expected one Queued badge in statusIcons');
    assert.equal(badges[0].props.variant, VARIANT_BY_STATUS.queued);
    assert.deepEqual(textsIn(badges[0]), ['status.words.queued']);
  } finally {
    unmount();
  }
});

test('LogRemovalManager names the logs a count left out, also while the next count is queued', async () => {
  for (const [serviceCounts, services] of [
    [{ steam: 1200 }, 1],
    [{}, 0]
  ]) {
    const card = mountLogRemoval({
      useTranslation: () => ({
        t: (key, values) => (values?.logs ? `${key}: ${values.logs} (${values.count})` : key)
      })
    });
    const shown = () => {
      const tree = card.drawOnce();
      const body = ofType(tree, 'DatasourceListItem')[0]?.props.children;
      return {
        warnings: ofType(body, 'Alert')
          .filter((alert) => alert.props.color === 'warning')
          .flatMap(textsIn),
        services: ofType(body, 'ServiceRow').length,
        saysNoEntries: textsIn(body).includes('management.logRemoval.noEntriesForDatasource'),
        saysNothingFound: ofType(tree, 'EmptyState').length > 0
      };
    };
    const expected = {
      warnings: [
        'management.logRemoval.errors.unreadLogs: access.log.1, steam-access.log.2.gz (2)'
      ],
      services,
      saysNoEntries: false,
      saysNothingFound: false
    };
    try {
      await card.settle();
      await card.answer(
        [card.reads[0]],
        [
          {
            ...countsRow(false),
            serviceCounts,
            unreadableLogs: ['access.log.1', 'steam-access.log.2.gz']
          }
        ]
      );
      assert.deepEqual(shown(), expected, `counted with ${services} service(s)`);

      const queuedRead = await readSentOn(card, 'ServiceCountsChanged');
      await card.answer([queuedRead], [countsRow(true)]);
      assert.deepEqual(shown(), expected, `queued after ${services} service(s)`);
    } finally {
      card.unmount();
    }
  }
});

test('DatasourcesInfo shows Unknown and keeps Process enabled when totalLinesUnknown is true', async () => {
  const Button = inert('Button');
  const section = mountSection(true, { Button });
  try {
    await section.settle();
    assert.equal(section.reads.length, 1);
    section.reads[0].resolve([
      {
        datasource: 'default',
        position: 0,
        totalLines: 0,
        totalLinesUnknown: true,
        logPath: '/logs',
        enabled: true,
        sourceCount: 1
      }
    ]);
    await section.settle();

    const unknownTree = section.drawOnce();
    const unknownTexts = textsIn(unknownTree);
    assert.ok(
      unknownTexts.includes('management.datasources.position.unknown'),
      'unfinished first-run line count should display unknown instead of noData'
    );
    assert.equal(
      unknownTexts.includes('management.datasources.position.noData'),
      false,
      'unfinished first-run line count must not display noData'
    );
    const processButtonWhenUnknown = buttonLabeled(unknownTree, 'common.process');
    assert.ok(processButtonWhenUnknown, 'Process button not found');
    assert.equal(
      processButtonWhenUnknown.props.disabled,
      false,
      'Process button must stay enabled when totalLinesUnknown is true'
    );

    // Trigger a refresh that confirms 0 lines finished counting: Process disables and noData shows.
    section.hub.deliver('LogProcessingComplete', {});
    await section.settle();
    assert.equal(section.reads.length, 2);
    section.reads[1].resolve([
      {
        datasource: 'default',
        position: 0,
        totalLines: 0,
        totalLinesUnknown: false,
        logPath: '/logs',
        enabled: true,
        sourceCount: 1
      }
    ]);
    await section.settle();

    const emptyTree = section.drawOnce();
    assert.ok(
      textsIn(emptyTree).includes('management.datasources.position.noData'),
      'confirmed 0-line datasource should display noData'
    );
    const processButtonWhenEmpty = buttonLabeled(emptyTree, 'common.process');
    assert.ok(processButtonWhenEmpty, 'Process button not found');
    assert.equal(
      processButtonWhenEmpty.props.disabled,
      true,
      'Process button should stay disabled when totalLines is confirmed 0'
    );
  } finally {
    section.unmount();
  }
});

test('DatasourcesInfo turns Process off while the server runs a log position reset', async () => {
  const Button = inert('Button');
  for (const running of [true, false]) {
    const section = mountSection(true, {
      Button,
      fetch: async () => ({ ok: true, json: async () => ({ running }) })
    });
    try {
      await section.settle();
      section.reads[0].resolve([
        {
          datasource: 'default',
          position: 1,
          totalLines: 5,
          logPath: '/logs',
          enabled: true,
          sourceCount: 1
        }
      ]);
      await section.settle();
      const processButton = buttonLabeled(section.drawOnce(), 'common.process');
      assert.ok(processButton, 'Process button not found');
      assert.equal(processButton.props.disabled, running);
    } finally {
      section.unmount();
    }
  }
});
