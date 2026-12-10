import assert from 'node:assert/strict';
import test from 'node:test';
import {
  elements,
  historyQuery,
  makeStrip,
  notice,
  NOTIFICATION_TITLE_KEYS,
  renderHistory,
  renderItem,
  textOf
} from './status-word-mounts.mjs';
import { appTranslator } from './transpile-module.mjs';

const SHARED_WORDS = {
  en: {
    queued: 'Queued',
    running: 'Running',
    completed: 'Completed',
    failed: 'Failed',
    canceled: 'Canceled',
    canceling: 'Canceling',
    stalled: 'Stalled',
    unknown: 'Unknown'
  },
  zh: {
    queued: '已排队',
    running: '运行中',
    completed: '已完成',
    failed: '失败',
    canceled: '已取消',
    canceling: '取消中',
    stalled: '已停滞',
    unknown: '未知'
  }
};

const OWN_WORDS = {
  en: {
    skipped: 'Skipped',
    repairing: 'Repairing'
  },
  zh: {
    skipped: '已跳过',
    repairing: '修复中'
  }
};

test('shared status.words keys resolve to the fixed English and Chinese words', () => {
  for (const lang of ['en', 'zh']) {
    const t = appTranslator.getFixedT(lang);
    for (const [key, expected] of Object.entries(SHARED_WORDS[lang])) {
      assert.equal(t(`status.words.${key}`), expected, `${lang}: status.words.${key}`);
    }
  }
});

test('notification card draws shared status words in English and Chinese', () => {
  for (const lang of ['en', 'zh']) {
    const t = appTranslator.getFixedT(lang);
    const translations = { useTranslation: () => ({ t }) };

    const queuedCard = renderItem(
      {
        ...notice('queued'),
        type: 'cache_file_count',
        status: 'queued',
        details: { operationId: 'queued' }
      },
      false,
      false,
      undefined,
      undefined,
      {},
      translations
    );
    const queuedLabel = elements(queuedCard).find(
      (node) => node.type === 'span' && node.props?.className?.includes('notification-card__icon')
    );
    assert.equal(textOf(queuedLabel), SHARED_WORDS[lang].queued, `${lang}: queued card label`);

    for (const [status, expected] of [
      ['running', SHARED_WORDS[lang].running],
      ['canceling', SHARED_WORDS[lang].canceling],
      ['repairing', OWN_WORDS[lang].repairing]
    ]) {
      const row = renderItem(
        {
          ...notice(`silent-${status}`),
          controlOnly: true,
          status,
          details: { operationId: `silent-${status}` }
        },
        false,
        false,
        undefined,
        undefined,
        {},
        translations
      );
      const statusNode = elements(row).find((node) => node.props?.role === 'status');
      assert.equal(textOf(statusNode), expected, `${lang}: silent row ${status}`);
    }

    const queuedRow = renderItem(
      {
        ...notice('silent-queued'),
        controlOnly: true,
        status: 'queued',
        message: 'Waiting for Cache File Scan',
        details: { operationId: 'silent-queued' }
      },
      false,
      false,
      undefined,
      undefined,
      {},
      translations
    );
    const queuedRowStatus = elements(queuedRow).find((node) => node.props?.role === 'status');
    assert.equal(
      textOf(queuedRowStatus),
      t('common.notifications.backgroundTaskQueuedDetail', {
        status: SHARED_WORDS[lang].queued,
        message: 'Waiting for Cache File Scan'
      }),
      `${lang}: queued silent row`
    );
  }
});

test('condensed strip speaks shared status words in English and Chinese', () => {
  const cases = [
    ['queued', (lang) => SHARED_WORDS[lang].queued],
    ['running', (lang) => SHARED_WORDS[lang].running],
    ['canceling', (lang) => SHARED_WORDS[lang].canceling],
    ['completed', (lang) => SHARED_WORDS[lang].completed],
    ['failed', (lang) => SHARED_WORDS[lang].failed],
    ['canceled', (lang) => SHARED_WORDS[lang].canceled],
    ['skipped', (lang) => OWN_WORDS[lang].skipped],
    ['repairing', (lang) => OWN_WORDS[lang].repairing]
  ];

  for (const lang of ['en', 'zh']) {
    const t = appTranslator.getFixedT(lang);
    const title = t(NOTIFICATION_TITLE_KEYS.game_removal);

    for (const [status, expectedWord] of cases) {
      const strip = makeStrip(false, {
        NOTIFICATION_TITLE_KEYS,
        useTranslation: () => ({ t })
      });
      const before = status === 'running' ? 'queued' : 'running';
      const base = { ...notice('strip'), type: 'game_removal', details: { operationId: 'strip' } };
      strip.props.segments = [
        { key: 'game_removal', notification: { ...base, status: before }, variant: 'info' }
      ];
      strip.start();
      strip.render({
        ...strip.props,
        segments: [{ key: 'game_removal', notification: { ...base, status }, variant: 'info' }]
      });
      strip.flushPassive();
      const live = elements(strip.tree).find((node) => node.props?.className === 'sr-only');
      assert.equal(
        textOf(live),
        t('common.notifications.condensedLive', { title, status: expectedWord(lang) }),
        `${lang}: strip speaks ${status}`
      );
      strip.dispose();
    }
  }
});

test('schedule history badges and status filter use shared words in English and Chinese', () => {
  const startedAt = '2026-12-08T10:00:00Z';
  const completedAt = '2026-12-08T10:01:00Z';
  const statuses = ['completed', 'failed', 'canceled', 'skipped'];
  const response = {
    items: statuses.map((status, index) => ({
      id: index + 1,
      operationId: `hist-${status}`,
      serviceKey: 'gameDetection',
      status,
      trigger: 'scheduled',
      actorKind: 'server',
      startedAt,
      completedAt,
      workerStarted: true
    })),
    page: 1,
    pageSize: 20,
    totalCount: statuses.length,
    totalPages: 1
  };

  for (const lang of ['en', 'zh']) {
    const expected = {
      completed: SHARED_WORDS[lang].completed,
      failed: SHARED_WORDS[lang].failed,
      canceled: SHARED_WORDS[lang].canceled,
      skipped: OWN_WORDS[lang].skipped
    };
    const { capture } = renderHistory(response, historyQuery(), new Set(), lang);
    assert.deepEqual(
      capture.badges.map((badgeProps) => ({
        text: badgeProps.children,
        ariaLabel: badgeProps.ariaLabel
      })),
      statuses.map((status) => ({
        text: expected[status],
        ariaLabel: expected[status]
      })),
      `${lang}: schedule history badges`
    );

    const statusFilterOptions = new Map(
      capture.dropdowns[1].options.map((option) => [option.value, option.label])
    );
    for (const status of statuses) {
      assert.equal(
        statusFilterOptions.get(status),
        expected[status],
        `${lang}: schedule history filter option ${status}`
      );
    }
  }
});
