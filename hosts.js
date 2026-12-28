'use strict';

const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');

// No shell expansion. Keep Windows path separators in quoted paths.
function parseLine(text) {
  const m = text.trim().match(/^([a-z]+)(?:\s*=\s*|\s+)(.*)$/i);
  if (!m) return;
  let token = '', quote = '';
  const args = [];
  for (let i = 0; i < m[2].length; ++i) {
    const c = m[2][i];
    if (c === '\\' && /[\s"'#]/.test(m[2][i + 1])) token += m[2][++i];
    else if (quote && c === quote) quote = '';
    else if (!quote && (c === '"' || c === "'")) quote = c;
    else if (!quote && c === '#' && !token) break;
    else if (!quote && /\s/.test(c)) {
      if (token) args.push(token);
      token = '';
    } else token += c;
  }
  if (token) args.push(token);
  if (args.length) return { key: m[1].toLowerCase(), args };
}

function pattern(glob, ignoreCase) {
  const escaped = glob.replace(/[.+^{}$()|[\]\\]/g, '\\$&');
  return new RegExp('^' + escaped.replace(/\*+/g, '.*').replace(/\?/g, '.') + '$', ignoreCase ? 'i' : '');
}

async function includeFiles(spec, base) {
  if (/^[/\\]{2}|[%\x00]|\$\{/.test(spec)) throw Error('不支持网络共享或动态 Include 路径');
  const full = path.resolve(base, spec.replace(/^~(?=[/\\])/, () => os.homedir()));
  const root = path.parse(full).root;
  let dirs = [root];
  for (const part of full.slice(root.length).split(path.sep)) {
    if (!/[*?]/.test(part)) {
      dirs = dirs.map(dir => path.join(dir, part));
      continue;
    }
    const match = pattern(part, process.platform === 'win32');
    const files = [];
    for (const dir of dirs) {
      const names = await fs.readdir(dir).catch(err => {
        if (err.code === 'ENOENT') return [];
        throw err;
      });
      for (const name of names.sort()) {
        if (name.startsWith('.') && !part.startsWith('.')) continue;
        if (match.test(name)) files.push(path.join(dir, name));
      }
    }
    dirs = files;
  }
  return dirs;
}

const networkKeys = new Set(['hostname', 'port', 'proxyjump', 'proxycommand', 'canonicalizehostname']);
const safeName = name => /^[\p{L}\p{N}\p{M}._-]+$/u.test(name) || net.isIP(name) !== 0;

async function readHosts(configPath) {
  const main = path.resolve(configPath.replace(/^~(?=[/\\])/, () => os.homedir()));
  const aliases = new Map();
  let files = 0;
  async function read(file, depth) {
    if (depth > 16 || ++files > 512) throw Error('SSH Include 层数或文件数超过限制');
    const lines = [];
    try {
      const stat = await fs.stat(file);
      if (!stat.isFile() || stat.size > 4 * 1024 * 1024) throw Error('SSH 配置文件无效或过大');
      const content = await fs.readFile(file, 'utf8');
      for (const raw of content.split(/\r?\n/)) {
        const line = parseLine(raw);
        if (!line) continue;
        const { key, args } = line;
        if (key === 'host') {
          line.patterns = args.map(s => ({ no: s.startsWith('!'), re: pattern(s.replace(/^!/, ''), true) }));
          for (const alias of args) {
            if (safeName(alias) && !aliases.has(alias.toLowerCase())) aliases.set(alias.toLowerCase(), alias);
          }
        } else if (key === 'include') {
          line.groups = [];
          for (const arg of args) {
            for (const child of await includeFiles(arg, path.dirname(main))) {
              line.groups.push(await read(child, depth + 1));
            }
          }
        } else if (key !== 'match' && !networkKeys.has(key)) continue;
        lines.push(line);
      }
    } catch (err) {
      if (depth === 0 || err.code !== 'ENOENT') throw err;
    }
    return lines;
  }
  const lines = await read(main, 0);
  return Array.from(aliases.values(), alias => {
    // OpenSSH uses the first value per option. Includes inherit their
    // parent block's condition and restore it on return.
    const options = Object.create(null);
    let skip = '', declared = false;
    function apply(group) {
      let active = true;
      for (const { key, args, patterns, groups } of group) {
        if (key === 'host') {
          const matches = patterns.filter(p => p.re.test(alias));
          active = matches.length > 0 && !matches.some(p => p.no);
          if (active && args.some(s => s.toLowerCase() === alias.toLowerCase())) declared = true;
        } else if (key === 'match') {
          active = args.length === 1 && /^all$/i.test(args[0]) ? true : null;
        } else if (active === null) {
          skip = '无法静态判断 Match 条件';
        } else if (active && key === 'include') {
          for (const child of groups) apply(child);
        } else if (active && options[key] === undefined) {
          options[key] = args[0];
        }
      }
    }
    apply(lines);
    if (!declared) return null;
    const host = (options.hostname ?? alias).replace(/%h/g, () => alias).replace(/^\[([^\]]+)\]$/, '$1');
    const port = /^\d+$/.test(options.port ?? '22') ? Number(options.port ?? 22) : 0;
    if ([options.proxyjump, options.proxycommand].some(v => v && !/^none$/i.test(v))) skip = '经跳板机或代理连接';
    if (!/^(no|false)$/i.test(options.canonicalizehostname ?? 'no')) skip = '主机名需要动态解析';
    if (!safeName(host) || port < 1 || port > 65535) skip = '无效或动态的主机名或端口';
    return { alias, host, port, skip };
  }).filter(Boolean);
}

async function checkHost(entry, timeoutMs = 2500) {
  if (entry.skip) return { state: 'unknown', ms: null, reason: entry.skip };
  const timeout = Number.isFinite(timeoutMs) ? Math.max(1, Math.min(timeoutMs, 60000)) : 2500;
  return new Promise(resolve => {
    const start = performance.now();
    const socket = new net.Socket();
    const timer = setTimeout(() => finish('offline', '连接超时'), timeout);
    let done = false;
    function finish(state, reason) {
      if (done) return;
      done = true;
      clearTimeout(timer);
      socket.destroy();
      resolve({ state, ms: state === 'online' ? Math.round(performance.now() - start) : null, reason });
    }
    socket.once('error', err => finish('offline', err.code || '无法连接'));
    try {
      socket.connect({ host: entry.host, port: entry.port }, () => finish('online', 'SSH 端口可达'));
    } catch {
      finish('unknown', '无效的连接参数');
    }
  });
}

module.exports = { readHosts, checkHost };
