// Finds inline `@Component({ template })` templates in TypeScript files the
// way angular-eslint's `extract-inline-html` processor did (angular-eslint
// 21.3.1, MIT License), so their findings map back to the same lines.
import path from 'node:path';

import ts from 'typescript';

const LIKELY_SUFFIXES = ['.component.ts', '.page.ts', '.dialog.ts', '.modal.ts', '.popover.ts', '.bottomsheet.ts', '.snackbar.ts'];

function isFileLikelyToContainComponentDeclarations(text, filename) {
  return LIKELY_SUFFIXES.some((suffix) => filename.endsWith(suffix)) || (text.includes('Component') && text.includes('@angular/core'));
}

/**
 * @returns {Array<{ text: string, filename: string, start: { line: number, character: number } }>}
 *   one entry per inline template; `start` is the 0-based position of the opening quote
 */
export function extractInlineTemplates(text, filename) {
  // A `template` property needs the bare identifier in the text (`templateUrl`
  // does not count); skip the TypeScript parse otherwise.
  if (!/\btemplate\b/.test(text) || !isFileLikelyToContainComponentDeclarations(text, filename)) return [];
  let sourceFile;
  try {
    sourceFile = ts.createSourceFile(filename, text, ts.ScriptTarget.Latest, true);
  } catch {
    return [];
  }
  const templates = [];
  let id = 0;
  for (const classDeclaration of getClassDeclarations(sourceFile)) {
    for (const decorator of ts.getDecorators(classDeclaration) ?? []) {
      const call = decorator.expression;
      if (!ts.isCallExpression(call) || !ts.isIdentifier(call.expression) || call.expression.text !== 'Component') continue;
      if (call.arguments.length !== 1 || !ts.isObjectLiteralExpression(call.arguments[0])) continue;
      const { properties } = call.arguments[0];
      const named = (name) => properties.find((property) => property && property.name && property.name.getText() === name);
      // Components with `templateUrl` are linted through their .html file.
      const templateProperty = named('template');
      if (named('templateUrl') || !templateProperty || !ts.isPropertyAssignment(templateProperty)) continue;
      const initializer = templateProperty.initializer;
      let templateText;
      if (ts.isNoSubstitutionTemplateLiteral(initializer)) templateText = initializer.rawText;
      // The text includes the backticks.
      if (ts.isTemplateExpression(initializer)) templateText = initializer.getText().slice(1, -1);
      if (ts.isStringLiteral(initializer)) templateText = initializer.text;
      if (!templateText) continue;
      templates.push({
        text: templateText,
        filename: `inline-template-${path.basename(filename)}-${++id}.component.html`,
        start: sourceFile.getLineAndCharacterOfPosition(initializer.getStart()),
      });
    }
  }
  return templates;
}

/** Maps a message of an inline template back onto the TypeScript file. */
export function mapInlineMessage(message, start) {
  const mapped = { ...message };
  // The first template line starts after the opening quote.
  if (mapped.line === 1) mapped.column += start.character + 1;
  if (mapped.endLine === 1) mapped.endColumn += start.character + 1;
  mapped.line += start.line;
  if (mapped.endLine !== undefined) mapped.endLine += start.line;
  return mapped;
}

function getClassDeclarations(sourceFile) {
  const classDeclarations = [];
  const visit = (node) => {
    if (ts.isClassDeclaration(node)) {
      classDeclarations.push(node);
      return;
    }
    // Classes can be nested, e.g. in test files. Skip tokens, JSDoc, type
    // nodes and declarations that cannot contain classes.
    if (node.kind < ts.SyntaxKind.FirstNode || node.kind > ts.SyntaxKind.FirstJSDocNode) return;
    if (node.kind >= ts.SyntaxKind.TypePredicate && node.kind <= ts.SyntaxKind.ImportType) return;
    switch (node.kind) {
      case ts.SyntaxKind.InterfaceDeclaration:
      case ts.SyntaxKind.EnumDeclaration:
      case ts.SyntaxKind.ImportEqualsDeclaration:
      case ts.SyntaxKind.ImportDeclaration:
      case ts.SyntaxKind.ImportClause:
        return;
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);
  return classDeclarations;
}
