import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, inert, textsIn } from './component-tree.mjs';
import { mountSection } from './log-sources-section.mjs';
import { make } from './transpile-module.mjs';

const Alert = inert('Alert');
const DatasourceListItem = inert('DatasourceListItem');

const t = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);

const healthySource = {
  name: 'steam',
  cachePath: '/cache/steam',
  logsPath: '/logs/steam',
  cacheWritable: true,
  cacheDiskFull: false,
  logsWritable: true,
  logsDiskFull: false,
  enabled: true,
  canMapLogicalObjects: true,
  capabilityDenialReason: null,
  logsNotAnswering: false,
  nginxReopenRequirement: 'notRequired',
  nginxReopenCheckOnAction: false
};

const stalledSource = {
  name: 'epic',
  cachePath: '/cache/epic',
  logsPath: '/logs/epic',
  cacheWritable: true,
  cacheDiskFull: false,
  logsWritable: false,
  logsDiskFull: false,
  enabled: true,
  canMapLogicalObjects: false,
  capabilityDenialReason: null,
  logsNotAnswering: true,
  nginxReopenRequirement: 'notRequired',
  nginxReopenCheckOnAction: false
};

test('DatasourcesInfo and useDiskObjectCapability report management.datasources.logsNotAnswering only for a stalled row', async () => {
  const section = mountSection(true, {
    Alert,
    DatasourceListItem,
    useTranslation: () => ({ t }),
    useConfig: () => ({
      config: { dataSources: [healthySource, stalledSource] },
      refreshConfig: async () => undefined,
      updateConfig: () => undefined
    })
  });
  try {
    await section.settle();
    await section.answer(
      [section.reads[0]],
      [
        {
          datasource: 'steam',
          position: 10,
          totalLines: 10,
          totalLinesUnknown: false,
          logPath: '/logs/steam',
          enabled: true,
          sourceCount: 1
        },
        {
          datasource: 'epic',
          position: 0,
          totalLines: 0,
          totalLinesUnknown: true,
          logPath: '/logs/epic',
          enabled: true,
          sourceCount: 1
        }
      ]
    );

    const items = elementsIn(section.drawOnce()).filter(
      (element) => element.type === DatasourceListItem
    );
    const healthyItem = items.find((item) => item.props.name === 'steam');
    const stalledItem = items.find((item) => item.props.name === 'epic');
    assert.ok(healthyItem, 'healthy datasource row was not drawn');
    assert.ok(stalledItem, 'stalled datasource row was not drawn');

    const healthyWarnings = elementsIn(healthyItem).filter(
      (element) =>
        element.type === Alert &&
        element.props.color === 'warning' &&
        textsIn(element).some((text) => text.includes('management.datasources.logsNotAnswering'))
    );
    const stalledWarnings = elementsIn(stalledItem).filter(
      (element) =>
        element.type === Alert &&
        element.props.color === 'warning' &&
        textsIn(element).some((text) => text.includes('management.datasources.logsNotAnswering'))
    );

    assert.equal(healthyWarnings.length, 0, 'healthy row must not show logsNotAnswering alert');
    assert.equal(stalledWarnings.length, 1, 'stalled row must show one logsNotAnswering alert');
    assert.deepEqual(textsIn(stalledWarnings[0]), [
      'management.datasources.logsNotAnswering {"datasource":"epic"}'
    ]);
  } finally {
    section.unmount();
  }

  let configuredSources = [healthySource, stalledSource];
  const useDiskObjectCapability = make(
    'src/hooks/useDiskObjectCapability.ts',
    'useDiskObjectCapability',
    {
      useMemo: (compute) => compute(),
      useTranslation: () => ({ t }),
      useConfig: () => ({ config: { dataSources: configuredSources } })
    }
  );

  const withStalled = useDiskObjectCapability();
  assert.equal(withStalled.available, false);
  assert.equal(
    withStalled.denialMessage,
    'management.datasources.logsNotAnswering {"datasource":"epic"}'
  );

  configuredSources = [healthySource];
  const onlyHealthy = useDiskObjectCapability();
  assert.equal(onlyHealthy.available, true);
  assert.equal(onlyHealthy.denialMessage, '');
});
