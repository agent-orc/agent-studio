---
{"schemaVersion":1,"id":"wait-for-builds","version":"1.0.0","heading":"Waiting for builds and tests","appliesTo":{"cli":["*"],"mode":["*"]}}
---
Every command you send carries the whole conversation again. On the night of 27 November, Studio measured about 200,000 tokens per call, and one call in six looked at a build log that was still running.

- Run a build, a test run or a lint in the FOREGROUND as one command with a timeout that fits it (for example `timeout 1800 <build command>`), and read its output when it has ended.
- If you start something in the background, wait for it with ONE blocking command, for example `timeout 1800 tail --pid=<pid> -f /dev/null`, and then read the end of its log once.
- Never look at a log or a process list in a loop of separate commands. If one call cannot run long enough, wait in blocks of at least five minutes inside one command (`sleep 300; tail -n 20 <log>`), never shorter.
- Do not start a second build or test run of the same thing while one is running.

The host is shared: a build that takes two minutes alone can take ten here. Waiting quietly costs nothing; asking every few seconds costs the conversation each time.
