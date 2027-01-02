import type { CardFailedCheck, CardTestFile, CardTestRound, CardTestsView } from '../../../../../models/card-tests.model';

const empty: CardTestsView = {
  delivery: 'none', headSha: null,
  totals: { newTests: 0, filesWithNewTests: 0, tests: 0, testFiles: 0, coveredLines: 0, lines: 0 },
  files: [], rounds: [],
  develop: { state: 'not-integrated', branch: 'develop', repairCard: null, result: null, passed: null, failed: null,
    machine: null, durationSeconds: null, finishedAt: null, tipSha: null, failedChecks: [] },
  coverage: { measured: false, commit: null, measuredAt: null, olderThanChange: false, files: [] },
};

/** A view with the sums of its rows, as the server returns it. */
export function cardTests(overrides: Partial<CardTestsView> = {}): CardTestsView {
  const view = { ...empty, ...overrides };
  const sum = (values: number[]) => values.reduce((total, value) => total + value, 0);
  return {
    ...view,
    totals: {
      newTests: sum(view.files.map(file => file.newTests ?? 0)),
      filesWithNewTests: view.files.filter(file => file.newTests).length,
      tests: sum(view.files.map(file => file.tests.length)),
      testFiles: view.files.length,
      coveredLines: sum(view.coverage.files.map(file => file.coveredLines)),
      lines: sum(view.coverage.files.map(file => file.lines)),
    },
  };
}

function testFile(path: string, kind: CardTestFile['kind'], added: string[], earlier: string[]): CardTestFile {
  return {
    path, kind, state: 'ready', newTests: added.length,
    tests: [...earlier.map(name => ({ name, isNew: false })), ...added.map(name => ({ name, isNew: true }))]
      .map((test, index) => ({ ...test, line: 12 + index * 9 })),
  };
}

function round(number: number, overrides: Partial<CardTestRound>): CardTestRound {
  return { number, attemptId: `rev-${number}`, result: 'passed', passed: 11, failed: 0, machine: 'build-host-1',
    durationSeconds: 1_124, finishedAt: `2026-12-27T${10 + number * 3}:33:00`, failedChecks: [], ...overrides };
}

const failed = (name: string, repeat: CardFailedCheck['repeat']): CardFailedCheck => ({ name, command: 'dotnet test', repeat });

/** A delivered card with three rounds, tests of all four kinds and ten measured files. */
export function deliveredCardTests(): CardTestsView {
  return cardTests({
    delivery: 'ready', headSha: 'c'.repeat(40),
    files: [
      testFile('backend.Tests/CartEndpointTests.cs', 'server',
        ['Adds_an_item_to_an_empty_cart', 'Keeps_the_price_of_an_item', 'Refuses_a_negative_count'],
        ['Returns_the_cart_of_the_user', 'Answers_404_for_an_unknown_cart', 'Removes_an_item']),
      testFile('backend.Tests/CartStoreTests.cs', 'server', [], ['Writes_and_reads_a_cart', 'Keeps_two_carts_apart']),
      { path: 'backend.Tests/LegacyCartTests.cs', kind: 'server', state: 'deleted', newTests: 0, tests: [] },
      testFile('frontend/e2e/cart/cart-page.spec.ts', 'browser', ['opens the cart and removes an item'], []),
      testFile('frontend/src/app/features/cart/cart-list.spec.ts', 'interface',
        ['shows the sum of all items', 'says that the cart is empty'], ['shows one row for each item']),
      testFile('scripts/test_cart_export.py', 'scripts', ['test_writes_one_line_for_each_item'], []),
    ],
    rounds: [
      round(1, { result: 'test-failed', passed: 9, failed: 2, failedChecks: [
        failed('Shop.Tests.CartEndpointTests.Keeps_the_price_of_an_item', 'failed'),
        failed('Shop.Tests.ClockTests.Waits_for_the_next_minute', 'passed')] }),
      round(2, { result: 'red-elsewhere', passed: 10, failed: 1, machine: 'build-host-2', durationSeconds: 1_302, failedChecks: [
        failed('Shop.Tests.InvoiceTests.Prints_the_total', 'failed')] }),
      round(3, {}),
    ],
    develop: { ...empty.develop, state: 'checked', result: 'passed', passed: 34, failed: 0, machine: 'build-host-1',
      durationSeconds: 2_460, finishedAt: '2026-12-28T04:33:00', tipSha: 'd'.repeat(40) },
    coverage: {
      measured: true, commit: '1a2b3c4d'.repeat(5), measuredAt: '2026-12-27T02:10:00', olderThanChange: true,
      files: Array.from({ length: 10 }, (_, index) => ({
        path: index % 3 ? `backend/Features/Cart/CartPart${index + 1}.cs` : `frontend/src/app/features/cart/cart-part-${index + 1}.ts`,
        coveredLines: 60 + index * 20, lines: 240 - index * 4,
        coveredBranches: 4 + index, branches: index === 4 ? 0 : 16,
      })).sort((a, b) => b.lines - b.coveredLines - (a.lines - a.coveredLines)),
    },
  });
}
