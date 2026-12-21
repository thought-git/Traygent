import { spawn } from 'node:child_process';
import fs from 'node:fs';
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

  const disposers = [];

  try {
    disposers.push(
      ctx.on('subagent/start', (info) => {
        if (info?.id) subagentSessions.add(String(info.id));
      })
    );
  } catch {}
  try {
    disposers.push(
      ctx.on('subagent/end', (info) => {
        if (info?.id) subagentSessions.add(String(info.id));
      })
    );
  } catch {}

  // 1. Live session lifecycle events (status, titles, tool args cache, turn completion)
  disposers.push(
    ctx.on('session/event', (session, event) => {
      try {
        const sid = getSessionId(session);
        if (subagentSessions.has(sid)) return;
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
          fireObserve({
            hook_event_name: 'SessionStart',
            session_id: sid,
            cwd: sessionCwds.get(sid),
            project_label: getProjectLabel(sid, session),
          });
          return;
        }
        if (type === 'turn/end') {
          const reason = String(data.reason || data.stopReason || '').toLowerCase();
          const isErr = reason === 'failed' || reason === 'error';
          fireObserve({
            hook_event_name: 'Stop',
            session_id: sid,
            cwd: sessionCwds.get(sid),
            project_label: getProjectLabel(sid, session),
            reason: isErr ? 'ERROR' : 'NO_TOOL_CALL',
          });
        }
      } catch {}
    })
  );

  // 2. Native tool approval waterfall (prepend=true so Traygent receives approval before DSH UI)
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
      true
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
      true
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
          version: '0.1.0',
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
    for (const d of disposers) {
      try { if (typeof d === 'function') d(); } catch {}
    }
    for (const ch of activeChildren) {
      try { ch.kill(); } catch {}
    }
    activeChildren.clear();
  });
}
