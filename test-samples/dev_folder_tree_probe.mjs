// 文件夹目录树的离线验证：假宿主 + 真实的 renderFolder，逐层展开到第 5 层。
//
// 为什么要这样测：宿主是单实例的，用户正在用安装版，不能起第二个实例；
// 而展开逻辑全在渲染层，把 host 换成假的就能完整验证（点击、缩进、层数上限、空目录）。
//
// 用法：node test-samples/dev_folder_tree_probe.mjs [--out shot.png]
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..');
const argv = process.argv.slice(2);
let out = '';
for (let i = 0; i < argv.length; i++) if (argv[i] === '--out') out = argv[++i];

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'qp_ft_'));
const bundle = path.join(dir, 'bundle.js');
const html = path.join(dir, 'index.html');

await build({
  entryPoints: [path.join(here, 'dev_folder_tree_entry.ts')],
  bundle: true,
  format: 'iife',
  globalName: 'QPTest',
  platform: 'browser',
  target: 'chrome110',
  outfile: bundle,
  logLevel: 'silent',
  loader: { '.woff2': 'file', '.png': 'file' }
});

fs.copyFileSync(path.join(root, 'src/renderer/styles/style.css'), path.join(dir, 'style.css'));

fs.writeFileSync(html, `<!doctype html><html><head><meta charset="utf-8">
<link rel="stylesheet" href="style.css">
<style>html,body{margin:0;height:100%;background:#181818}
#wrap{height:100vh;display:flex;flex-direction:column}
.preview-body{flex:1 1 auto;min-height:0}
.preview-bar{flex:0 0 auto}
</style></head><body>
<div id="wrap">
  <div class="preview-body scroll-mode" id="body"></div>
  <div class="preview-bar" id="bar"></div>
</div>
<script>
// ---- 假宿主：只实现文件夹预览用到的两条消息 ----
var ROOT = 'D:\\\\t\\\\root';
function d(name){ return { name: name, size: 0, dir: true, modified: '2023-09-19 15:01' }; }
function f(name, size){ return { name: name, size: size, dir: false, modified: '2023-09-19 15:01' }; }
var FS = {};
FS[ROOT] = [d('项目A'), d('项目B'), f('readme.txt', 1234), f('说明.docx', 2048)];
FS[ROOT + '\\\\项目A'] = [d('L2'), f('a.docx', 4096)];
FS[ROOT + '\\\\项目A\\\\L2'] = [d('L3'), f('b.docx', 4096)];
FS[ROOT + '\\\\项目A\\\\L2\\\\L3'] = [d('L4')];
FS[ROOT + '\\\\项目A\\\\L2\\\\L3\\\\L4'] = [d('L5')];
FS[ROOT + '\\\\项目A\\\\L2\\\\L3\\\\L4\\\\L5'] = [d('L6'), f('deep.txt', 10)];
FS[ROOT + '\\\\项目B'] = [];

window.__listeners = [];
window.__logs = [];
window.chrome = { webview: {
  addEventListener: function(type, cb){ if (type === 'message') window.__listeners.push(cb); },
  postMessage: function(raw){
    var msg = JSON.parse(raw);
    function reply(o){ setTimeout(function(){ window.__listeners.forEach(function(cb){ cb({ data: JSON.stringify(o) }); }); }, 0); }
    if (msg.type === 'folderStat') {
      reply({ type:'folderStatResult', id: msg.id, ok:true, path: msg.path, size: 56623104,
              files: 8, dirs: 2, truncated:false, elapsedMs: 12,
              created:'2023-09-12 10:00', modified:'2023-09-19 15:01',
              entriesTotal: FS[msg.path] ? FS[msg.path].length : 0,
              entries: FS[msg.path] || [] });
    } else if (msg.type === 'folderList') {
      var list = FS[msg.path];
      if (!list) { reply({ type:'folderListResult', id: msg.id, ok:false, error:'文件夹不存在', path: msg.path }); return; }
      reply({ type:'folderListResult', id: msg.id, ok:true, path: msg.path, total: list.length, entries: list });
    } else if (msg.type === 'log') {
      window.__logs.push(msg.message);
    }
  }
}};

window.__test = {
  rows: function(){
    return [].slice.call(document.querySelectorAll('.fv-table tbody tr')).map(function(tr){
      var pad = tr.querySelector('.fv-pad');
      var tw = tr.querySelector('.fv-tw');
      return {
        cls: tr.className,
        text: (tr.innerText || '').replace(/\\s+/g, ' ').trim(),
        pad: pad ? pad.style.width : '',
        tw: tw ? (tw.textContent || (tw.classList.contains('fv-tw-off') ? '(off)' : '')) : ''
      };
    });
  },
  clickDir: function(name){
    var tr = [].slice.call(document.querySelectorAll('tr.fv-dir')).filter(function(t){
      return (t.innerText || '').indexOf(name) >= 0;
    })[0];
    if (!tr) return false;
    tr.click();
    return true;
  }
};
</script>
<script src="bundle.js"></script>
<script>
QPTest.renderPreview(
  { path: ROOT, name: 'root', ext: '', category: 'folder', size: 0 },
  document.getElementById('body'),
  document.getElementById('bar')
).then(function(){ window.__ready = true; }, function(e){ window.__err = String(e && e.message || e); });
</script>
</body></html>`);

const chrome = [
  'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe'
].find((p) => fs.existsSync(p));
if (!chrome) { console.error('找不到 Chrome/Edge'); process.exit(1); }

const port = 9455;
const proc = spawn(chrome, [
  '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
  '--user-data-dir=' + path.join(dir, 'prof'),
  '--window-size=1180,760',
  '--remote-debugging-port=' + String(port),
  'file:///' + html.replace(/\\/g, '/')
], { stdio: 'ignore' });

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const get = (u) => new Promise((res, rej) => {
  http.get(u, (r) => { let s = ''; r.on('data', (c) => { s += c; }); r.on('end', () => res(s)); }).on('error', rej);
});

let list = [];
for (let i = 0; i < 40; i++) {
  try { list = JSON.parse(await get(`http://127.0.0.1:${port}/json/list`)); } catch { list = []; }
  if (list.some((t) => t.type === 'page')) break;
  await sleep(250);
}
const target = list.find((t) => t.type === 'page');
if (!target) { console.error('没有页面 target'); proc.kill(); process.exit(1); }

const ws = new WebSocket(target.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
let seq = 0;
const pending = new Map();
ws.onmessage = (ev) => {
  const m = JSON.parse(ev.data);
  if (m.id && pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); }
};
const send = (method, params) => new Promise((res) => {
  const id = ++seq; pending.set(id, res); ws.send(JSON.stringify({ id, method, params }));
});
async function evaluate(expr) {
  const r = await send('Runtime.evaluate', { expression: expr, returnByValue: true, awaitPromise: true });
  if (r.result?.exceptionDetails) throw new Error(JSON.stringify(r.result.exceptionDetails));
  return r.result?.result?.value;
}

for (let i = 0; i < 40; i++) {
  if (await evaluate('!!window.__ready || !!window.__err')) break;
  await sleep(200);
}
const err = await evaluate('window.__err || null');
if (err) console.error('页面报错：' + err);

const dump = async (tag) => {
  const rows = await evaluate('window.__test.rows()');
  console.log('\n===== ' + tag + ' =====');
  for (const r of rows) console.log(r.pad.padEnd(6), r.tw.padEnd(6), r.text);
  return rows;
};

await dump('初始（顶层 4 项）');

// 逐层展开：项目A → L2 → L3 → L4 → L5（L5 已是第 5 层，应无箭头）
for (const name of ['项目A', 'L2', 'L3', 'L4', 'L5']) {
  const ok = await evaluate(`window.__test.clickDir(${JSON.stringify(name)})`);
  if (!ok) { console.error('点不到目录：' + name); break; }
  await sleep(260);
  await dump('展开 ' + name);
}

// 再点一次 L5：第 5 层不该再展开（无箭头、无子行）
const before = (await evaluate('window.__test.rows()')).length;
await evaluate(`window.__test.clickDir('L5')`);
await sleep(260);
const after = (await evaluate('window.__test.rows()')).length;
console.log(`\n第 5 层再点击：行数 ${before} → ${after}` + (before === after ? '（未展开，符合上限）' : '（意外展开了！）'));

// 收起项目A：子行应当全部消失
await evaluate(`window.__test.clickDir('项目A')`);
await sleep(260);
const collapsed = await dump('收起 项目A');

// 空目录
await evaluate(`window.__test.clickDir('项目B')`);
await sleep(260);
await dump('展开 空目录 项目B');

if (out) {
  const shot = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
  fs.writeFileSync(out, Buffer.from(shot.result.data, 'base64'));
  console.log('screenshot -> ' + out);
}

console.log('\n页面日志：');
for (const l of await evaluate('window.__logs')) console.log('  ' + l);

ws.close();
proc.kill();
await sleep(400);
try { fs.rmSync(dir, { recursive: true, force: true }); } catch { }
