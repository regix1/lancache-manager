import ts from 'typescript';
import { attributeOf, collectNodes } from './source-contracts.mjs';

// Classes that hide an element, with or without a breakpoint prefix (`sm:hidden`); a rebuilt
// wrapper leaves them out so what sits inside it is laid out at all.
const HIDING_CLASSES = new Set(['hidden', 'invisible', 'sr-only', 'opacity-0']);
const hides = (token) => HIDING_CLASSES.has(token.split(':').at(-1));

export const isTextPiece = (node) =>
  ts.isStringLiteral(node) ||
  ts.isNoSubstitutionTemplateLiteral(node) ||
  ts.isTemplateHead(node) ||
  ts.isTemplateMiddle(node) ||
  ts.isTemplateTail(node);

/**
 * Every class name the string and template pieces of `node` (itself included) can produce, each
 * once: for a `className` value, the classes any of its branches can draw.
 */
export const classNamesIn = (node) => {
  const pieces = [...(isTextPiece(node) ? [node] : []), ...collectNodes(node, isTextPiece)];
  return [...new Set(pieces.flatMap((piece) => piece.text.split(/\s+/)).filter(Boolean))];
};

/** The class names a JSX element's attribute `name` can carry; none when it is absent. */
export const classesOf = (sourceFile, element, name = 'className') => {
  const initializer = attributeOf(sourceFile, element, name)?.initializer;
  return initializer ? classNamesIn(initializer) : [];
};

/**
 * The class lists of the JSX elements around `element` in its own file, outermost first, without
 * the classes that hide an element.
 */
export const ancestorClasses = (sourceFile, element) => {
  const around = [];
  for (let node = element.parent; node; node = node.parent) {
    if (ts.isJsxElement(node) && node !== element) {
      around.unshift(classesOf(sourceFile, node).filter((token) => !hides(token)));
    }
  }
  return around;
};

/** HTML-escapes a value for an attribute of a rebuilt page. */
export const escape = (value) => value.replaceAll('&', '&amp;').replaceAll('"', '&quot;');
