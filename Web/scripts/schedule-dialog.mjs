import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, featureTree } from './component-tree.mjs';
import { ApiError, isUnansweredError } from './failure-attempt.mjs';
import { make, moduleUrl } from './transpile-module.mjs';

const t = (key) => key;

/** The shipped dialog `name` of `file`, drawn again after each step with the `props` as they are. */
export const mountDialog = async (file, name, props, bindings) => {
  const { hooks, draw, unmount } = hookStore();
  const { Root: Dialog, draw: drawFeatures } = await featureTree(
    file,
    name,
    {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      SAVE_TIMEOUT_MS: 30_000,
      // The shipped check on the ApiError class the tests throw.
      isUnansweredError,
      useConnectionLost: () => false,
      useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', { ...hooks, ApiError }),
      ...bindings
    },
    { '@/i18n': moduleUrl("export default { t: (key) => key, language: 'en' };") }
  );
  const render = () => draw(() => drawFeatures(Dialog(props)));
  const settle = async () => {
    for (let step = 0; step < 4; step += 1) {
      await turns(3);
      render();
    }
  };
  render();
  await settle();
  return {
    render,
    settle,
    unmount,
    press: async (label) => {
      buttonLabeled(render(), label).props.onClick();
      await settle();
    }
  };
};

/** The shipped custom schedule dialog, mounted with `props`. */
export const mountCustomSchedule = (props) =>
  mountDialog(
    'src/components/features/management/schedules/custom-schedule/CustomScheduleModal.tsx',
    'CustomScheduleModal',
    props,
    {
      // The time zone menu is not read here, and its few hundred rows take most of each draw.
      listZoneRegions: () => [],
      useReaderClock: () => ({ use24Hour: true, useLocalTimezone: false, useUtc: true })
    }
  );
