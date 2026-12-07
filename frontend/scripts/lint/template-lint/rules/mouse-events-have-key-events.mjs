// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getDomElements, getTemplateParserServices, toPattern } from '../rule-utils.mjs';

const STYLE_GUIDE_LINK = 'https://www.w3.org/WAI/WCAG21/Understanding/keyboard';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: {
      mouseEventsHaveKeyEvents: `\`{{mouseEvent}}\` must be accompanied by \`{{keyEvent}}\` for accessibility (${STYLE_GUIDE_LINK})`,
    },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    const domElementsPattern = toPattern([...getDomElements()]);
    const eventPairs = [
      ['blur', 'mouseout'],
      ['focus', 'mouseover'],
    ];
    return Object.fromEntries(
      eventPairs.map(([keyEvent, mouseEvent]) => [
        `Element[name=${domElementsPattern}]:has(BoundEvent[name='${mouseEvent}']):not(:has(BoundEvent[name='${keyEvent}']))`,
        ({ sourceSpan }) => {
          context.report({
            loc: parserServices.convertNodeSourceSpanToLoc(sourceSpan),
            messageId: 'mouseEventsHaveKeyEvents',
            data: { keyEvent, mouseEvent },
          });
        },
      ]),
    );
  },
});
