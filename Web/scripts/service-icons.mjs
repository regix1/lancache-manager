import ts from 'typescript';
import { classesOf } from './class-names.mjs';
import { showing, showTab } from './tab-page.mjs';
import { collectNodes, parseSource, settle } from './transpile-module.mjs';

// The service icon a download carries, as the browser tests of the Dashboard Downloads card find
// it on screen.

// A Dashboard Downloads card row.
const DASHBOARD_ROWS = '.rdl-row';

/** The class list of each brand icon `ServiceIcon` draws, one list per service. */
export const SERVICE_ICON_CLASSES = (() => {
  const source = parseSource('src/components/common/ServiceIcon.tsx');
  return collectNodes(source, ts.isJsxSelfClosingElement)
    .map((element) => classesOf(source, element))
    .filter((classes) => classes.length > 0);
})();

/**
 * Runs in the page: each service icon drawn inside the elements `rows` match, as the index of its
 * class list in `iconClasses` (which service's icon it is), its width and height and the box it
 * sits in. The box is the outermost element around the icon that holds no text and draws its own
 * fill or edge, with its width, height and corner radius; `null` when the icon sits bare beside its
 * text.
 */
const serviceIconsIn = ({ rows, iconClasses }) =>
  [...globalThis.document.querySelectorAll(rows)].flatMap((row) =>
    [...row.querySelectorAll('svg')]
      .map((icon) => ({
        icon,
        service: iconClasses.findIndex((classes) =>
          classes.every((token) => icon.classList.contains(token))
        )
      }))
      .filter(({ icon, service }) => service >= 0 && icon.getBoundingClientRect().height > 0)
      .map(({ icon, service }) => {
        const size = icon.getBoundingClientRect();
        let box = null;
        for (
          let element = icon.parentElement;
          element && element !== row.parentElement && !element.textContent.trim();
          element = element.parentElement
        ) {
          const style = globalThis.getComputedStyle(element);
          const filled = !/rgba\(0, 0, 0, 0\)/.test(style.backgroundColor);
          const edged = parseFloat(style.borderTopWidth) > 0;
          if (filled || edged) {
            const drawn = element.getBoundingClientRect();
            box = {
              width: Math.round(drawn.width),
              height: Math.round(drawn.height),
              radius: style.borderTopLeftRadius
            };
          }
        }
        // The mark as drawn: the markup's own shape (its viewBox, else its width and height) fitted
        // whole into the drawn element, as an SVG does unless it is told to stretch. A box that
        // sizes the element only scales the mark; a row that presses it squeezes the mark too.
        const viewBox = icon.viewBox.baseVal;
        const asked =
          viewBox && viewBox.width > 0 && viewBox.height > 0
            ? { width: viewBox.width, height: viewBox.height }
            : {
                width: Number(icon.getAttribute('width')),
                height: Number(icon.getAttribute('height'))
              };
        const stretched = icon.getAttribute('preserveAspectRatio') === 'none';
        const scale = Math.min(size.width / asked.width, size.height / asked.height);
        const mark = stretched
          ? { width: size.width, height: size.height }
          : { width: asked.width * scale, height: asked.height * scale };
        // Drawn off its own markup's shape, or not at all: pressed by its row.
        const squeezed =
          mark.width <= 0 ||
          mark.height <= 0 ||
          Math.abs(mark.width - (mark.height * asked.width) / asked.height) > 0.5;
        return {
          service,
          squeezed,
          width: Math.round(size.width * 10) / 10,
          height: Math.round(size.height * 10) / 10,
          markWidth: Math.round(mark.width * 10) / 10,
          markHeight: Math.round(mark.height * 10) / 10,
          box
        };
      })
  );

/**
 * Shows the Dashboard of an open page and returns the service icons of its Downloads card rows, as
 * `serviceIconsIn` reads them.
 */
export const dashboardServiceIcons = async (page) => {
  await showTab(page, 'dashboard', showing(page, DASHBOARD_ROWS));
  await page.evaluate(settle);
  return page.evaluate(serviceIconsIn, {
    rows: DASHBOARD_ROWS,
    iconClasses: SERVICE_ICON_CLASSES
  });
};
