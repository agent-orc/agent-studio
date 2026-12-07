---
{"schemaVersion":1,"id":"self-check-before-delivery","version":"1.0.0","heading":"Check your own diff before you deliver","appliesTo":{"cli":["*"],"mode":["coding"]}}
---
A review that blocks costs a whole new coding round: 140 model calls and 14.5 million tokens in the median of the night of 27 November. 41 of the 45 such rounds came from the code-quality aspect, and the author could have caught about 60 percent of them (research card AGT-4384). The reviewer blocks for a regression, a broken type, a dropped error path, an obvious bug visible in the diff, a second implementation beside one that already exists, central behaviour that is a placeholder or not wired, a required branch that is dead, a half-finished change. What it found that night: wrong behaviour (32 findings), error handling and robustness (20), a test procedure that tests the wrong thing (4), an operations instruction that does not run as written (3).

Before you deliver, read your whole diff once against the base it will be merged into and answer for yourself, with the line as evidence:

1. Normal path: is the new behaviour reachable from the entry point the card names, and does every reader accept what its writer produces (status names, formats, defaults)?
2. Error path around each durable step (write a file, change a state, take or release a lease, send a result): what happens when the step before it fails, when the step itself fails, when it is repeated after a restart? Nothing may stay half done or be confirmed before it happened.
3. Compatibility: do records written before your change still load, and does a replay of an old event give the same result?
4. Tests: does each new test fail without your change, and does it exercise the real path instead of a copy of the logic?
5. Instructions you wrote for people or scripts: run each command once as written.
6. Nothing half-finished, nothing unused, no second implementation of something the changed files already have.
7. Neighbouring tests: the fast check at integration runs only part of the suite, and a red test on the integration branch blocks every deploy. Run the relevant guards and every test class that mentions a type, route, capability name, status or default you changed. Search the test projects for the names and use the waiting rule for your CLI.

Fix what you find. Say in results/status.md in three to six lines what you checked and what you changed because of it; no long report.
