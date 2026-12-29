'use strict';
const path = require('node:path');
const os = require('node:os');
const cp = require('node:child_process');
const readline = require('node:readline');
const { readHosts, checkHost } = require('./hosts');

const labels = { online: '端口可达', offline: '端口不可达', unknown: '未检测', pending: '检查中' };
const icons = { online: '$(pass-filled)', offline: '$(error)', unknown: '$(circle-outline)', pending: '$(sync~spin)' };
const health = {
  inactive: '等待当前 VS Code 窗口获得焦点',
  noTree: '未识别远程树。请展开远程资源管理器中的 SSH 列表',
  noMatch: '没有匹配到可见的主机行。请检查配置路径和主机别名',
  uiaError: 'Windows 辅助功能未能读取主机行，可以在这里查看状态',
  window: '无法匹配 VS Code 窗口',
  failed: '状态点程序未能运行。可在此列表查看端口结果',
  starting: '正在定位 SSH 主机行'
};

// Read only user preferences. A project must not be able to set probe targets.
function setting(vscode, section, name, fallback) {
  const s = vscode.workspace.getConfiguration(section).inspect(name);
  return s?.globalValue ?? s?.defaultValue ?? fallback;
}
function configPath(vscode) {
  const raw = setting(vscode, 'remote.SSH', 'configFile', '');
  const file = (raw || '~/.ssh/config').trim().replace(/^~(?=[/\\])/, () => os.homedir())
    .replace(/\$\{userHome\}|\$\{env:USERPROFILE\}|%USERPROFILE%/gi, () => os.homedir());
  if (!path.isAbsolute(file) || /^[/\\]{2}/.test(file))
    throw Error('请在 remote.SSH.configFile 中设置本地 SSH 配置文件的绝对路径');
  return path.normalize(file);
}
function byItem(item, rows) {
  const candidates = [item, item?.label, item?.label?.label, item?.alias,
    item?.name, item?.host, item?.hostName, item?.hostname, item?.target?.name,
    item?.remoteAuthority, item?.authority, item?.remoteName];
  for (const value of candidates) {
    if (typeof value !== 'string') continue;
    const key = value.replace(/^ssh-remote\+/, '').toLowerCase();
    const match = rows.find(row => row.alias.toLowerCase() === key);
    if (match) return match;
  }
}
const excludedReason = '已从检测中排除';
const reasonCodes = new Map([
  [excludedReason, 'excluded'], ['经跳板机或代理连接', 'proxy'],
  ['连接超时', 'timeout'], ['ETIMEDOUT', 'timeout'], ['ECONNREFUSED', 'refused'],
  ['ENOTFOUND', 'dns'], ['EAI_AGAIN', 'dns'], ['EAI_NODATA', 'dns'], ['EAI_NONAME', 'dns'],
  ['ENETDOWN', 'network'], ['ENETUNREACH', 'network'], ['EHOSTDOWN', 'network'],
  ['EHOSTUNREACH', 'network'], ['ECONNRESET', 'network'], ['EADDRNOTAVAIL', 'network']
]);
function latency({state, ms}) {
  return state === 'online' && Number.isInteger(ms) && ms >= 0 && ms <= 0x7fffffff ? ms : null;
}
function wire(pid, focused, rows, light = false, indent = 8) {
  // Keep addresses, ports and raw diagnostics out of the renderer.
  const items = focused ? rows.map(row => {
    const { alias, state, reason } = row;
    const reasonCode = state === 'online' || state === 'pending' ? '' : (reasonCodes.get(reason) ?? 'unknown');
    return {alias, state, ms: latency(row), reasonCode};
  }) : [];
  const spacing = Number.isInteger(indent) ? Math.min(40, Math.max(4, indent)) : 8;
  return JSON.stringify({pid, focused, light: !!light, indent: spacing, rows: items}) + '\n';
}
async function checkAll(hosts, timeout, excluded, probe, valid, update) {
  let next = 0;
  async function worker() {
    while (next < hosts.length && valid()) {
      const row = hosts[next++];
      const reason = excluded.has(row.alias.toLowerCase()) ? excludedReason : row.skip;
      let result;
      try {
        result = reason ? {state:'unknown', reason} : await probe(row, timeout);
      } catch {
        result = {state:'unknown', reason:'检测失败'};
      }
      if (!valid()) return;
      // Replace the entire observation at once, including on timeout and skipped probes.
      Object.assign(row, {state: result.state, ms: latency(result), reason: result.reason || ''});
      update();
    }
  }
  await Promise.all(Array.from({length: Math.min(5,hosts.length)}, worker));
}

function activate(context) {
  const vscode = require('vscode');
  const {window, commands, workspace, ConfigurationTarget} = vscode;
  const opt = (key, fallback) => setting(vscode, 'sshRowStatus', key, fallback);
  const register = (name, fn) => context.subscriptions.push(commands.registerCommand('sshRowStatus.'+name, fn));
  let running = false, disposed = false, render, generation = 0, rows = [], refreshTimer, sendTimer;
  let lastCheck = 0, diagnostic = health.starting, errorMessage = '', task, lastPayload;
  const pid = Number(process.env.VSCODE_PID) || process.ppid;
  function send() {
    clearTimeout(sendTimer);
    sendTimer = undefined;
    if (!render?.stdin?.writable || render.stdin.destroyed) return;
    const kind = window.activeColorTheme?.kind;
    const light = kind != null && (kind === vscode.ColorThemeKind?.Light || kind === vscode.ColorThemeKind?.HighContrastLight);
    const payload = wire(pid, running && window.state.focused, rows, light,
      setting(vscode, 'workbench.tree', 'indent', 8));
    if (payload === lastPayload) return;
    lastPayload = payload;
    render.stdin.write(payload);
  }
  function queue() { if (!sendTimer) sendTimer = setTimeout(send, 125); }
  function startRenderer() {
    diagnostic = health.starting;
    lastPayload = undefined;
    let child;
    const failed = () => {
      if (render !== child) return;
      render = undefined;
      diagnostic = health.failed;
      if (child && !child.killed && child.exitCode === null) child.kill();
      void window.showWarningMessage('SSH 行状态 · ' + diagnostic, '查看结果')
        .then(answer => { if (answer) void details(); });
    };
    try {
      child = cp.spawn(context.asAbsolutePath('Overlay.exe'), [], {
        windowsHide: true, shell:false, stdio:['pipe','pipe','ignore']
      });
    } catch {
      failed();
      return;
    }
    render = child;
    child.on('error', failed);
    child.on('exit', failed);
    if (!child.stdin || !child.stdout) { failed(); return; }
    child.stdin.on('error', failed);
    child.stdout.on('error', failed);
    const input = readline.createInterface({input: child.stdout});
    input.on('error', failed);
    input.on('line', line => {
      if (child !== render) return;
      const [status, count] = line.split(' ');
      diagnostic = status === 'visible' ? '已匹配 ' + Number(count) + ' 个可见主机行' : health[status] || health.starting;
    });
    send();
  }
  function stopRenderer() {
    const child = render;
    render = undefined;
    if (!child) return;
    child.stdin.end();
    const timer = setTimeout(() => {
      if (child.exitCode === null && !child.killed) child.kill();
    }, 1200);
    timer.unref();
    child.once('exit', () => clearTimeout(timer));
  }
  function pause() {
    generation++;
    task = undefined;
    clearTimeout(refreshTimer);
    clearTimeout(sendTimer);
    sendTimer = undefined;
    send();
  }
  function schedule() {
    clearTimeout(refreshTimer);
    if (running && window.state.focused) {
      const period = Math.max(15, Math.min(3600, Number(opt('interval',60)) || 60)) * 1000;
      refreshTimer = setTimeout(refresh, Math.max(0, lastCheck + period - Date.now()));
    }
  }
  async function refresh() {
    if (!running || !window.state.focused) return;
    if (task) return task;
    clearTimeout(refreshTimer);
    const key = ++generation;
    const valid = () => running && key === generation && window.state.focused;
    task = Promise.resolve().then(async () => {
      const hosts = await readHosts(configPath(vscode));
      if (!valid()) return;
      errorMessage = hosts.length ? '' : '没有找到显式 Host 别名';
      const excluded = new Set(opt('exclude', []).map(x=>String(x).toLowerCase()));
      const old = new Map(rows.map(row=>[row.alias, row]));
      rows = hosts.map(entry => {
        const reason = excluded.has(entry.alias.toLowerCase()) ? excludedReason : entry.skip;
        if (reason) return {...entry, state:'unknown', ms:null, reason};
        const prev = old.get(entry.alias);
        // An unchanged endpoint keeps its last completed result until the replacement arrives.
        if (prev && entry.host === prev.host && entry.port === prev.port &&
            (prev.state === 'online' || prev.state === 'offline'))
          return {...entry, state:prev.state, ms:latency(prev), reason:prev.reason};
        return {...entry, state:'pending', ms:null, reason:''};
      });
      send();
      await checkAll(rows, Math.max(500,Math.min(15000,Number(opt('timeout',3000)) || 3000)),
        excluded, checkHost, valid, queue);
    }).catch(err => {
      if (!valid()) return;
      rows = [];
      errorMessage = err.code === 'ENOENT' ? '找不到 SSH 配置文件，请检查 remote.SSH.configFile' :
        '无法读取 SSH 配置。' + String(err.code || err.message);
    }).finally(() => {
      if (key !== generation) return;
      task = undefined;
      lastCheck = Date.now();
      send();
      schedule();
    });
    return task;
  }
  async function details(item) {
    if (!running) {
      void window.showInformationMessage('SSH 行状态已关闭。通过命令“SSH 行状态: 启用状态点”开启。');
      return;
    }
    if (!rows.length && task) await task;
    if (!running) return;
    if (errorMessage) { void window.showWarningMessage(errorMessage); return; }
    const match = byItem(item, rows);
    const when = lastCheck ? new Date(lastCheck).toLocaleTimeString() : '首次检测中';
    const list = (match ? [match] : rows).map(row => ({
      label: icons[row.state] + ' ' + row.alias,
      description: labels[row.state] + (row.ms != null ? ' · ' + row.ms + ' ms' : ''),
      detail: row.host + '  ·  TCP ' + row.port + (row.reason ? '  ·  ' + row.reason : '')
    }));
    void window.showQuickPick(list, {
      title:'SSH 行状态   ·   ' + diagnostic,
      placeHolder:'上次完成 ' + when + '   ·   仅测 TCP 端口，未验证登录',
      matchOnDescription:true, matchOnDetail:true
    });
  }
  function syncSettings() {
    if (disposed) return;
    const allowed = process.platform === 'win32'
      && workspace.getConfiguration('sshRowStatus').inspect('enabled')?.globalValue === true;
    void commands.executeCommand('setContext', 'sshRowStatus.enabled', allowed);
    running = allowed;
    rows = []; lastCheck = 0; errorMessage = '';
    pause();
    if (!running) { stopRenderer(); return; }
    if (window.state.focused) {
      if (!render) startRenderer();
      void refresh();
    }
  }
  register('start', async () => {
    if (process.platform !== 'win32') { void window.showWarningMessage('当前实验版仅支持 Windows 桌面 VS Code。'); return; }
    const agree = await window.showInformationMessage(
      '启用后，VS Code 窗口在前台时会定期检查用户 SSH 配置中的所有直连主机，包括已折叠的主机。扩展会运行本地 Windows 辅助程序定位主机行。不会登录或修改 SSH 配置。可先在用户设置中排除指定别名。是否启用？',
      {modal:true}, '启用');
    if (agree === '启用') await workspace.getConfiguration('sshRowStatus').update('enabled', true, ConfigurationTarget.Global);
  });
  register('stop', () => workspace.getConfiguration('sshRowStatus').update('enabled', false, ConfigurationTarget.Global));
  register('details', () => details());
  register('inspect', item => details(item));
  register('refresh', async () => {
    if (running && !render) startRenderer();
    await refresh();
    if (errorMessage) void window.showWarningMessage(errorMessage);
  });
  context.subscriptions.push(
    window.onDidChangeActiveColorTheme(send),
    window.onDidChangeWindowState(state => {
      if (!running) return;
      if (!state.focused) { pause(); return; }
      if (!render && diagnostic !== health.failed) startRenderer();
      send();
      schedule();
    }),
    workspace.onDidChangeConfiguration(event => {
      if (event.affectsConfiguration('sshRowStatus') || event.affectsConfiguration('remote.SSH.configFile')) syncSettings();
      else if (event.affectsConfiguration('workbench.tree.indent')) send();
    }),
    {dispose() { disposed = true; running = false; pause(); stopRenderer(); }}
  );
  syncSettings();
}
module.exports = { activate, byItem, wire, checkAll, configPath };
