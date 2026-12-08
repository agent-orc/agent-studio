// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getTemplateParserServices } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: { noEmptyControlFlow: 'Unexpected empty control flow block.' },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    const isEmpty = (contentStart, contentEnd) =>
      !!contentEnd && context.sourceCode.text.slice(contentStart.offset, contentEnd.offset).trim() === '';
    const report = (node) =>
      context.report({ messageId: 'noEmptyControlFlow', loc: parserServices.convertNodeSourceSpanToLoc(node.nameSpan) });
    return {
      'ForLoopBlockEmpty,IfBlockBranch'(node) {
        if (node.children.length === 0 || isEmpty(node.startSourceSpan.end, node.endSourceSpan?.start)) report(node);
      },
      ForLoopBlock(node) {
        // The main block span ends with the `}` before an `@empty` block, so step back over it.
        if (node.children.length === 0 || isEmpty(node.startSourceSpan.end, node.mainBlockSpan.end.moveBy(-1))) report(node);
      },
      SwitchBlock(node) {
        // A switch block without cases is pointless.
        if (node.groups.length === 0) {
          report(node);
          return;
        }
        for (const group of node.groups) {
          if (group.children.length === 0 || isEmpty(group.startSourceSpan.end, group.endSourceSpan?.start)) {
            if (group.cases.length > 0) report(group.cases[0]);
          }
        }
      },
    };
  },
});
