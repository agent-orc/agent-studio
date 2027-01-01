#!/usr/bin/env node
// studio-op: the official operator CLI of Agent Studio (Dossier
// operator-agent-level, decision OA-D1 option B). Setup and exit codes:
// docs/operations/setup/studio-op.md
import { main } from './src/cli.mjs';

// A reader that stops early (`studio-op ... | head`) closes the pipe; the next
// write then answers EPIPE. Without a listener Node treats that as an
// unhandled error and crashes with a stack trace, even though the failure is
// the reader's, not this process's.
for (const stream of [process.stdout, process.stderr]) {
  stream.on('error', error => {
    if (error.code === 'EPIPE') process.exit(0);
    throw error;
  });
}

process.exitCode = await main(process.argv.slice(2));
