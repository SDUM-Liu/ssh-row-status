'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const net = require('node:net');
const { once } = require('node:events');
const { readHosts, checkHost } = require('./hosts');

// The config and Includes live entirely in memory, never in the user's ~/.ssh.
function fixture(t, config, includes = {}) {
  const base = path.resolve('fictional-config');
  const files = new Map(Object.entries({ config, ...includes })
    .map(([name, text]) => [path.join(base, name), text]));
  t.mock.method(fs, 'stat', async file => {
    if (!files.has(file)) throw Object.assign(Error('missing'), { code: 'ENOENT' });
    return { isFile: () => true, size: files.get(file).length };
  });
  t.mock.method(fs, 'readFile', async file => files.get(file));
  t.mock.method(fs, 'readdir', async dir =>
    [...files.keys()].filter(file => path.dirname(file) === dir).map(file => path.basename(file)));
  return readHosts(path.join(base, 'config'));
}

test('explicit aliases only, first value wins, comments, globs and exclusions', async t => {
  const rows = await fixture(t, [
    '\uFEFF# Host ignored',
    'hOsT gpu1 "gpu2" GPU3 # test',
    ' HostNAME = %h.example.invalid',
    'HOST gpu? !gpu2',
    ' Port=2222',
    'Host GPU1',
    ' HostName wrong.invalid',
    'Host *',
    ' Port 2200',
    'Host !ignored *'
  ].join('\r\n'));
  assert.deepEqual(rows, [
    { alias: 'gpu1', host: 'gpu1.example.invalid', port: 2222, skip: '' },
    { alias: 'gpu2', host: 'gpu2.example.invalid', port: 2200, skip: '' },
    { alias: 'GPU3', host: 'GPU3.example.invalid', port: 2222, skip: '' }
  ]);
});

test('quoted Include, wildcard ordering, conditional Include, IPv6 default port', async t => {
  const rows = await fixture(t, 'Include "my hosts/*.conf" missing\nHost gpu\nInclude extra', {
    'my hosts/b.conf': 'Host cpu\nHostName ::1',
    'my hosts/a.conf': 'Host gpu\nHostname 127.0.0.1',
    'my hosts/ignore.txt': 'Host hidden',
    extra: 'Port 2222\nHost other\nHostName somewhere.invalid'
  });
  assert.deepEqual(rows, [
    { alias: 'gpu', host: '127.0.0.1', port: 2222, skip: '' },
    { alias: 'cpu', host: '::1', port: 22, skip: '' }
  ]);
});

test('recursive Include is bounded', async t => {
  await assert.rejects(fixture(t, 'Include config'), /Include/);
});

test('proxies and invalid addresses are never contacted', async t => {
  const rows = await fixture(t, 'Host a\nProxyJump j\nHost b\nProxyCommand ssh -W %h:%p j\nHost c\nPort 70000\nHost d\nHostname %n');
  const connect = t.mock.method(net.Socket.prototype, 'connect', () => { throw Error('unexpected TCP'); });
  assert.equal(rows.length, 4);
  for (const entry of rows) {
    assert.ok(entry.skip);
    assert.equal((await checkHost(entry)).state, 'unknown');
  }
  assert.equal(connect.mock.calls.length, 0);
});

test('Match exec conditions are not evaluated', async t => {
  const [entry] = await fixture(t, 'Host a\nMatch exec "unused"\nProxyCommand dummy');
  assert.match(entry.skip, /Match/);
});

test('TCP reachability without sending application data, then closed port', async t => {
  let received = 0;
  const server = net.createServer(client => {
    client.on('data', chunk => { received += chunk.length; });
  });
  t.after(() => { if (server.listening) server.close(); });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  const entry = { host: '127.0.0.1', port: server.address().port };
  const up = await checkHost(entry, 1500);
  assert.equal(up.state, 'online');
  assert.ok(Number.isInteger(up.ms));
  await new Promise(resolve => server.close(resolve));
  assert.equal(received, 0);
  assert.equal((await checkHost(entry, 1500)).state, 'offline');
});
