/**
 * dsh-desktop-kit 窗口记忆模块 — 记住 DSH 桌面主窗口的尺寸、位置和最大化状态。
 *
 * 由统一插件 dsh-desktop-kit 的 apply 调用；不修改 DSH 安装文件，只通过 DSH 的插件机制运行。
 * 启用时在本机后台启动一个轻量 Win32 辅助进程：
 *   - 读取上次保存的几何，辅助进程在主窗口出现后恢复它；
 *   - 主进程持续观察窗口移动/缩放，稳定后辅助进程通过 stdout 上报；本模块把状态原子写入磁盘。
 * 停用或卸载本插件时，DSH 会 dispose 本插件，辅助进程随之退出；之后 DSH 主窗口回到内置默认行为。
 *
 * 平台：Windows x64。状态与诊断日志放在本插件自己的数据目录（DSH_HOME/dsh-desktop-kit/window-memory）。
 */
import { spawn, spawnSync } from 'node:child_process';
import { appendFileSync, createWriteStream, mkdirSync, readFileSync, renameSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

// lib/window-memory.js → 包根目录。
const PACKAGE_DIR = dirname(dirname(fileURLToPath(import.meta.url)));
const HELPER_NAME = 'dsh-desktop-kit-window-helper.exe';

function readString(config, key, fallback) {
  const value = config && typeof config === 'object' ? config[key] : undefined;
  return typeof value === 'string' && value.trim() !== '' ? value.trim() : fallback;
}

function readInt(config, key, fallback, min, max) {
  const value = config && typeof config === 'object' ? config[key] : undefined;
  const n = Number(value);
  if (!Number.isFinite(n)) return fallback;
  return Math.max(min, Math.min(max, Math.round(n)));
}

function readBool(config, key, fallback) {
  const value = config && typeof config === 'object' ? config[key] : undefined;
  return typeof value === 'boolean' ? value : fallback;
}

function rotateIfLarge(file, maxBytes) {
  try {
    if (statSync(file).size <= maxBytes) return;
    try { renameSync(file, file + '.old'); } catch { rmSync(file, { force: true }); }
  } catch { /* 文件不存在或暂时不可读：无需处理 */ }
}

function deriveStateDir(ctx) {
  try {
    const profile = ctx && typeof ctx.get === 'function' ? ctx.get('profileContext') : undefined;
    if (profile && typeof profile.dir === 'string' && profile.dir) return join(dirname(dirname(profile.dir)), 'dsh-desktop-kit');
  } catch { /* profileContext 缺失时回退环境变量 */ }
  const home = process.env.DSH_HOME && process.env.DSH_HOME.trim() !== '' ? process.env.DSH_HOME : join(process.env.USERPROFILE || process.env.HOME || '.', '.dsh');
  return join(home, 'dsh-desktop-kit');
}

function clampGeometry(raw, processName) {
  if (!raw || typeof raw !== 'object') return null;
  const x = Number(raw.x), y = Number(raw.y), w = Number(raw.width), h = Number(raw.height);
  if (![x, y, w, h].every(Number.isFinite)) return null;
  if (w < 100 || h < 100 || w > 100000 || h > 100000) return null;
  if (Math.abs(x) > 100000 || Math.abs(y) > 100000) return null;
  return { version: 1, process: processName, x: Math.round(x), y: Math.round(y), width: Math.round(w), height: Math.round(h), maximized: raw.maximized === true, updatedAt: new Date().toISOString() };
}

function readSavedState(statePath, processName) {
  try {
    if (!statSync(statePath, { throwIfNoEntry: false })) return null;
    const parsed = JSON.parse(readFileSync(statePath, 'utf8'));
    if (parsed && typeof parsed.process === 'string' && parsed.process.toLowerCase() !== processName.toLowerCase()) return null;
    return clampGeometry(parsed, processName);
  } catch { return null; }
}

function restoreWithVerbatimShell(hwnd, geometry) {
  if (!Number.isFinite(Number(hwnd)) || !geometry) return { ok: false, reason: 'no-hwnd' };
  const ps = [
    "Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class K{[DllImport(\"user32.dll\")] public static extern bool MoveWindow(IntPtr h,int x,int y,int w,int hh,bool r);}' ",
    "$h=[IntPtr]" + hwnd,
    "$ok=[K]::MoveWindow($h," + geometry.x + "," + geometry.y + "," + geometry.width + "," + geometry.height + ",$true)",
    "Write-Output ('ok=' + $ok + ' err=' + [Runtime.InteropServices.Marshal]::GetLastWin32Error())",
  ].join('; ');
  try {
    const r = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', ps], { encoding: 'utf8', timeout: 8000, windowsHide: true });
    if (r.status !== 0) return { ok: false, reason: 'ps-exit-' + r.status };
    const stdout = String(r.stdout || '');
    const match = stdout.match(/ok=(True|False)/i);
    return { ok: !!(match && match[1].toLowerCase() === 'true'), output: stdout.trim().slice(0, 200) };
  } catch (error) { return { ok: false, reason: 'ps-error' }; }
}

const managers = new WeakMap();

function createWindowMemoryManager(ctx) {
  const logger = ctx && ctx.logger ? ctx.logger : null;
  let runtime = null; // { child, logStream, stopped, restarts, restoreRequested, restoreFallbackTried }
  let current = null;
  let lastError = null;
  let helperPath = resolve(PACKAGE_DIR, 'native', 'bin', HELPER_NAME);
  try {
    const raw = readFileSync(join(PACKAGE_DIR, 'package.json'), 'utf8');
    const candidate = JSON.parse(raw)?.dsh?.windowMemory?.helper;
    if (typeof candidate === 'string' && candidate !== '' && !candidate.includes('..')) helperPath = resolve(PACKAGE_DIR, candidate);
  } catch { /* 使用默认路径 */ }

  const dataDir = (config) => resolve(config.stateDir || deriveStateDir(ctx), 'window-memory');

  const writeReceipt = (config, event) => {
    try {
      const dir = dataDir(config);
      mkdirSync(dir, { recursive: true });
      const receiptPath = join(dir, 'last-event.json');
      const tmp = receiptPath + '.tmp-' + process.pid;
      writeFileSync(tmp, JSON.stringify({ ...event, writtenAt: new Date().toISOString() }, null, 1) + '\n', 'utf8');
      renameSync(tmp, receiptPath);
    } catch { /* 回执只是诊断用途 */ }
  };

  const saveState = (config, event) => {
    const processName = readString(config, 'processName', 'DeepSeek Harness.exe');
    const state = clampGeometry(event, processName === config.processName ? processName : processName);
    if (!state) return;
    state.process = processName;
    try {
      const dir = dataDir(config);
      const statePath = join(dir, 'window-state.json');
      mkdirSync(dir, { recursive: true });
      const tmp = statePath + '.tmp-' + process.pid;
      writeFileSync(tmp, JSON.stringify(state, null, 1) + '\n', 'utf8');
      try { renameSync(tmp, statePath); } catch { writeFileSync(statePath, JSON.stringify(state, null, 1) + '\n', 'utf8'); try { rmSync(tmp, { force: true }); } catch {} }
    } catch (error) {
      logger?.warn?.('[desktop-kit] 无法写入窗口状态：' + String(error?.message || error));
    }
  };

  const launch = (config, rt) => {
    if (rt.stopped || rt.child) return;
    const processName = readString(config, 'processName', 'DeepSeek Harness.exe');
    const dir = dataDir(config);
    const statePath = join(dir, 'window-state.json');
    const logPath = join(dir, 'helper.log');
    const pollMs = readInt(config, 'pollMs', 400, 100, 5000);
    const debounceMs = readInt(config, 'debounceMs', 1200, 200, 10000);
    const restoreOnStart = readBool(config, 'restoreOnStart', true);
    const logEnabled = readBool(config, 'log', true);
    if (!statSync(helperPath, { throwIfNoEntry: false })) {
      lastError = 'helper missing: ' + helperPath;
      logger?.warn?.('[desktop-kit] ' + lastError);
      return;
    }
    mkdirSync(dir, { recursive: true });
    if (logEnabled) { rotateIfLarge(logPath, 256 * 1024); rt.logStream = createWriteStream(logPath, { flags: 'a', encoding: 'utf8' }); }
    const saved = restoreOnStart ? readSavedState(statePath, processName) : null;
    const args = ['watch', '--process', processName, '--poll', String(pollMs), '--debounce', String(debounceMs), '--parent-pid', String(process.pid)];
    rt.restoreRequested = saved ? { x: saved.x, y: saved.y, width: saved.width, height: saved.height, maximized: saved.maximized } : null;
    rt.restoreFallbackTried = false;
    if (saved) args.push('--restore-x', String(saved.x), '--restore-y', String(saved.y), '--restore-width', String(saved.width), '--restore-height', String(saved.height), '--restore-maximized', saved.maximized ? '1' : '0');
    try {
      rt.child = spawn(helperPath, args, { cwd: dir, windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
    } catch (error) {
      lastError = String(error?.message || error);
      logger?.warn?.('[desktop-kit] 无法启动窗口辅助进程：' + lastError);
      rt.child = null; return;
    }
    rt.restarts += 1;
    const proc = rt.child;
    let buffered = '';
    proc.stdout.setEncoding('utf8');
    proc.stdout.on('data', (chunk) => {
      buffered += chunk;
      let nl;
      while ((nl = buffered.indexOf('\n')) >= 0) {
        const line = buffered.slice(0, nl).trim();
        buffered = buffered.slice(nl + 1);
        if (!line) continue;
        try { rt.logStream?.write('[' + new Date().toISOString() + '] ' + line + '\n'); } catch { /* 忽略 */ }
        let event; try { event = JSON.parse(line); } catch { continue; }
        if (!event || typeof event.event !== 'string') continue;
        if (event.event === 'restore-failed' && rt.restoreRequested && !rt.restoreFallbackTried) {
          rt.restoreFallbackTried = true;
          const fb = restoreWithVerbatimShell(event.hwnd, rt.restoreRequested);
          try { rt.logStream?.write('[' + new Date().toISOString() + '] ' + JSON.stringify({ event: 'restore-fallback', hwnd: event.hwnd || 0, ...fb }) + '\n'); } catch { /* 忽略 */ }
        }
        if (event.event === 'saved' || event.event === 'adopted' || event.event === 'restored') {
          if (event.event === 'restored') { try { if (statSync(statePath, { throwIfNoEntry: false })) renameSync(statePath, statePath + '.last'); } catch { /* 首次无旧文件 */ } }
          saveState(config, event);
        }
        writeReceipt(config, event);
      }
    });
    proc.stderr.setEncoding('utf8');
    proc.stderr.on('data', (chunk) => { try { rt.logStream?.write('[' + new Date().toISOString() + '] stderr ' + chunk); } catch { /* 忽略 */ } });
    proc.on('error', (error) => { lastError = String(error?.message || error); logger?.warn?.('[desktop-kit] 窗口辅助进程错误：' + lastError); });
    proc.on('exit', (code) => {
      if (rt.child === proc) rt.child = null;
      try { rt.logStream?.end(); } catch { /* 忽略 */ }
      rt.logStream = null;
      if (rt.stopped) return;
      if (rt.restarts > 0 && rt.restarts < 3 && code !== 0) {
        rt.restartTimer = setTimeout(() => { rt.restartTimer = null; launch(config, rt); }, 1500 * rt.restarts);
        rt.restartTimer.unref?.();
      }
    });
    logger?.info?.('[desktop-kit] 窗口记忆已在后台运行（数据目录：' + dir + '）。');
  };

  const stopRuntime = (rt, label) => {
    if (!rt) return;
    rt.stopped = true;
    if (rt.restartTimer) { clearTimeout(rt.restartTimer); rt.restartTimer = null; }
    const proc = rt.child;
    rt.child = null;
    if (proc && proc.exitCode === null) { try { proc.kill(); } catch { /* 忽略 */ } }
    try { rt.logStream?.end(); } catch { /* 忽略 */ }
    rt.logStream = null;
    if (label === 'plugin-stopped') writeReceipt(currentConfig(), { event: label });
  };

  const currentConfig = () => current || {};

  return {
    /** 应用新的窗口配置：关闭则停掉辅助进程；打开或修改轮询参数则按新配置重启观察。 */
    apply(config) {
      if (process.platform !== 'win32') return { supported: false, running: false };
      const next = config && typeof config === 'object' ? { ...config } : {};
      if (next.enabled === false) {
        stopRuntime(runtime, 'window-memory-disabled');
        runtime = null;
        current = next;
        return { supported: true, running: false };
      }
      const key = JSON.stringify({ p: readString(next, 'processName', 'DeepSeek Harness.exe'), pollMs: readInt(next, 'pollMs', 400, 100, 5000), debounceMs: readInt(next, 'debounceMs', 1200, 200, 10000), restore: readBool(next, 'restoreOnStart', true), log: readBool(next, 'log', true), stateDir: next.stateDir || deriveStateDir(ctx) });
      if (runtime && runtime.key === key) { current = next; return { supported: true, running: true }; }
      stopRuntime(runtime, 'window-memory-reconfigured');
      runtime = null;
      current = next;
      lastError = null;
      runtime = { key, child: null, logStream: null, stopped: false, restarts: 0, restartTimer: null, restoreRequested: null, restoreFallbackTried: false };
      launch(next, runtime);
      return { supported: true, running: !!runtime.child };
    },
    stop() { stopRuntime(runtime, 'plugin-stopped'); runtime = null; },
    /** 供设置页展示的内存快照：是否支持、进程是否在运行、上次事件、状态文件与日志路径。 */
    status() {
      return { supported: process.platform === 'win32', running: !!(runtime && runtime.child && runtime.child.exitCode === null), error: lastError, dataDir: runtime ? dataDir(currentConfig()) : null };
    },
    runtime() { return runtime; },
  };
}

/** 读取窗口记忆的实时运行状态，与已保存/当前窗口几何，用于设置页「DSH 窗口」面板。 */
export function readWindowMemoryStatus(ctx, config = {}) {
  const dataDir = resolve(config.stateDir || deriveStateDir(ctx), 'window-memory');
  const statePath = join(dataDir, 'window-state.json');
  const processName = readString(config, 'processName', 'DeepSeek Harness.exe');
  const saved = readSavedState(statePath, processName);
  let lastEvent = null;
  try { const p = join(dataDir, 'last-event.json'); if (statSync(p, { throwIfNoEntry: false })) lastEvent = JSON.parse(readFileSync(p, 'utf8')); } catch { /* 忽略 */ }
  let current = null;
  try {
    const helperPath = resolve(PACKAGE_DIR, 'native', 'bin', HELPER_NAME);
    if (statSync(helperPath, { throwIfNoEntry: false })) {
      const r = spawnSync(helperPath, ['get', '--process', processName], { encoding: 'utf8', timeout: 2500, windowsHide: true });
      if (r.status === 0) { const parsed = JSON.parse(String(r.stdout || '{}')); if (parsed && parsed.found) current = { x: parsed.x, y: parsed.y, width: parsed.width, height: parsed.height, maximized: parsed.maximized === true, hwnd: parsed.hwnd }; }
    }
  } catch { /* 读取失败 */ }
  return { supported: process.platform === 'win32', dataDir, saved, current, lastEvent };
}

/** 对窗口执行动作（按钮）：restore=立即把当前窗口恢复到已保存几何；maximize=最大化；normal=还原。 */
export function windowMemoryAction(action, ctx, config = {}) {
  if (process.platform !== 'win32') return { ok: false, reason: 'unsupported-platform' };
  const dataDir = resolve(config.stateDir || deriveStateDir(ctx), 'window-memory');
  const statePath = join(dataDir, 'window-state.json');
  const processName = readString(config, 'processName', 'DeepSeek Harness.exe');
  if (action === 'restore') {
    const saved = readSavedState(statePath, processName);
    if (!saved) return { ok: false, reason: 'no-saved-state' };
    const info = readWindowMemoryStatus(ctx, config);
    if (!info.current || !info.current.hwnd) return { ok: false, reason: 'window-not-found' };
    const fb = restoreWithVerbatimShell(info.current.hwnd, saved);
    return { ok: fb.ok === true, reason: fb.ok ? 'ok' : (fb.reason || fb.output || 'failed') };
  }
  if (action === 'save-now') {
    const info = readWindowMemoryStatus(ctx, config);
    if (!info.current) return { ok: false, reason: 'window-not-found' };
    const state = clampGeometry(info.current, processName);
    if (!state) return { ok: false, reason: 'invalid-geometry' };
    delete state.process; state.process = processName;
    try {
      mkdirSync(dataDir, { recursive: true });
      const tmp = statePath + '.tmp-' + process.pid;
      writeFileSync(tmp, JSON.stringify(state, null, 1) + '\n', 'utf8');
      try { renameSync(tmp, statePath); } catch { writeFileSync(statePath, JSON.stringify(state, null, 1) + '\n', 'utf8'); try { rmSync(tmp, { force: true }); } catch {} }
      return { ok: true, reason: 'ok' };
    } catch (error) { return { ok: false, reason: String(error?.message || error) }; }
  }
  if (action === 'reset') {
    try { rmSync(statePath, { force: true }); rmSync(statePath + '.last', { force: true }); } catch { /* 忽略 */ }
    return { ok: true, reason: 'ok' };
  }
  return { ok: false, reason: 'unknown-action' };
}

/** 创建/复用窗口记忆控制器。 */
export function applyWindowConfig(ctx, config = {}) {
  if (process.platform !== 'win32') { ctx.logger?.warn?.('[desktop-kit] 窗口记忆仅支持 Windows，已跳过。'); return null; }
  let manager = managers.get(ctx);
  if (!manager) { manager = createWindowMemoryManager(ctx); managers.set(ctx, manager); }
  manager.apply(config || {});
  return manager;
}

/** 兼容旧入口：等同于创建控制器并应用选项。 */
export function startWindowMemory(ctx, options = {}) { return applyWindowConfig(ctx, options || {}); }
