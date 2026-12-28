// The frontend lint steps. `npm run lint` runs every step and blocks a
// delivery (commands.lint); `npm run lint:<group>` runs one group.
const uiPaths = ['projects/studio-ui', 'projects/studio-ui-catalogue/src'];
const appStyles = 'src/**/*.scss';
const uiStyles = ['projects/studio-ui/**/*.scss', 'projects/studio-ui-catalogue/**/*.scss'];

export function lintSteps(scope = 'all') {
  const sourcePaths = scope === 'ui' ? uiPaths : ['src', 'projects/studio-ui', 'projects/studio-ui-catalogue'];
  const stylePaths = scope === 'ui' ? uiStyles : scope === 'scss' ? [appStyles] : [appStyles, ...uiStyles];
  return [
    {
      name: 'configuration-inventory',
      groups: ['configuration'],
      args: ['../tools/configuration-inventory/generate.mjs', '--check'],
    },
    {
      name: 'configuration-inventory-tests',
      groups: ['configuration'],
      args: ['--test', '../tools/configuration-inventory/cells.test.mjs'],
    },
    { name: 'oxlint', groups: ['ts', 'ui'], args: ['node_modules/oxlint/bin/oxlint', ...sourcePaths] },
    { name: 'angular-templates', groups: ['templates', 'ui'], args: ['scripts/lint/template-lint/cli.mjs', ...sourcePaths] },
    { name: 'lint-parity', groups: ['parity'], args: ['--test', 'scripts/lint/parity/lint-parity.test.mjs'] },
    { name: 'stylelint', groups: ['scss', 'ui'], args: ['node_modules/stylelint/bin/stylelint.mjs', ...stylePaths] },
    { name: 'component-size', groups: ['components'], args: ['scripts/check-component-size.mjs'] },
    { name: 'unused-code', groups: ['unused'], args: ['scripts/lint/check-unused-code.mjs'] },
    { name: 'status-chips', groups: ['structure'], args: ['scripts/check-status-chips.mjs'] },
    { name: 'component-folders', groups: ['structure'], args: ['scripts/check-component-folders.mjs'] },
    { name: 'lane-strings', groups: ['structure'], args: ['scripts/check-lane-strings.mjs'] },
    { name: 'emoji', groups: ['structure'], args: ['scripts/check-emoji.mjs'] },
    { name: 'start-tests', groups: ['structure'], args: ['scripts/check-start-tests.mjs'] },
    { name: 'disclosure-markers', groups: ['structure'], args: ['scripts/check-disclosure-markers.mjs'] },
    { name: 'segmented-controls', groups: ['structure'], args: ['scripts/check-segmented-controls.mjs'] },
    { name: 'import-graph', groups: ['structure'], args: ['scripts/check-import-graph.mjs'] },
    {
      name: 'structure-tests',
      groups: ['structure'],
      args: [
        '--test',
        'scripts/check-status-chips.test.mjs',
        'scripts/check-emoji.test.mjs',
        'scripts/check-start-tests.test.mjs',
        'scripts/check-explicit-locales.test.mjs',
        'scripts/check-disclosure-markers.test.mjs',
        'scripts/check-segmented-controls.test.mjs',
        'scripts/check-import-graph.test.mjs',
        'scripts/serve-prebuilt-frontend.test.mjs',
        'scripts/ngsw-navigation-urls.test.mjs',
        'scripts/task-header-slots.test.mjs',
        'scripts/windows-tracked-paths.test.mjs',
      ],
    },
    { name: 'style-tokens', groups: ['tokens', 'ui'], args: ['scripts/check-style-tokens.mjs'] },
    { name: 'style-token-tests', groups: ['tokens'], args: ['--test', 'scripts/check-style-tokens.test.mjs'] },
    { name: 'ui-library', groups: ['ui'], args: ['scripts/check-ui-library.mjs'] },
    { name: 'ui-library-tests', groups: ['ui'], args: ['--test', 'scripts/check-ui-library.test.mjs'] },
    { name: 'design-rules', groups: ['design'], args: ['scripts/check-design-rules.mjs'] },
    { name: 'design-rule-tests', groups: ['design'], args: ['--test', 'scripts/check-design-rules.test.mjs'] },
  ];
}
