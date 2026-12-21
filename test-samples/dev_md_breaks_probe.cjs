// 离线验证 Markdown 段内换行：按 GFM breaks 语义，源码里每个换行都应在预览里断行。
// 用法：node test-samples/dev_md_breaks_probe.mjs
const fs = require('fs');
const path = require('path');
const os = require('os');
const { JSDOM } = require('jsdom');

const ROOT = path.resolve(__dirname, '..');
const dom = new JSDOM('<!doctype html><html><body></body></html>', { pretendToBeVisual: true });
for (const k of ['window', 'document', 'DOMParser', 'Node', 'Element', 'HTMLElement',
  'Blob', 'MutationObserver', 'getComputedStyle', 'Text', 'Event', 'CustomEvent']) {
  if (dom.window[k]) global[k] = dom.window[k];
}
global.requestAnimationFrame = (fn) => setTimeout(fn, 0);
global.cancelAnimationFrame = () => {};

const esbuild = require('esbuild');
const bundle = path.join(os.tmpdir(), 'qp_md_breaks_' + Date.now() + '.cjs');
esbuild.buildSync({
  entryPoints: [path.join(ROOT, 'src/renderer/lib/markdown.ts')],
  bundle: true, outfile: bundle, format: 'cjs', platform: 'browser',
  mainFields: ['browser', 'module', 'main'], logLevel: 'error'
});
const { renderMarkdownViewer } = require(bundle);

const MD = [
  '# 标题没换行',
  '',
  '第一行文字',
  '第二行文字',
  '第三行文字',
  '',
  '带两个空格结尾的第一行  ',
  '第二行（硬换行）',
  '',
  '行内有**粗体**跨',
  '**两行的粗体**结束',
  '',
  '- 列表第一行',
  '  列表续行一',
  '  列表续行二',
  '',
  '> 引用第一行',
  '> 引用第二行',
  '',
  '| 列A | 列B |',
  '| --- | --- |',
  '| a1 | b1 |',
  '',
  '```js',
  'const a = 1;',
  'const b = 2;',
  '```',
  ''
].join('\n');

(async () => {
  global.fetch = async () => ({
    ok: true,
    arrayBuffer: async () => {
      const b = Buffer.from(MD, 'utf8');
      return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength);
    }
  });
  const body = document.createElement('div');
  const bar = document.createElement('div');
  await renderMarkdownViewer('C:/tmp/breaks.md', body, bar, { stale: () => false });

  const $ = (s) => body.querySelector(s);
  const pHtml = $('.md-p') ? $('.md-p').innerHTML : '';
  const pAll = Array.from(body.querySelectorAll('.md-p'));
  const li = $('.md-li');
  const quote = $('.md-quote');
  const pre = $('.md-pre code');
  const tableTd = $('.md-table tbody td');

  console.log('--- 段落 innerHTML ---');
  pAll.forEach((p, i) => console.log(`  p[${i}]: ${p.innerHTML}`));
  console.log('--- 列表项 ---\n  ' + (li ? li.innerHTML : '(无)'));
  console.log('--- 引用 ---\n  ' + (quote ? quote.innerHTML : '(无)'));
  console.log('--- 表格首格 ---\n  ' + (tableTd ? tableTd.innerHTML : '(无)'));
  console.log('--- 代码块 textContent ---\n  ' + JSON.stringify(pre ? pre.textContent : '(无)'));

  const errs = [];
  // 1) 普通段落：三行都要断行
  if (!pAll[0] || (pAll[0].innerHTML.match(/<br>/g) || []).length !== 2) errs.push('p[0] 应有 2 个 <br>');
  // 2) 粗体跨行不能被 \n→<br> 搅乱：应当是一个 <strong> 且中间带 <br>
  if (!/<strong>粗体<\/strong>/.test(body.innerHTML)) errs.push('粗体解析异常');
  if (!/<strong>两行的粗体<\/strong>/.test(body.innerHTML)) errs.push('跨行后的粗体解析异常');
  // 3) 列表续行仍是断行，且只有一个 <br>（不能双份）
  if (!li || (li.innerHTML.match(/<br>/g) || []).length !== 2) errs.push('列表项应有 2 个 <br>');
  if (/<br><br>/.test(body.innerHTML)) errs.push('出现了 <br><br> 双份换行');
  // 4) 引用两行断行
  if (!quote || !/<br>/.test(quote.innerHTML)) errs.push('引用未断行');
  // 5) 表格单元格不受影响（无 <br>）
  if (tableTd && /<br>/.test(tableTd.innerHTML)) errs.push('表格单元格不应出现 <br>');
  // 6) 代码块原样保留换行（内部不是 <br>）
  if (!pre || pre.textContent !== 'const a = 1;\nconst b = 2;') errs.push('代码块换行被破坏');
  // 7) 标题不出现 <br>
  if (/<br>/.test($('.md-h') ? $('.md-h').innerHTML : '')) errs.push('标题不应出现 <br>');

  console.log('\n' + (errs.length ? 'FAIL:\n  - ' + errs.join('\n  - ') : 'PASS：段内换行全部按源码断行，粗体/列表/引用/表格/代码块均正常'));
  process.exit(errs.length ? 1 : 0);
})().catch((e) => { console.error(e); process.exit(1); });
