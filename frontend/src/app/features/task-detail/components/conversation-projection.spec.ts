// Regression coverage for the host-side conversation-projection guard.
//
// The guard is the app's defense-in-depth against raw stream-json transport
// frames leaking into the chat (bug: "Activity-Log zeigt rohes JSON statt
// Nutzer-Nachrichten"). These specs pin a CATALOG of current stream-json event
// shapes - including thinking blocks with a signature, tool_use, and the
// several tool_result forms - and assert that:
//   1. every transport frame is redacted to the "[internal event]" marker,
//   2. the raw JSON survives on `internalDetail` (disclosable, never inline),
//   3. a brand-new / unknown event shape does NOT fall back to raw rendering,
//   4. ordinary prose and non-transport JSON snippets are left untouched, and
//   5. Codex JSONL frames (owned by the library) are never redacted.
//
// This spec imports only the guard + the app model, so it runs standalone
// without the coding-agent-chat library.
import { describe, expect, it, vi } from 'vitest';
import {
  INTERNAL_EVENT_MARKER,
  isInternalEventLine,
  isNonRenderableRawLine,
  isRenderableActivityKind,
  isTruncatedJsonLine,
  repairTruncatedCodexFrame,
  sanitizeProjectionLines,
  TRUNCATED_PAYLOAD_NOTE,
} from './conversation-projection';
import { CliOutputLine } from '../../../models/task.model';

function line(text: string, stream = 'stdout', timestamp = '2026-07-09T03:15:00.000Z'): CliOutputLine {
  return { timestamp, stream, text };
}

// A catalog of raw stream-json frames as they appear on a single stdout line
// when the backend renderer did not (or could not) turn them into a marker.
const STREAM_JSON_CATALOG: readonly { name: string; raw: string }[] = [
  {
    name: 'assistant text frame',
    raw: '{"type":"assistant","message":{"id":"msg_1","role":"assistant","content":[{"type":"text","text":"hello world"}]}}',
  },
  {
    name: 'assistant tool_use frame',
    raw: '{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"Read","input":{"file_path":"a.ts"}}]}}',
  },
  {
    name: 'thinking block with signature',
    raw: '{"type":"thinking","thinking":"Let me reason about this.","signature":"Er8BCkgI...=="}',
  },
  {
    name: 'user message wrapping a tool_result (string content)',
    raw: '{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"file body"}]}}',
  },
  {
    name: 'user message wrapping a tool_result (array content, is_error)',
    raw: '{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_2","is_error":true,"content":[{"type":"text","text":"boom"}]}]}}',
  },
  {
    name: 'bare tool_result frame',
    raw: '{"type":"tool_result","tool_use_id":"toolu_3","content":[{"type":"text","text":"ok"}]}',
  },
  {
    name: 'system init frame',
    raw: '{"type":"system","subtype":"init","session_id":"sess-abc","tools":["Read","Bash"]}',
  },
  {
    name: 'result frame',
    raw: '{"type":"result","subtype":"success","is_error":false,"result":"done","usage":{"input_tokens":10}}',
  },
  {
    name: 'rate_limit_event frame',
    raw: '{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1777393800}}',
  },
  {
    name: 'content_block_delta streaming frame',
    raw: '{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial"}}',
  },
  {
    name: 'bare content-block array',
    raw: '[{"type":"text","text":"a"},{"type":"tool_use","id":"t","name":"Read","input":{}}]',
  },
  {
    name: 'message envelope without an explicit type',
    raw: '{"role":"assistant","content":[{"type":"text","text":"hi"}]}',
  },
];

// The forward-compat case: an event type this code has never seen. It must be
// redacted (it still carries transport structure), never rendered raw.
const UNKNOWN_FUTURE_FRAMES: readonly { name: string; raw: string }[] = [
  {
    name: 'unknown future event type carrying a message envelope',
    raw: '{"type":"web_search_tool_result","message":{"role":"assistant","content":[{"type":"text","text":"x"}]}}',
  },
  {
    name: 'unknown future event type carrying a content array',
    raw: '{"type":"server_tool_use","content":[{"type":"text","text":"y"}],"stop_reason":"end_turn"}',
  },
  {
    name: 'unknown future event type carrying a signature',
    raw: '{"type":"redacted_reasoning","signature":"AbCd=="}',
  },
];

describe('sanitizeProjectionLines - ANSI output', () => {
  it('strips terminal colours from ordinary CLI snippets before rendering', () => {
    expect(sanitizeProjectionLines([
      line('\u001b[33m[39m Building...\u001b[0m', 'stderr'),
    ])).toEqual([
      line(' Building...', 'stdout'),
    ]);
  });

  it('keeps ordinary agent stderr transcript lines neutral', () => {
    expect(sanitizeProjectionLines([
      line('- Added the regression coverage.', 'stderr'),
      line('tokens used', 'stderr'),
      line('60,162', 'stderr'),
    ])).toEqual([
      line('- Added the regression coverage.', 'stdout'),
      line('tokens used', 'stdout'),
      line('60,162', 'stdout'),
    ]);
  });

  it('keeps genuine CLI failures on stderr', () => {
    const failure = line('Error: command exited with code 1', 'stderr');
    const input = [failure];
    expect(sanitizeProjectionLines(input)).toBe(input);
  });

  it('preserves a Codex text-mode stderr transcript for the library projector', () => {
    const input = [
      line('[runner] spawning codex exec system marker', 'system'),
      line('OpenAI Codex v0.144.1 (research preview)', 'stderr'),
      line('Reasoning: inspect the Activity feed.', 'stderr'),
      line('Process exited with code 1', 'stderr'),
      line('tokens used', 'stderr'),
      line('60,162', 'stderr'),
      line('The complete agent answer follows on stdout.', 'stdout'),
    ];

    expect(sanitizeProjectionLines(input)).toBe(input);
  });

  it('ends the Codex transcript envelope when a supervisor event takes over', () => {
    expect(sanitizeProjectionLines([
      line('OpenAI Codex v0.144.1 (research preview)', 'stderr'),
      line('Reasoning: inspect the Activity feed.', 'stderr'),
      line(
        '[19:23:30.120] [supervisor] [escalate] Auto-review completion gate stayed open.',
        'stderr',
      ),
      line('Normal agent output after the supervisor event.', 'stderr'),
    ])).toEqual([
      line('OpenAI Codex v0.144.1 (research preview)', 'stderr'),
      line('Reasoning: inspect the Activity feed.', 'stderr'),
      line('**Escalate** · Auto-review completion gate stayed open.', 'supervisor'),
      line('Normal agent output after the supervisor event.', 'stdout'),
    ]);
  });

  it('turns timestamped supervisor output into a structured supervisor message', () => {
    expect(sanitizeProjectionLines([
      line(
        '[19:23:30.120] [supervisor] [escalate] Auto-review completion gate could not clear unfinished work.',
        'stderr',
      ),
    ])).toEqual([
      line(
        '**Escalate** · Auto-review completion gate could not clear unfinished work.',
        'supervisor',
      ),
    ]);
  });
});

describe('isNonRenderableRawLine — stream-json catalog', () => {
  for (const { name, raw } of STREAM_JSON_CATALOG) {
    it(`flags a ${name}`, () => {
      expect(isNonRenderableRawLine(raw)).toBe(true);
    });
  }

  for (const { name, raw } of UNKNOWN_FUTURE_FRAMES) {
    it(`flags an ${name} (no raw fallback for new shapes)`, () => {
      expect(isNonRenderableRawLine(raw)).toBe(true);
    });
  }
});

describe('isNonRenderableRawLine — false-positive guard', () => {
  const RENDERABLE: readonly { name: string; text: string }[] = [
    { name: 'plain agent prose', text: 'Looking at the activity-log component now.' },
    { name: 'a Claude marker line', text: '● Read prompt.md' },
    { name: 'a tool action line', text: '* Edit src/foo.ts' },
    { name: 'a non-transport JSON config snippet', text: '{"port":5030,"host":"localhost"}' },
    { name: 'a JSON snippet with an unrelated type', text: '{"type":"chart","value":42}' },
    { name: 'a prose line that merely mentions JSON', text: 'The frame was {"type":"assistant"} shaped.' },
    { name: 'an envelope with a non-message role', text: '{"role":"admin","content":"x"}' },
    { name: 'an empty object', text: '{}' },
    { name: 'a bare number-array', text: '[1,2,3]' },
    { name: 'an incomplete/partial JSON fragment', text: '{"type":"assistant",' },
  ];
  for (const { name, text } of RENDERABLE) {
    it(`does not flag ${name}`, () => {
      expect(isNonRenderableRawLine(text)).toBe(false);
    });
  }

  it('leaves Codex JSONL frames for the library to parse', () => {
    expect(isNonRenderableRawLine('{"type":"item.completed","item":{"type":"command_execution","id":"c1","command":"ls","exit_code":0}}')).toBe(false);
    expect(isNonRenderableRawLine('{"type":"item.started","item":{"type":"agent_message","text":"hi"}}')).toBe(false);
    expect(isNonRenderableRawLine('{"type":"turn.completed","usage":{"input_tokens":1}}')).toBe(false);
  });
});

describe('sanitizeProjectionLines', () => {
  it('replaces every raw frame with the compact marker and preserves the raw JSON', () => {
    const raw = STREAM_JSON_CATALOG[0].raw;
    const [out] = sanitizeProjectionLines([line(raw)]);
    expect(out.text).toBe(INTERNAL_EVENT_MARKER);
    expect(out.internalDetail).toBe(raw);
    expect(isInternalEventLine(out)).toBe(true);
  });

  it('never emits raw stream-json as visible text for any catalog shape', () => {
    const lines = STREAM_JSON_CATALOG.map((c) => line(c.raw));
    for (const out of sanitizeProjectionLines(lines)) {
      expect(out.text).toBe(INTERNAL_EVENT_MARKER);
      expect(out.text).not.toContain('"type"');
      expect(out.text).not.toContain('{');
    }
  });

  it('collapses a run of consecutive frames into one marker with joined detail', () => {
    const a = STREAM_JSON_CATALOG[0].raw;
    const b = STREAM_JSON_CATALOG[1].raw;
    const out = sanitizeProjectionLines([line(a), line(b)]);
    expect(out).toHaveLength(1);
    expect(out[0].text).toBe(INTERNAL_EVENT_MARKER);
    expect(out[0].internalDetail).toContain(a);
    expect(out[0].internalDetail).toContain(b);
  });

  it('folds a run of 3,000 frames into the same entry as before', () => {
    const frames = Array.from({ length: 3000 }, (_, i) => `{"type":"tool_result","tool_use_id":"toolu_${i}"}`);
    const out = sanitizeProjectionLines([
      line('before'),
      ...frames.map((raw, i) => line(raw, i === 0 ? 'system' : 'stdout', `t${i}`)),
      line('after'),
    ]);
    expect(out).toEqual([
      line('before'),
      {
        timestamp: 't0',
        stream: 'system',
        text: INTERNAL_EVENT_MARKER,
        internalDetail: `${frames.join('\n').slice(0, 20_000)}\n… (3000 frames, truncated)`,
      },
      line('after'),
    ]);
  });

  it('keeps the full detail of a single long frame', () => {
    const raw = `{"type":"tool_result","content":"${'x'.repeat(30_000)}"}`;
    expect(sanitizeProjectionLines([line(raw)])[0].internalDetail).toBe(raw);
  });

  it('keeps real messages between frames intact and starts a fresh marker each run', () => {
    const frame = STREAM_JSON_CATALOG[2].raw;
    const out = sanitizeProjectionLines([
      line(frame),
      line('real agent message'),
      line(frame),
    ]);
    expect(out.map((l) => l.text)).toEqual([
      INTERNAL_EVENT_MARKER,
      'real agent message',
      INTERNAL_EVENT_MARKER,
    ]);
  });

  it('preserves user and orchestrator lines verbatim', () => {
    const user = line('please continue', 'user');
    const orch = line('[reissue] follow-up', 'orchestrator');
    const out = sanitizeProjectionLines([user, orch]);
    expect(out[0]).toBe(user);
    expect(out[1]).toBe(orch);
  });

  it('returns the same array reference when nothing needs redacting (no churn)', () => {
    const input = [line('hello'), line('● Read a.ts')];
    expect(sanitizeProjectionLines(input)).toBe(input);
  });

  it('removes every Codex todo-list snapshot from the readable projection', () => {
    const started = line('{"type":"item.started","item":{"id":"item_1","type":"todo_list","items":[{"text":"Inspect","completed":false}]}}');
    const updated = line('{"type":"item.updated","item":{"id":"item_1","type":"todo_list","items":[{"text":"Inspect","completed":true}]}}');
    const message = line('{"type":"item.completed","item":{"id":"item_2","type":"agent_message","text":"Done"}}');

    const out = sanitizeProjectionLines([started, updated, message]);

    expect(out).toEqual([message]);
  });
});

// AGT-2793: a flood of "[runner-protocol-unknown-frame]" diagnostic lines (the
// backend's ProtocolNoveltyTelemetry marker) must collapse into one summary
// row per (cli, adapterVersion, frameType), never one raw block per
// occurrence, and no "[internal event]" row may render with empty content.
describe('sanitizeProjectionLines - protocol-novelty unknown-frame diagnostics', () => {
  const sha = 'a'.repeat(64);
  const noveltyMarker = (occurrence: number, total: number) =>
    `[runner-protocol-unknown-frame] ${JSON.stringify({
      cli: 'claude',
      adapterVersion: '0.7.0',
      frameType: 'tool_progress',
      occurrence,
      totalUnknownFrames: total,
      payloadSha256: sha,
    })}`;

  it('groups four unknown frames of the same kind into one row with the count and known rows unchanged', () => {
    const out = sanitizeProjectionLines([
      line('RUNNER FINISHED', 'system'),
      line(noveltyMarker(1, 4)),
      line(noveltyMarker(2, 4)),
      line(noveltyMarker(3, 4)),
      line(noveltyMarker(4, 4)),
      line('RUNNER READY', 'system'),
    ]);

    expect(out).toHaveLength(3);
    expect(out[0].text).toBe('RUNNER FINISHED');
    expect(out[1].text).toBe('4 unknown frames of type tool_progress (claude adapter 0.7.0)');
    expect(isInternalEventLine(out[1])).toBe(true);
    expect(out[1].internalDetail).toContain(noveltyMarker(1, 4));
    expect(out[1].internalDetail).toContain(noveltyMarker(4, 4));
    expect(out[2].text).toBe('RUNNER READY');
  });

  it('builds the label of a long run once, not again for every frame', () => {
    const frames = Array.from({ length: 300 }, (_, i) => line('[runner-protocol-unknown-frame] ' + JSON.stringify({
      cli: 'claude', adapterVersion: '1.0', frameType: 'new.frame',
      occurrence: i + 1, totalUnknownFrames: i + 1, payloadSha256: 'a'.repeat(64),
    })));
    const parse = vi.spyOn(JSON, 'parse');
    try {
      const out = sanitizeProjectionLines(frames);
      expect(out.map((l) => l.text)).toEqual(['300 unknown frames of type new.frame (claude adapter 1.0)']);
      expect(parse.mock.calls.length).toBeLessThanOrEqual(frames.length * 3);
    } finally {
      parse.mockRestore();
    }
  });

  it('never renders an empty "[internal event]" row', () => {
    const out = sanitizeProjectionLines([line(''), line(noveltyMarker(1, 1))]);
    expect(out.every((l) => !isInternalEventLine(l) || (l.internalDetail ?? '').trim().length > 0)).toBe(true);
  });
});

describe('renderable-kind whitelist', () => {
  it('accepts every known activity-log kind', () => {
    for (const kind of ['read', 'search', 'command', 'edit', 'task', 'todo', 'error', 'message', 'orchestrator', 'supervisor', 'other']) {
      expect(isRenderableActivityKind(kind)).toBe(true);
    }
  });

  it('rejects an unknown kind', () => {
    expect(isRenderableActivityKind('stream-json')).toBe(false);
    expect(isRenderableActivityKind('')).toBe(false);
  });
});

// A Codex `item.completed` command frame as it appears on one stdout line. The
// command carries nested escaped quotes, the output a `\u00fc` escape, a
// newline escape, and an escaped backslash, so a cut can land inside each.
const CODEX_COMMAND_FRAME =
  '{"type":"item.completed","item":{"id":"item_13","type":"command_execution",'
  + '"command":"/bin/bash -lc \\"rg -n \\\\\\"CAR migration|Freigabe\\\\\\" --glob \'!**/bin/**\'\\"",'
  + '"aggregated_output":"docs/a.md:1: Schl\\u00fcssel line\\ndocs/b.md:2: second line with a backslash \\\\ here",'
  + '"exit_code":0,"status":"completed"}}';
// Marker the backend CliOutputLogParser appends (number formatted by the host locale).
const BACKEND_CUT_MARKER = '\u2026[truncated: line exceeded 65.536 chars]';
// Marker the remote runner LogShipper appends.
const RUNNER_CUT_MARKER = ' [runner: event payload truncated]';

function cutFrame(at: number, marker = BACKEND_CUT_MARKER): string {
  return CODEX_COMMAND_FRAME.slice(0, at) + marker;
}

function parseRepaired(text: string): { type: string; item: Record<string, unknown> } {
  const repaired = repairTruncatedCodexFrame(text);
  expect(repaired).not.toBeNull();
  return JSON.parse(repaired as string) as { type: string; item: Record<string, unknown> };
}

describe('repairTruncatedCodexFrame - frames cut at the 64 KiB log line cap', () => {
  it('closes a frame cut inside aggregated_output and keeps id, command and type', () => {
    const frame = parseRepaired(cutFrame(CODEX_COMMAND_FRAME.indexOf('second line')));
    expect(frame.type).toBe('item.completed');
    expect(frame.item['id']).toBe('item_13');
    expect(frame.item['type']).toBe('command_execution');
    expect(String(frame.item['command'])).toContain('rg -n \\"CAR migration|Freigabe\\"');
    expect(String(frame.item['aggregated_output'])).toContain('docs/a.md:1: Schlüssel line');
    expect(String(frame.item['aggregated_output'])).toContain(TRUNCATED_PAYLOAD_NOTE);
    expect(frame.item['exit_code']).toBeUndefined();
  });

  it('accepts the runner marker as well', () => {
    const frame = parseRepaired(cutFrame(CODEX_COMMAND_FRAME.indexOf('second line'), RUNNER_CUT_MARKER));
    expect(frame.item['id']).toBe('item_13');
  });

  it('drops an escape sequence the cut left unfinished', () => {
    const insideUnicode = CODEX_COMMAND_FRAME.indexOf('\\u00fc') + 3;
    expect(String(parseRepaired(cutFrame(insideUnicode)).item['aggregated_output'])).toContain('Schl');
    const afterBackslash = CODEX_COMMAND_FRAME.indexOf('\\\\ here') + 1;
    expect(String(parseRepaired(cutFrame(afterBackslash)).item['aggregated_output'])).toContain('backslash');
  });

  it('puts the note on the output when the cut sits between tokens', () => {
    const afterComma = CODEX_COMMAND_FRAME.indexOf('"exit_code"');
    const frame = parseRepaired(cutFrame(afterComma));
    expect(String(frame.item['aggregated_output'])).toContain('second line with a backslash \\ here');
    expect(String(frame.item['aggregated_output'])).toContain(TRUNCATED_PAYLOAD_NOTE);
    expect(frame.item['exit_code']).toBeUndefined();
  });

  it('yields a parseable frame with the original type for every cut position', () => {
    const typeEnd = CODEX_COMMAND_FRAME.indexOf(',');
    const idEnd = CODEX_COMMAND_FRAME.indexOf('"type":"command_execution"');
    for (let at = typeEnd; at < CODEX_COMMAND_FRAME.length; at++) {
      const repaired = repairTruncatedCodexFrame(cutFrame(at));
      expect(repaired, `cut at ${at}`).not.toBeNull();
      const frame = JSON.parse(repaired as string) as { type: string; item?: Record<string, unknown> };
      expect(frame.type, `cut at ${at}`).toBe('item.completed');
      if (at > idEnd) expect(frame.item?.['id'], `cut at ${at}`).toBe('item_13');
    }
  });

  it('leaves intact frames, prose and non-Codex frames alone', () => {
    expect(repairTruncatedCodexFrame(CODEX_COMMAND_FRAME)).toBeNull();
    expect(repairTruncatedCodexFrame('plain prose' + RUNNER_CUT_MARKER)).toBeNull();
    expect(repairTruncatedCodexFrame('{"type":"assistant","message":{"role":"assistant"' + RUNNER_CUT_MARKER)).toBeNull();
    expect(isTruncatedJsonLine('{"type":"assistant","message":{' + RUNNER_CUT_MARKER)).toBe(true);
    expect(isTruncatedJsonLine('plain prose' + RUNNER_CUT_MARKER)).toBe(false);
    expect(isTruncatedJsonLine(CODEX_COMMAND_FRAME)).toBe(false);
  });
});

describe('sanitizeProjectionLines - truncated frames', () => {
  it('hands a rebuilt Codex frame to the projection instead of raw prose', () => {
    const [out] = sanitizeProjectionLines([line(cutFrame(CODEX_COMMAND_FRAME.indexOf('second line')))]);
    expect(out.text).not.toBe(INTERNAL_EVENT_MARKER);
    expect(out.text.startsWith('{"type":"item.completed"')).toBe(true);
    const frame = JSON.parse(out.text) as { item: Record<string, unknown> };
    expect(frame.item['id']).toBe('item_13');
    expect(String(frame.item['aggregated_output'])).toContain(TRUNCATED_PAYLOAD_NOTE);
  });

  it('collapses a cut Anthropic frame to the internal-event marker', () => {
    const raw = '{"type":"assistant","message":{"id":"msg_1","role":"assistant","content":[{"type":"text","text":"hel'
      + RUNNER_CUT_MARKER;
    const [out] = sanitizeProjectionLines([line(raw)]);
    expect(out.text).toBe(INTERNAL_EVENT_MARKER);
    expect(out.internalDetail).toContain('"type":"assistant"');
  });

  it('leaves an intact Codex frame untouched (same array reference)', () => {
    const input = [line(CODEX_COMMAND_FRAME)];
    expect(sanitizeProjectionLines(input)).toBe(input);
  });
});

// AGT-2793, operator report: a `tool_result` envelope printed as raw text in
// the readable Activity view, truncated mid-object, repeated three times in a
// row. `isNonRenderableRawLine` already redacts this exact envelope when it
// arrives as one complete-JSON physical line (see the "stream-json catalog"
// and "false-positive guard" suites above) - that path was already fixed.
// The still-open gap is a CLI/driver that pretty-prints the frame
// (`JSON.stringify(frame, null, 2)`), so the log pipeline splits it into many
// physical lines and no single one of them is complete JSON.
describe('sanitizeProjectionLines - pretty-printed multi-line transport frames', () => {
  const toolResultEnvelope = {
    type: 'user',
    message: {
      role: 'user',
      content: [
        {
          tool_use_id: 'toolu_012ABC',
          type: 'tool_result',
          content: 'The file /work/worktrees/AGT-2814/frontend/src/app/foo.ts has been updated successfully.',
        },
      ],
    },
  };

  function prettyLines(value: unknown, stream = 'stdout'): CliOutputLine[] {
    return JSON.stringify(value, null, 2)
      .split('\n')
      .map((text) => line(text, stream));
  }

  it('collapses a pretty-printed tool_result envelope split across physical lines into one internal-event marker', () => {
    const out = sanitizeProjectionLines(prettyLines(toolResultEnvelope));
    expect(out).toHaveLength(1);
    expect(out[0].text).toBe(INTERNAL_EVENT_MARKER);
    expect(out[0].internalDetail).toContain('"tool_result"');
    expect(out[0].internalDetail).toContain('toolu_012ABC');
    // The reconstructed detail is valid JSON of the original envelope shape.
    expect(JSON.parse(out[0].internalDetail as string)).toEqual(toolResultEnvelope);
  });

  it('folds three repeated pretty-printed envelopes into a single run, not three raw blocks', () => {
    const lines = [...prettyLines(toolResultEnvelope), ...prettyLines(toolResultEnvelope), ...prettyLines(toolResultEnvelope)];
    const out = sanitizeProjectionLines(lines);
    expect(out).toHaveLength(1);
    expect(out[0].text).toBe(INTERNAL_EVENT_MARKER);
  });

  it('collapses a pretty-printed frame even when it is the only content (EOF before a trailing line)', () => {
    const out = sanitizeProjectionLines(prettyLines({ type: 'tool_use', id: 't1', name: 'Read', input: { path: 'a.ts' } }));
    expect(out).toHaveLength(1);
    expect(out[0].text).toBe(INTERNAL_EVENT_MARKER);
  });

  it('does not swallow ordinary prose that merely opens with a lone brace', () => {
    const lines = [
      line('{'),
      line('this is not actually JSON, just a stray brace the agent wrote'),
      line('and here is more prose after it'),
    ];
    const out = sanitizeProjectionLines(lines);
    expect(out.map((l) => l.text)).toEqual(lines.map((l) => l.text));
  });

  it('flushes an unclosed buffered brace at end of stream without dropping lines', () => {
    const lines = [
      line('{'),
      line('"type": "user",'),
      line('"message": {'),
    ];
    const out = sanitizeProjectionLines(lines);
    expect(out.map((l) => l.text)).toEqual(lines.map((l) => l.text));
  });

  it('known lines around the buffered frame are unaffected', () => {
    const lines = [
      line('Reading src/app/foo.ts'),
      ...prettyLines(toolResultEnvelope),
      line('Done.'),
    ];
    const out = sanitizeProjectionLines(lines);
    expect(out.map((l) => l.text)).toEqual(['Reading src/app/foo.ts', INTERNAL_EVENT_MARKER, 'Done.']);
  });
});
