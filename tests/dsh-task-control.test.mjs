import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'traygent-dsh-tc-'));
process.env.TRAYGENT_DATA_DIR = tmpRoot;
// Compile a tiny real .exe mock hook (Node 24 blocks spawning .cmd without shell:true).
const observedLog = path.join(tmpRoot, 'observed.jsonl');
const mockHook = path.join(tmpRoot, 'mock-hook.exe');
const csCode = `using System; using System.IO; public class P { public static void Main() { var s = Console.In.ReadToEnd(); File.AppendAllText(${JSON.stringify(observedLog)}, s + "\\n"); } }`;
execFileSync('powershell.exe', [
  '-NoProfile',
  '-Command',
  `Add-Type -TypeDefinition '${csCode.replace(/'/g, "''")}' -OutputAssembly '${mockHook}' -OutputType ConsoleApplication`,
]);

const { apply } = await import('../integrations/dsh-traygent/lib/index.js');

const listeners = new Map();
const parentCalls = [];
const childInterrupts = [];
const parentAgent = {
  session: { id: 'parent-sess', header: {} },
  cancel: (...args) => { parentCalls.push(args); return true; },
};
const childAgent = {
  session: { id: 'child-sess', header: { parentSession: 'parent-sess' } },
  cancel: () => { throw new Error('Child with parent should use ctx.subagents.interrupt'); },
};
const agents = new Map([
  ['parent-sess', parentAgent],
  ['child-sess', childAgent],
]);

const ctx = {
  logger: { info() {}, warn() {}, error() {} },
  on(event, fn) {
    if (!listeners.has(event)) listeners.set(event, []);
    listeners.get(event).push(fn);
    return () => {};
  },
  agents: { get: (id) => agents.get(id) },
  subagents: {
    interrupt: (id, opts) => {
      childInterrupts.push({ id, opts });
      return true;
    },
  },
};

apply(ctx, { hookExe: mockHook });

const emit = (name, ...args) => {
  for (const fn of listeners.get(name) || []) fn(...args);
};

// 1. Start parent + child (with duplicate subagent/start + turn/start to verify dedup).
emit('session/event', parentAgent.session, { type: 'turn/start' });
emit('subagent/start', { id: 'child-sess', name: 'ResearchWorker' });
emit('session/event', childAgent.session, { type: 'turn/start' });

const waitForLines = async (count) => {
  for (let i = 0; i < 60; i++) {
    if (fs.existsSync(observedLog)) {
      const lines = fs.readFileSync(observedLog, 'utf8').trim().split(/\r?\n/).filter(Boolean);
      if (lines.length >= count) return lines.map((l) => JSON.parse(l));
    }
    await new Promise((r) => setTimeout(r, 50));
  }
  throw new Error('Timed out waiting for observed hook payloads');
};

const started = await waitForLines(2);
const childStart = started.find((e) => e.session_id === 'child-sess');
assert.ok(childStart?.traygent_turn, 'Child start must emit a valid traygent_turn');
assert.equal(childStart.project_label, 'ResearchWorker', 'Subagent name must be preserved across duplicate start');

// 2. Write expired request -> must be ignored.
const ctrlDir = path.join(tmpRoot, 'task-control', 'deepseek_harness');
fs.writeFileSync(
  path.join(ctrlDir, `${childStart.traygent_turn}.request`),
  JSON.stringify({ session: 'child-sess', turn: childStart.traygent_turn, expires: Date.now() - 1000 })
);
await new Promise((r) => setTimeout(r, 200));
assert.equal(childInterrupts.length, 0, 'Expired request must not interrupt');

// 3. Write valid stop request for child -> interrupts ONLY child, NEVER parent.
fs.writeFileSync(
  path.join(ctrlDir, `${childStart.traygent_turn}.request`),
  JSON.stringify({ session: 'child-sess', turn: childStart.traygent_turn, expires: Date.now() + 5000 })
);
let ack = '';
for (let i = 0; i < 40; i++) {
  const ackPath = path.join(ctrlDir, `${childStart.traygent_turn}.ack`);
  if (fs.existsSync(ackPath)) {
    ack = fs.readFileSync(ackPath, 'utf8');
    if (ack) break;
  }
  await new Promise((r) => setTimeout(r, 50));
}
assert.equal(ack, 'requested', 'Expected requested ack for child interrupt');
assert.equal(childInterrupts.length, 1, 'Child interrupt should be called once');
assert.equal(childInterrupts[0].id, 'child-sess');
assert.equal(parentCalls.length, 0, 'Parent agent must never be cancelled');

// 4. Duplicate turn/end + subagent/end must emit Stop only once.
emit('session/event', childAgent.session, { type: 'turn/end' });
emit('subagent/end', { id: 'child-sess' });
await new Promise((r) => setTimeout(r, 400));
const allEvents = fs.readFileSync(observedLog, 'utf8').trim().split(/\r?\n/).filter(Boolean).map((l) => JSON.parse(l));
const childStops = allEvents.filter((e) => e.session_id === 'child-sess' && e.hook_event_name === 'Stop');
assert.equal(childStops.length, 1, 'Duplicate turn/end + subagent/end must emit only one Stop');

console.log('PASS DSH isolated task-control: child-only interrupt, expired ignored, start/end deduplicated');
fs.rmSync(tmpRoot, { recursive: true, force: true });
process.exit(0);
