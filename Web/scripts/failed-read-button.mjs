import React from 'react';
import { inert, retryOn, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

const FILE = 'src/components/ui/FailedReadButton.tsx';

/**
 * The shipped `FailedReadButton` for a test that draws one frame at a time. `chip` stands for its red
 * chip and `Tooltip` for the box around it, so a test can look for either; `expand(tree)` replaces the
 * button at the top of a drawn tree by what the button draws.
 */
export const failedReadButton = ({
  chip,
  Tooltip = inert('Tooltip'),
  useConnectionLost = () => false
}) => {
  const FailedReadButton = make(
    FILE,
    'FailedReadButton',
    withStubs(FILE, {
      React,
      useRetry: retryOn({
        useRef: (initial) => ({ current: initial }),
        useState: (initial) => [initial, () => undefined]
      }),
      useTranslation: () => ({ t: (key) => key }),
      useConnectionLost,
      SectionHeaderChip: chip,
      Tooltip
    })
  );
  const expand = (tree) => (tree?.type === FailedReadButton ? tree.type(tree.props) : tree);
  return { FailedReadButton, expand };
};
