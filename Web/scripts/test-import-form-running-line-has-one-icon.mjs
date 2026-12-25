import assert from 'node:assert/strict';
import test from 'node:test';
import { AlertCircle, AlertTriangle, CheckCircle, Info, Loader2, X } from 'lucide-react';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { ofType } from './component-tree.mjs';
import { openImportForm } from './database-import-form.mjs';
import { make } from './transpile-module.mjs';

/** While an import runs, its line in the import form shows one icon: the spinner. */

test('the running line of the import form draws the spinner and no second icon', async () => {
  const form = await openImportForm(
    { onImportComplete: () => undefined },
    {
      Alert: make('src/components/ui/Alert.tsx', 'Alert', {
        React,
        AlertCircle,
        AlertTriangle,
        CheckCircle,
        Info,
        X
      }),
      LoadingSpinner: make('src/components/common/LoadingSpinner.tsx', 'LoadingSpinner', {
        React,
        Loader2
      })
    }
  );
  await form.check();
  await form.startImport();
  const running = ofType(form.drawOnce(), 'Alert')
    .map((element) => renderToStaticMarkup(element))
    .filter((markup) => markup.includes('initialization.importHistorical.importing'));
  assert.equal(running.length, 1, 'the form draws no running line');
  assert.equal(running[0].match(/<svg/g).length, 1, 'the running line has more than one icon');
  assert.match(running[0], /<div class="alert-icon"><svg[^>]*animate-spin/);
  form.unmount();
});
