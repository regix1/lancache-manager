import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { repository, sourceProgram } from './source-contracts.mjs';

// Every removal start in `ApiService` is answered with the server's `OperationStartResponse`
// (`Web/src/types.ts`; the controllers' `ProducesResponseType(typeof(OperationStartResponse))`),
// whose `status` says whether the request started the work, joined the same running operation,
// was parked in the wait queue, or was skipped. A caller that reads that answer must be able to
// compare its `status` with each of those words, so the status a removal start declares holds all
// of them. A method that declares only the operation lifecycle status rejects a comparison with
// 'started' or 'alreadyRunning', which the start does answer. The datasource log removal may also
// answer with `LogRemovalStartResponse`, so a wider declared status still passes.

const API_SERVICE = path.join(repository, 'Web/src/services/api.service.ts');
// A caller file, never written to disk: the program reads it from memory beside the service.
const CALLER = path.join(repository, 'Web/src/services/removal-start-caller.ts');

/** The static `ApiService` methods whose name starts a removal: `remove...`. */
const removalStarts = (sourceFile) => {
  const names = [];
  const visit = (node) => {
    if (
      ts.isMethodDeclaration(node) &&
      node.modifiers?.some((modifier) => modifier.kind === ts.SyntaxKind.StaticKeyword) &&
      /^remove/.test(node.name.getText(sourceFile))
    ) {
      names.push(node.name.getText(sourceFile));
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);
  return names;
};

test('every removal start in ApiService declares the status words its start answer carries', () => {
  const probe = sourceProgram([
    { file: CALLER, text: "export { default as ApiService } from '@services/api.service';\n" }
  ]);
  const checker = probe.getTypeChecker();
  const service = probe
    .getSourceFiles()
    .find((sourceFile) => path.resolve(sourceFile.fileName) === API_SERVICE)
    .statements.find(
      (statement) => ts.isClassDeclaration(statement) && statement.name?.text === 'ApiService'
    );
  const serviceType = checker.getTypeOfSymbolAtLocation(
    checker.getSymbolAtLocation(service.name),
    service
  );
  // A removal start is a `remove...` method whose answer carries an operation id and a status.
  const members = removalStarts(service.getSourceFile()).filter((name) => {
    const method = serviceType.getProperty(name);
    const signature = checker.getTypeOfSymbolAtLocation(method, service).getCallSignatures()[0];
    const answer = checker.getAwaitedType(checker.getReturnTypeOfSignature(signature));
    return answer?.getProperty('operationId') && answer.getProperty('status');
  });
  assert.ok(
    members.length > 0,
    'found no removal start in ApiService, so the rule below checked nothing'
  );

  const lines = [
    "import ApiService from '@services/api.service';",
    "import type { OperationStartResponse } from '@/types';",
    'type Started<K extends keyof typeof ApiService> =',
    '  Awaited<ReturnType<Extract<(typeof ApiService)[K], (...args: never[]) => unknown>>> extends {',
    '    status?: infer S;',
    '  }',
    '    ? NonNullable<S>',
    '    : never;',
    'type Holds<Declared> = [OperationStartResponse["status"]] extends [Declared] ? true : false;',
    ...members.map((name) => `export const ${name}Answers: Holds<Started<'${name}'>> = true;`)
  ];
  const program = sourceProgram([{ file: CALLER, text: lines.join('\n') }]);
  const caller = program.getSourceFile(CALLER);
  const wrong = program.getSemanticDiagnostics(caller).map((diagnostic) => {
    const line = caller.getLineAndCharacterOfPosition(diagnostic.start).line;
    const member = members.find((name) => lines[line].includes(`${name}Answers`));
    return `${member ?? lines[line]}: ${ts.flattenDiagnosticMessageText(diagnostic.messageText, ' ')}`;
  });
  assert.deepEqual(
    wrong,
    [],
    `removal starts whose declared status lacks words OperationStartResponse['status'] answers ` +
      `(checked: ${members.join(', ')})`
  );
});
