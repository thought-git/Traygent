import { randomUUID } from 'node:crypto';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const name = 'dsh-traygent';

const PLUGIN_DIR = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const LOCAL_APPDATA = process.env.LOCALAPPDATA || '';
const PROGRAM_FILES = process.env.ProgramFiles || '';

function readRuntimeHint(hintPath) {
  try {
    if (!hintPath || !fs.existsSync(hintPath)) return null;
    return JSON.parse(fs.readFileSync(hintPath, 'utf8'));
  } catch {
    return null;
  }
}

const PLUGIN_HINT = readRuntimeHint(path.join(PLUGIN_DIR, 'traygent-runtime.json'));
const DATA_ROOT =
  process.env.TRAYGENT_DATA_DIR ||
  (typeof PLUGIN_HINT?.dataDir === 'string' && PLUGIN_HINT.dataDir.trim()) ||
  (LOCAL_APPDATA ? path.join(LOCAL_APPDATA, 'Traygent') : '');
const ROOT_HINT = DATA_ROOT ? readRuntimeHint(path.join(DATA_ROOT, 'traygent-runtime.json')) : null;
const PORTABLE_ROOT = path.resolve(PLUGIN_DIR, '..', '..', '..', '..', '..', '..');

const DEFAULT_HOOK_CANDIDATES = [
  process.env.TRAYGENT_HOOK_EXE || '',
  typeof PLUGIN_HINT?.hookExe === 'string' ? PLUGIN_HINT.hookExe.trim() : '',
  typeof ROOT_HINT?.hookExe === 'string' ? ROOT_HINT.hookExe.trim() : '',
  path.join(PORTABLE_ROOT, 'dock-hook.exe'),
  LOCAL_APPDATA ? path.join(LOCAL_APPDATA, 'Programs', 'Traygent', 'dock-hook.exe') : '',
  PROGRAM_FILES ? path.join(PROGRAM_FILES, 'Traygent', 'dock-hook.exe') : '',
  DATA_ROOT ? path.join(DATA_ROOT, 'dock-hook.exe') : '',
].filter(Boolean);
const BOOT_STAMP_PATH = DATA_ROOT ? path.join(DATA_ROOT, 'dsh-plugin-boot.json') : '';

function resolveHookExe(config) {
  const configured = typeof config?.hookExe === 'string' ? config.hookExe.trim() : '';
  if (configured && fs.existsSync(configured)) return configured;
  for (const p of DEFAULT_HOOK_CANDIDATES) {
    try {
      if (fs.existsSync(p)) return p;
    } catch {}
  }
  return '';
}

function runDockHook(hookExe, payload, timeoutMs, signal, activeChildren) {
  return new Promise((resolve) => {
    if (!hookExe || signal?.aborted) {
      resolve({ exitCode: -1, stdout: '', stderr: '' });
      return;
    }

    let settled = false;
    let stdout = '';
    let stderr = '';
    let child;

    const finish = (result) => {
      if (settled) return;
      settled = true;
      if (timer) clearTimeout(timer);
      if (signal && onAbort) {
        try { signal.removeEventListener('abort', onAbort); } catch {}
      }
      if (child) activeChildren.delete(child);
      resolve(result);
    };

    const onAbort = () => {
      try { child?.kill(); } catch {}
      finish({ exitCode: -2, stdout: '', stderr: 'aborted' });
    };

    let timer = setTimeout(() => {
      try { child?.kill(); } catch {}
      finish({ exitCode: -3, stdout, stderr: 'timeout' });
    }, timeoutMs + 1500);

    try {
      child = spawn(
        hookExe,
        ['--agent', 'dsh-claude', '--timeout-ms', String(timeoutMs)],
        {
          stdio: ['pipe', 'pipe', 'pipe'],
          windowsHide: true,
        }
      );
      activeChildren.add(child);
    } catch (err) {
      finish({ exitCode: -1, stdout: '', stderr: String(err) });
      return;
    }

    if (signal) {
      signal.addEventListener('abort', onAbort, { once: true });
    }

    child.stdout?.setEncoding('utf8');
    child.stderr?.setEncoding('utf8');
    child.stdout?.on('data', (chunk) => {
      if (stdout.length < 65536) stdout += chunk;
    });
    child.stderr?.on('data', (chunk) => {
      if (stderr.length < 16384) stderr += chunk;
    });
    child.on('error', (err) => finish({ exitCode: -1, stdout, stderr: String(err) }));
    child.on('close', (code) => finish({ exitCode: typeof code === 'number' ? code : -1, stdout, stderr }));

    try {
      child.stdin?.end(JSON.stringify(payload));
    } catch {
      try { child.stdin?.end(); } catch {}
    }
  });
}

function readDeepSeekApiKey() {
  const fromEnv = typeof process.env.DEEPSEEK_API_KEY === 'string' ? process.env.DEEPSEEK_API_KEY.trim() : '';
  if (fromEnv.startsWith('sk-')) return fromEnv;
  try {
    const credPath = path.join(os.homedir(), '.dsh', '.credentials.yaml');
    if (!fs.existsSync(credPath)) return '';
    const raw = fs.readFileSync(credPath, 'utf8');
    const m = raw.match(/^\s*DEEPSEEK_API_KEY\s*:\s*["']?([^\s"'\r\n#]+)["']?/m);
    const key = m?.[1]?.trim() || '';
    return key.startsWith('sk-') ? key : '';
  } catch {
    return '';
  }
}

async function fetchDeepSeekBalance(timeoutMs = 1800) {
  const apiKey = readDeepSeekApiKey();
  if (!apiKey || typeof fetch !== 'function') return undefined;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const res = await fetch('https://api.deepseek.com/user/balance', {
      method: 'GET',
      headers: { Authorization: `Bearer ${apiKey}`, Accept: 'application/json' },
      signal: controller.signal,
    });
    if (!res.ok) return undefined;
    const data = await res.json();
    const infos = Array.isArray(data?.balance_infos) ? data.balance_infos : [];
    if (infos.length === 0) return undefined;
    const chosen = infos.find((x) => String(x?.currency || '').toUpperCase() === 'CNY') || infos[0];
    const bal = String(chosen?.total_balance ?? '').trim();
    const cur = String(chosen?.currency || 'CNY').trim().toUpperCase();
    if (!bal) return undefined;
    return {
      kind: 'api_balance',
      currency: cur,
      balance: bal,
    };
  } catch {
    return undefined;
  } finally {
    clearTimeout(timer);
  }
}

function parseJsonSafe(text) {
  try {
    const trimmed = String(text || '').trim();
    if (!trimmed) return null;
    return JSON.parse(trimmed);
  } catch {
    return null;
  }
}

function extractCallId(event) {
  const d = event?.data || {};
  const msg = d.message || {};
  if (typeof d.callId === 'string' && d.callId) return d.callId;
  if (typeof d.call_id === 'string' && d.call_id) return d.call_id;
  if (typeof d.toolCallId === 'string' && d.toolCallId) return d.toolCallId;
  if (typeof msg.toolCallId === 'string' && msg.toolCallId) return msg.toolCallId;
  if (typeof msg.callId === 'string' && msg.callId) return msg.callId;
  if (typeof d.id === 'string' && d.id) return d.id;
  return '';
}

export function apply(ctx, config = {}) {
  const logger = ctx.logger ?? console;
  const log = (level, msg) => {
    try {
      const fn = typeof logger[level] === 'function' ? logger[level] : logger.info;
      fn.call(logger, `[traygent] ${msg}`);
    } catch {}
  };

  const activeChildren = new Set();
  const subagentSessions = new Set();
  const sessionTitles = new Map();
  const sessionCwds = new Map();
  const recentToolCalls = new Map(); // callId -> { name, args }
  const delegatedQuestionCalls = new Set();
  const turnStartBalances = new Map(); // sid -> { currency, amount }
  const turnTokenUsage = new Map(); // sid -> { input, output, total }
  let lastKnownBalance = null;

  const rememberToolCall = (callId, name, rawArgs) => {
    if (!callId) return;
    let parsedArgs = null;
    if (typeof rawArgs === 'string') {
      parsedArgs = parseJsonSafe(rawArgs);
    } else if (rawArgs && typeof rawArgs === 'object') {
      parsedArgs = rawArgs;
    }
    recentToolCalls.set(callId, { name: String(name || ''), args: parsedArgs });
    if (recentToolCalls.size > 200) {
      const oldest = recentToolCalls.keys().next();
      if (!oldest.done) recentToolCalls.delete(oldest.value);
    }
  };

  const getSessionId = (agentOrSession) => {
    const sid =
      agentOrSession?.session?.id ??
      agentOrSession?.id ??
      '';
    return typeof sid === 'string' && sid ? sid : 'dsh-default';
  };

  const getProjectLabel = (sid, session) => {
    const cachedTitle = sessionTitles.get(sid);
    if (cachedTitle) return cachedTitle;
    try {
      const svc = ctx.get?.('sessionTitle') ?? ctx.sessionTitle;
      const fromSvc = session && svc && typeof svc.get === 'function' ? svc.get(session) : '';
      if (typeof fromSvc === 'string' && fromSvc.trim()) return fromSvc.trim().slice(0, 80);
    } catch {}
    const cwd = sessionCwds.get(sid);
    if (cwd) {
      const base = path.basename(cwd);
      if (base) return base;
    }
    return undefined;
  };

  const fireObserve = (payload) => {
    const hookExe = resolveHookExe(config);
    if (!hookExe) return;
    void runDockHook(hookExe, payload, 3000, undefined, activeChildren);
  };

  // Scope cancellation to the exact live turn. Never walk up to the parent agent.
  const turns = new Map();
  const activeTokenBySid = new Map(); // sid -> token (prevents duplicate start rotation)
  const endedSubagents = new Set(); // prevents duplicate Stop from turn/end + subagent/end
  const control = DATA_ROOT && path.join(DATA_ROOT, 'task-control', 'deepseek_harness');
  let watcher;
  const beginTurn = (sid, session) => {
    if (!control || sid === 'dsh-default' || !sid) return undefined;
    try {
      const agent = ctx.agents?.get?.(sid);
      if (!agent || agent.session?.id !== sid) return undefined;
      const existingToken = activeTokenBySid.get(sid);
      if (existingToken && turns.get(existingToken)?.agent === agent) {
        return existingToken;
      }
      if (!watcher) {
        fs.mkdirSync(control, { recursive: true });
        watcher = fs.watch(control, { persistent: false }, (_, file) => {
          if (!file || !file.endsWith('.request')) return;
          const nonce = file.slice(0, -8);
          const target = turns.get(nonce);
          if (!target) return;
          const filename = path.join(control, file);
          try {
            if (fs.statSync(filename).size > 2048) return;
            const r = JSON.parse(fs.readFileSync(filename, 'utf8'));
            const now = Date.now();
            if (r.session !== target.sid || r.turn !== nonce || !Number.isSafeInteger(r.expires)
              || r.expires <= now || r.expires > now + 8000) return;
            fs.unlinkSync(filename);
            const liveAgent = ctx.agents?.get?.(target.sid);
            const ack = (msg) => {
              try { fs.writeFileSync(path.join(control, nonce + '.ack'), msg); } catch {}
            };
            if (!liveAgent || liveAgent !== target.agent || liveAgent.session?.id !== target.sid) return ack('unavailable');
            try {
              let result;
              if (target.parent && typeof ctx.subagents?.interrupt === 'function') {
                result = ctx.subagents.interrupt(target.sid, { kind: 'user', parentSessionId: target.parent });
              } else if (typeof liveAgent.cancel === 'function') {
                try {
                  result = liveAgent.cancel({ kind: 'user', keepInbox: true });
                } catch {
                  result = liveAgent.cancel('user', { keepInbox: true });
                }
              } else return ack('unavailable');
              Promise.resolve(result).then(v => ack(v === false ? 'unavailable' : 'requested'), () => ack('unavailable'));
            } catch { ack('unavailable'); }
          } catch {}
        });
        watcher.on('error', () => { watcher?.close(); watcher = undefined; });
      }
      endTurn(sid);
      const token = randomUUID();
      const parent = session?.header?.parentSession ?? agent.session.header?.parentSession;
      turns.set(token, { sid, agent, parent: typeof parent === 'string' ? parent : undefined });
      activeTokenBySid.set(sid, token);
      return token;
    } catch { return undefined; }
  };
  function endTurn(sid) {
    activeTokenBySid.delete(sid);
    for (const [token, target] of turns) if (target.sid === sid) turns.delete(token);
  }

  const disposers = [];

  const globalOpts = { global: true };
  const prependGlobalOpts = { prepend: true, global: true };

  try {
    disposers.push(
      ctx.on('subagent/start', (info) => {
        if (!info?.id) return;
        const sid = String(info.id);
        endedSubagents.delete(sid);
        subagentSessions.add(sid);
        if (typeof info.name === 'string' && info.name.trim()) {
          sessionTitles.set(sid, info.name.trim().slice(0, 80));
        }
        const alreadyActive = activeTokenBySid.has(sid);
        const token = beginTurn(sid);
        if (!alreadyActive) {
          fireObserve({hook_event_name: 'SessionStart', session_id: sid, traygent_turn: token, project_label: sessionTitles.get(sid) || 'Subagent'});
        }
      }, globalOpts)
    );
  } catch {}
  try {
    disposers.push(
      ctx.on('subagent/end', (info) => {
        if (!info?.id) return;
        const sid = String(info.id);
        endTurn(sid);
        subagentSessions.delete(sid);
        if (endedSubagents.has(sid)) return;
        endedSubagents.add(sid);
        fireObserve({hook_event_name: 'Stop', session_id: sid, reason: 'NO_TOOL_CALL'});
      }, globalOpts)
    );
  } catch {}

  // 1. Live session lifecycle events (status, titles, tool args cache, turn completion)
  disposers.push(
    ctx.on('session/event', (session, event) => {
      try {
        const sid = getSessionId(session);
        if (subagentSessions.has(sid) || session?.header?.parentSession) {
          // Only report child lifecycle. Approval and question handlers stay native.
          if (event?.type === 'turn/start') {
            endedSubagents.delete(sid);
            subagentSessions.add(sid);
            const alreadyActive = activeTokenBySid.has(sid);
            const token = beginTurn(sid, session);
            if (!alreadyActive) {
              fireObserve({hook_event_name: 'SessionStart', session_id: sid, traygent_turn: token, project_label: sessionTitles.get(sid) || 'Subagent'});
            }
          } else if (event?.type === 'turn/end') {
            endTurn(sid);
            if (endedSubagents.has(sid)) return;
            endedSubagents.add(sid);
            fireObserve({hook_event_name: 'Stop', session_id: sid, reason: 'NO_TOOL_CALL'});
          }
          return;
        }
        const type = String(event?.type || '');
        const data = event?.data || {};

        if (type === 'session/title') {
          const ti = String(data.title || '').trim();
          if (ti) sessionTitles.set(sid, ti.slice(0, 80));
          return;
        }
        if (type === 'working-directory/change' || type === 'workspace-root/change') {
          if (typeof data.cwd === 'string' && data.cwd.trim()) {
            sessionCwds.set(sid, data.cwd.trim());
          }
          return;
        }
        if (type === 'tool/call') {
          const callId = extractCallId(event);
          rememberToolCall(callId, data.name || data.toolName, data.arguments ?? data.args ?? data.input);
          return;
        }
        if (type === 'tool/result') {
          const callId = extractCallId(event);
          if (callId && delegatedQuestionCalls.delete(callId)) {
            fireObserve({
              hook_event_name: 'PostToolUse',
              session_id: sid,
              cwd: sessionCwds.get(sid),
              project_label: getProjectLabel(sid, session),
              tool_use_id: callId,
              tool_name: 'ask_user_question',
            });
          }
          return;
        }
        if (type === 'turn/start') {
          turnTokenUsage.delete(sid);
          if (lastKnownBalance) {
            turnStartBalances.set(sid, lastKnownBalance);
          } else {
            void fetchDeepSeekBalance(1500).then((b) => {
              if (!b) return;
              const num = Number.parseFloat(b.balance);
              if (Number.isFinite(num)) {
                lastKnownBalance = { currency: b.currency, amount: num };
                if (!turnStartBalances.has(sid)) {
                  turnStartBalances.set(sid, lastKnownBalance);
                }
              }
            }).catch(() => {});
          }
          fireObserve({
            traygent_turn: beginTurn(sid, session),
            hook_event_name: 'SessionStart',
            session_id: sid,
            cwd: sessionCwds.get(sid),
            project_label: getProjectLabel(sid, session),
          });
          return;
        }
        if (type === 'usage' || type === 'turn/usage' || data?.usage) {
          const u = data?.usage || data;
          const inp = Number(u?.input_tokens ?? u?.prompt_tokens ?? u?.inputTokens ?? 0);
          const out = Number(u?.output_tokens ?? u?.completion_tokens ?? u?.outputTokens ?? 0);
          const tot = Number(u?.total_tokens ?? u?.totalTokens ?? (inp + out));
          if (tot > 0 || inp > 0 || out > 0) {
            const prev = turnTokenUsage.get(sid) || { input: 0, output: 0, total: 0 };
            turnTokenUsage.set(sid, {
              input: prev.input + (Number.isFinite(inp) ? inp : 0),
              output: prev.output + (Number.isFinite(out) ? out : 0),
              total: prev.total + (Number.isFinite(tot) ? tot : 0),
            });
          }
          if (type === 'usage' || type === 'turn/usage') return;
        }
        if (type === 'turn/end') {
          endTurn(sid);
          const reason = String(data.reason || data.stopReason || '').toLowerCase();
          const isErr = reason === 'failed' || reason === 'error';
          const usage = turnTokenUsage.get(sid);
          turnTokenUsage.delete(sid);
          const startBal = turnStartBalances.get(sid) || lastKnownBalance;
          turnStartBalances.delete(sid);
          const stopPayload = {
            hook_event_name: 'Stop',
            session_id: sid,
            cwd: sessionCwds.get(sid),
            project_label: getProjectLabel(sid, session),
            reason: isErr ? 'ERROR' : 'NO_TOOL_CALL',
          };
          void (async () => {
            const quota = await fetchDeepSeekBalance(1800).catch(() => undefined);
            if (quota) {
              const endNum = Number.parseFloat(quota.balance);
              if (Number.isFinite(endNum)) {
                if (startBal && startBal.currency === quota.currency && startBal.amount >= endNum) {
                  const diff = startBal.amount - endNum;
                  if (diff >= 0.005) {
                    quota.turn_cost = diff.toFixed(2);
                  }
                }
                lastKnownBalance = { currency: quota.currency, amount: endNum };
              }
              if (usage && usage.total > 0) {
                quota.turn_input_tokens = Math.round(usage.input);
                quota.turn_output_tokens = Math.round(usage.output);
                quota.turn_total_tokens = Math.round(usage.total);
              }
              stopPayload.quota = quota;
            } else if (usage && usage.total > 0) {
              stopPayload.quota = {
                kind: 'api_balance',
                turn_input_tokens: Math.round(usage.input),
                turn_output_tokens: Math.round(usage.output),
                turn_total_tokens: Math.round(usage.total),
              };
            }
            fireObserve(stopPayload);
          })();
        }
      } catch {}
    }, globalOpts)
  );

  // 2. Native tool approval waterfall (prepend + global so Traygent intercepts before DSH UI on Cordis 4.3+)
  disposers.push(
    ctx.on(
      'approval/request',
      async (request, next) => {
        const hookExe = resolveHookExe(config);
        if (!hookExe) return next();

        const session = request?.agent?.session;
        const sid = getSessionId(request?.agent);
        if (subagentSessions.has(sid)) return next();

        const callId = String(request?.callId || request?.id || '');
        const cached = callId ? recentToolCalls.get(callId) : null;
        const toolName = String(request?.toolName || cached?.name || 'command');
        const toolInput =
          cached?.args && typeof cached.args === 'object'
            ? { ...cached.args }
            : request?.input && typeof request.input === 'object'
              ? { ...request.input }
              : {};
        if (typeof request?.reason === 'string' && request.reason.trim() && !toolInput.command && !toolInput.CommandLine) {
          toolInput.prompt = request.reason.trim();
        }

        const res = await runDockHook(
          hookExe,
          {
            hook_event_name: 'PermissionRequest',
            session_id: sid,
            cwd: sessionCwds.get(sid),
            project_label: getProjectLabel(sid, session),
            tool_use_id: callId || undefined,
            tool_name: toolName,
            tool_input: toolInput,
          },
          60000,
          request?.signal,
          activeChildren
        );

        if (request?.signal?.aborted) return 'cancelled';
        if (res.exitCode === 2) return 'rejected';

        const parsed = parseJsonSafe(res.stdout);
        const decision = String(parsed?.decision || '').toLowerCase();
        if (decision === 'allow') return 'allowed-once';
        if (decision === 'deny') return 'rejected';

        // Delegate / ask / timeout / offline -> fall through seamlessly to DSH native UI.
        return next();
      },
      prependGlobalOpts
    )
  );

  // 3. Native interactive user-questions waterfall (ask_user_question, plan-review, etc.)
  disposers.push(
    ctx.on(
      'user-questions/request',
      async (request, next) => {
        const hookExe = resolveHookExe(config);
        const rawQuestions = Array.isArray(request?.questions) ? request.questions : [];
        if (!hookExe || rawQuestions.length === 0) return next();

        const session = request?.agent?.session;
        const sid = getSessionId(request?.agent);
        if (subagentSessions.has(sid)) return next();

        const callId = String(request?.callId || request?.timeout?.id || `q-${Date.now()}`);
        const mappedQuestions = rawQuestions.map((q) => {
          const title = String(q?.question || '').trim();
          const detail = typeof q?.detail === 'string' && q.detail.trim() ? q.detail.trim() : '';
          const fullQ = detail && detail.length <= 240 ? `${title}\n${detail}` : title;
          const opts = Array.isArray(q?.options)
            ? q.options.map((o) => (typeof o === 'string' ? o : String(o?.label || ''))).filter(Boolean)
            : [];
          return {
            question: fullQ || '需要你的选择',
            options: opts,
            is_multi_select: Boolean(q?.multiSelect ?? q?.multi_select),
          };
        });

        const res = await runDockHook(
          hookExe,
          {
            hook_event_name: 'PreToolUse',
            session_id: sid,
            cwd: sessionCwds.get(sid),
            project_label: getProjectLabel(sid, session),
            tool_use_id: callId,
            tool_name: 'ask_user_question',
            tool_input: {
              questions: mappedQuestions,
            },
          },
          60000,
          request?.signal,
          activeChildren
        );

        if (request?.signal?.aborted) return next();

        const parsed = parseJsonSafe(res.stdout);
        const decision = String(parsed?.decision || '').toLowerCase();
        if (decision === 'deny' && typeof parsed?.reason === 'string') {
          const replyObj = parseJsonSafe(parsed.reason);
          if (Array.isArray(replyObj?.dsh_answers)) {
            const answers = rawQuestions.map((origQ, idx) => {
              const item = replyObj.dsh_answers.find((a) => a.index === idx);
              const picks = Array.isArray(item?.selected)
                ? item.selected.map((s) => String(s)).filter(Boolean)
                : [];
              const custom = typeof item?.custom === 'string' ? item.custom.trim() : '';
              const isMulti = Boolean(origQ?.multiSelect ?? origQ?.multi_select);
              if (!isMulti && custom) {
                // DSH single-select invariant: custom overrides selected (selected must be empty).
                return { id: String(origQ.id), selected: [], custom };
              }
              if (custom) {
                return { id: String(origQ.id), selected: picks, custom };
              }
              return { id: String(origQ.id), selected: picks };
            });
            return { answers };
          }
        }

        // User chose "转到应用内" or timeout/offline -> remember callId so tool/result clears Waiting state.
        delegatedQuestionCalls.add(callId);
        return next();
      },
      prependGlobalOpts
    )
  );

  // Stamp boot diagnostics for easy health verification.
  try {
    const hookExe = resolveHookExe(config);
    fs.mkdirSync(path.dirname(BOOT_STAMP_PATH), { recursive: true });
    fs.writeFileSync(
      BOOT_STAMP_PATH,
      JSON.stringify(
        {
          plugin: name,
          version: '1.0.3',
          loadedAt: new Date().toISOString(),
          hookExe,
          hookExists: Boolean(hookExe),
        },
        null,
        2
      ),
      'utf8'
    );
    log('info', `loaded (hookExe=${hookExe || 'NOT_FOUND'})`);
  } catch {}

  ctx.on('dispose', () => {
    watcher?.close();
    turns.clear();
    for (const d of disposers) {
      try { if (typeof d === 'function') d(); } catch {}
    }
    for (const ch of activeChildren) {
      try { ch.kill(); } catch {}
    }
    activeChildren.clear();
  });
}
