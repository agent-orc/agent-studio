---
{"schemaVersion":1,"id":"codex-wait-loop","version":"1.0.0","heading":"Waiting inside the tool script","appliesTo":{"cli":["codex"],"mode":["*"]}}
---
This applies when you run under Codex (tools `exec`, `exec_command`, `write_stdin`). No user is present in this session and nobody can be reached while a command runs. A command call hands control back to you after 30 seconds even when the command is still running, and every `wait`, `sleep` or empty `write_stdin` you then send is a model call that carries the whole conversation again. In the night of 27 November that was 5,516 calls and 729 million tokens. Running a command "in the foreground with a timeout" is therefore not enough under Codex.

Run every build, test run, lint or other command that can take longer than half a minute with the wait loop inside ONE `exec` script. Measured on this host on 28 November: a command of 330 seconds cost one tool call this way.

```js
// @exec: {"yield_time_ms": 1800000}
let r = await tools.exec_command({cmd: "timeout 1500 <your build or test command>", yield_time_ms: 1000});
let out = r.output;
while (r.exit_code == null) {
  r = await tools.write_stdin({session_id: r.session_id, chars: "", yield_time_ms: 60000});
  out += r.output;
}
text(out.slice(-6000));
text(`Exit code: ${r.exit_code}`);
```

- Give the shell command its own `timeout`, shorter than the 1,800 seconds of the first line, so the loop always ends.
- Print only the end of the output as above, or filter the error lines in the script. Do not print a whole build log into the conversation.
- Do not send `sleep`, `wait` or an empty `write_stdin` as separate tool calls to look at a running command. If the script hands control back before the command has ended, wait once more with the longest time allowed and note the number of seconds in results/status.md.
