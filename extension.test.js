'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { byItem, wire, checkAll, configPath, activate } = require('./extension');
const { EventEmitter } = require('node:events');
const cp = require('node:child_process');
const fs = require('node:fs/promises');
const Module = require('node:module');
const { PassThrough } = require('node:stream');
const { setTimeout: wait } = require('node:timers/promises');

test('inspector matches aliases exactly, unknown signature falls back to the full list', () => {
  const rows = [{alias:'GPU-1'}, {alias:'gpu-10'}];
  assert.equal(byItem({label:{label:'gpu-1'}},rows),rows[0]);
  assert.equal(byItem({remoteAuthority:'ssh-remote+gpu-10'},rows),rows[1]);
  assert.equal(byItem(null,rows),undefined);
  assert.equal(byItem({name:'gpu'},rows),undefined);
});
test('renderer receives only aliases and observations when focused, with safe theme defaults', () => {
  const rows = [{alias:'计算机A',host:'private.invalid',port:22,state:'online',ms:0,reason:'private'}];
  assert.deepEqual(JSON.parse(wire(42,true,rows)),{
    pid:42,focused:true,light:false,indent:8,rows:[{alias:'计算机A',state:'online',ms:0,reasonCode:''}]
  });
  assert.deepEqual(JSON.parse(wire(42,false,rows)).rows,[]);
  assert.equal(JSON.parse(wire(42,true,rows,true,500)).indent,40);
  assert.equal(JSON.parse(wire(42,true,rows,false,0)).indent,4);
  assert.equal(JSON.parse(wire(42,true,rows,false,NaN)).indent,8);
});
test('non-reachable hosts never leak stale timings or raw failure details', () => {
  const samples = [
    ['offline','连接超时','timeout'], ['offline','ETIMEDOUT','timeout'],
    ['offline','ECONNREFUSED','refused'], ['offline','ENOTFOUND','dns'],
    ['offline','EAI_AGAIN','dns'], ['offline','ENETUNREACH','network'],
    ['unknown','经跳板机或代理连接','proxy'], ['unknown','已从检测中排除','excluded'],
    ['offline','private.invalid:22','unknown'], ['pending','ENOTFOUND','']
  ];
  for (const [state,reason,reasonCode] of samples) {
    const row = {alias:'lab',host:'private.invalid',port:22,state,ms:25,reason};
    assert.deepEqual(JSON.parse(wire(42,true,[row])).rows[0],{alias:'lab',state,ms:null,reasonCode});
  }
  for (const ms of [undefined, null, '4', -1, 3.2, Infinity, NaN, 2147483648]) {
    assert.equal(JSON.parse(wire(42,true,[{alias:'lab',state:'online',ms}])).rows[0].ms,null);
  }
});
test('a refresh replaces the old result atomically and cancellation discards late results', async () => {
  const row = {alias:'lab', state:'online',ms:22,reason:'OK'};
  let resolve, active=true;
  const probe = () => new Promise(done=>{resolve=done;});
  const frames=[];
  const check = () => checkAll([row],500,new Set(),probe,()=>active,()=>frames.push({...row}));
  const first = check();
  assert.equal(frames.length,0);
  assert.equal(row.ms,22);
  resolve({state:'offline',reason:'ETIMEDOUT'});
  await first;
  assert.deepEqual(frames,[{alias:'lab',state:'offline',ms:null,reason:'ETIMEDOUT'}]);
  const second = check();
  active=false;
  resolve({state:'online',ms:10});
  await second;
  assert.equal(frames.length,1);
  assert.equal(row.ms,null);
  active=true;
  await checkAll([row],500,new Set(),async()=>{throw Error('private.invalid')},()=>active,()=>{});
  assert.equal(row.state,'unknown');
  assert.equal(row.ms,null);
  assert.equal(JSON.parse(wire(42,true,[row])).rows[0].reasonCode,'unknown');
});
test('workspace settings cannot supply a path', () => {
  const userPath = path.resolve('fictional', 'config');
  const mock = value=>({workspace:{getConfiguration:()=>({inspect:()=>({globalValue:value,workspaceValue:'evil'})})}});
  assert.equal(configPath(mock(userPath)),userPath);
  assert.throws(()=>configPath(mock('relative-config')));
  assert.throws(()=>configPath(mock('//networkshare/config')));
});
test('concurrency, exclusions, proxy skips and cancellation', async () => {
  let active=0, high=0, calls=0;
  const probe = async () => {
    active++; calls++; high=Math.max(active,high);
    await wait(2); active--; return {state:'online'};
  };
  const rows = Array.from({length:16},(_,i)=>({alias:'Host'+i}));
  rows[1].skip='ProxyJump';
  await checkAll(rows,1500,new Set(['host3']),probe,()=>true,()=>{});
  assert.equal(calls,14); assert.equal(high,5);
  assert.equal(rows[1].state,'unknown');
  assert.equal(rows[3].state,'unknown');
  await checkAll(rows,1500,new Set(),probe,()=>false,()=>assert.fail());
  assert.equal(calls,14);
});
test('inactive by default, opt-in starts renderer, focus and stop clear it', {skip:process.platform!=='win32'}, async t => {
  const fakePath = path.resolve('fake-test-config');
  const prefs = {configFile:fakePath};
  const handlers=new Map(), frames=[], settings=[], subscriptions=[];
  let focus, change, theme, show, ended=false, reads=0, launches=0;
  const noop = {dispose(){}};
  const api = {
    ConfigurationTarget:{Global:1},
    ColorThemeKind:{Light:1,Dark:2,HighContrast:3,HighContrastLight:4},
    commands:{
      registerCommand(name,fn) { handlers.set(name,fn); return noop; },
      executeCommand(id,key,value) { settings.push([id,key,value]); }
    },
    window: {
      state:{focused:true},
      activeColorTheme:{kind:2},
      onDidChangeActiveColorTheme(fn) {theme=fn;return noop;},
      onDidChangeWindowState(fn) {focus=fn;return noop;},
      showInformationMessage:async (msg,opts,button)=>button,
      showQuickPick:async list=>{show=list;},
      showWarningMessage:async msg=>assert.fail(msg)
    },
    workspace:{
      getConfiguration:()=>({
        inspect:key=>({globalValue:prefs[key],defaultValue:key==='enabled'?true:undefined,workspaceValue:true}),
        update:async (k,v)=>{prefs[k]=v; change({affectsConfiguration:()=>true});}
      }),
      onDidChangeConfiguration(fn) {change=fn;return noop;}
    }
  };
  const load = Module._load;
  t.mock.method(Module,'_load',function (name,...args) {
    return name==='vscode' ? api : load.call(this,name,...args);
  });
  t.mock.method(fs,'stat',async file=>{assert.equal(file,fakePath); return {isFile:()=>true,size:26};});
  t.mock.method(fs,'readFile',async ()=>{reads++;return 'Host gpu1\n ProxyJump skipped';});
  t.mock.method(cp,'spawn',()=>{
    launches++;
    const proc=new EventEmitter();
    proc.stdin=new PassThrough(); proc.stdout=new PassThrough();
    proc.stdin.on('data',line=>frames.push(JSON.parse(line.toString())));
    proc.stdin.on('end',()=>{ended=true;proc.stdout.end();proc.emit('exit',0);});
    return proc;
  });
  activate({subscriptions,asAbsolutePath:x=>x});
  t.after(()=>subscriptions.forEach(x=>x.dispose()));
  const invoke = cmd=>handlers.get('sshRowStatus.'+cmd)();
  assert.equal(launches,0); assert.equal(reads,0);
  await invoke('start'); await wait(25);
  assert.equal(launches,1); assert.equal(reads,1);
  assert.deepEqual(frames.at(-1).rows,[{alias:'gpu1',state:'unknown',ms:null,reasonCode:'proxy'}]);
  assert.equal(frames.at(-1).light,false);
  assert.equal(frames.at(-1).indent,8);
  const count = frames.length;
  for (const kind of [1,1,4,3,2]) {
    api.window.activeColorTheme={kind}; theme(api.window.activeColorTheme);
    assert.equal(frames.at(-1).light,kind===1||kind===4);
  }
  assert.equal(frames.length,count+2);
  prefs.indent=17;
  change({affectsConfiguration:key=>key==='workbench.tree.indent'});
  assert.equal(frames.at(-1).indent,17);
  assert.equal(reads,1);
  assert.equal(launches,1);
  const seen=frames.length;
  await invoke('refresh');
  assert.equal(reads,2);
  assert.equal(frames.length,seen);
  await invoke('details');
  assert.equal(show.length,1);
  api.window.state.focused=false; focus(api.window.state);
  assert.equal(frames.at(-1).focused,false); assert.equal(frames.at(-1).rows.length,0);
  api.window.activeColorTheme={kind:4}; theme(api.window.activeColorTheme);
  assert.equal(frames.at(-1).light,true);
  assert.deepEqual(frames.at(-1).rows,[]);
  api.window.state.focused=true; focus(api.window.state);
  assert.equal(frames.at(-1).rows.length,1);
  await invoke('stop'); await wait(15);
  assert.equal(ended,true); assert.equal(settings.at(-1)[2],false);
});
