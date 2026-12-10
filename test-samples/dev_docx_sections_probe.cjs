// 离线渲染一份 docx，报告「节 → article 子元素数」，用来定位冗余段前分页造出的空节。
// 用法：node test-samples/dev_docx_sections_probe.cjs <file.docx> [--prep]
//   --prep  先跑 docxsec 的 prepareDocx（即真实预览路径），否则直接渲染原文件
const fs = require('fs');
const path = require('path');
const os = require('os');
const { JSDOM } = require('jsdom');

const ROOT = path.resolve(__dirname, '..');

const dom = new JSDOM('<!doctype html><html><body></body></html>', { pretendToBeVisual: true });
for (const k of ['window', 'document', 'DOMParser', 'Node', 'Element', 'HTMLElement',
  'URL', 'Blob', 'MutationObserver', 'getComputedStyle', 'DOMParser', 'XMLSerializer',
  'DocumentFragment', 'Text', 'Event', 'CustomEvent']) {
  if (dom.window[k]) global[k] = dom.window[k];
}
global.requestAnimationFrame = (fn) => setTimeout(fn, 0);
global.cancelAnimationFrame = () => {};
if (!dom.window.URL.createObjectURL) dom.window.URL.createObjectURL = () => 'blob:mock';
if (!dom.window.URL.revokeObjectURL) dom.window.URL.revokeObjectURL = () => {};
// jsdom 没有 SVG 排版能力：页眉水印这类 SVG 会调 getBBox，补一个零尺寸桩
const svgProto = dom.window.SVGElement && dom.window.SVGElement.prototype;
if (svgProto) svgProto.getBBox = () => ({ x: 0, y: 0, width: 0, height: 0 });
if (dom.window.SVGTextElement) dom.window.SVGTextElement.prototype.getBBox = svgProto.getBBox;

const RENDER_OPTS = {
  className: 'docx-preview', inWrapper: true, ignoreWidth: false, ignoreHeight: false,
  ignoreFonts: false, breakPages: true, ignoreLastRenderedPageBreak: true,
  renderHeaders: true, renderFooters: true, renderFootnotes: true, renderEndnotes: true,
  experimental: true, trimXmlDeclaration: true, debug: false
};

(async () => {
  const args = process.argv.slice(2);
  const usePrep = args.includes('--prep');
  const files = args.filter((a) => !a.startsWith('--'));
  if (!files.length) {
    console.error('用法：node dev_docx_sections_probe.cjs <file.docx> [file2.docx ...] [--prep]');
    process.exit(2);
  }

  const { renderAsync } = require('docx-preview');

  // 把真实的 docxview 模块打进来，用同一份空节判定/摘除逻辑验证 ——
  // 探针自己重写一遍判据就测不出「代码改了探针没跟」的偏差。
  const esbuild = require('esbuild');
  const bundle = path.join(os.tmpdir(), 'qp_sections_' + Date.now() + '.cjs');
  esbuild.buildSync({
    entryPoints: [path.join(ROOT, 'src/renderer/lib/docxview.ts')],
    bundle: true, outfile: bundle, format: 'cjs', platform: 'browser',
    mainFields: ['browser', 'module', 'main'], logLevel: 'error'
  });
  const { isBlankSection, dropBlankSections } = require(bundle);

  for (const file of files) {
  console.log('\n### ' + path.basename(file));
  let buf = fs.readFileSync(file);
  let ab = buf.buffer.slice(buf.byteOffset, buf.byteOffset + buf.byteLength);

  if (usePrep) {
    const prepBundle = path.join(os.tmpdir(), 'qp_sections_prep_' + Date.now() + '.cjs');
    esbuild.buildSync({
      entryPoints: [path.join(ROOT, 'src/renderer/lib/docxsec.ts')],
      bundle: true, outfile: prepBundle, format: 'cjs', platform: 'browser',
      mainFields: ['browser', 'module', 'main'], logLevel: 'error'
    });
    const { prepareDocx } = require(prepBundle);
    const r = await prepareDocx(ab, {});
    if (r && r.data) ab = await r.data.arrayBuffer();
    console.log('[prep] changed=' + !!(r && r.data) + '  info=' + JSON.stringify(r && r.info && {
      dropFirstBlankPage: r.info.dropFirstBlankPage,
      mini: r.info.mini && { totalBlocks: r.info.mini.totalBlocks, usedBlocks: r.info.mini.usedBlocks },
    }));
  }

  const host = document.createElement('div');
  document.body.appendChild(host);
  const t0 = Date.now();
  await renderAsync(ab, host, undefined, RENDER_OPTS);
  const w = host.querySelector('.docx-preview-wrapper') || host.querySelector('[class$="-wrapper"]');
  if (!w) { console.error('没有渲染出 wrapper'); process.exit(1); }

  const secs = Array.from(w.querySelectorAll(':scope > section'));
  console.log(`渲染 ${Date.now() - t0}ms，节 ${secs.length} 个`);
  secs.forEach((s, i) => {
    const art = s.querySelector(':scope > article');
    const kids = art ? art.children.length : -1;
    const txt = art ? (art.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 40) : '';
    const hasMedia = art ? !!art.querySelector('img,table,svg') : false;
    console.log(
      `  [${String(i).padStart(2)}] articleKid=${String(kids).padStart(3)} media=${hasMedia ? 'Y' : 'n'}`
      + ` blank=${isBlankSection(s) ? 'Y' : 'n'} text=${JSON.stringify(txt)}`
    );
  });

  const before = secs.filter((s) => isBlankSection(s)).length;
  const removed = dropBlankSections(w);
  const after = Array.from(w.querySelectorAll(':scope > section')).filter((s) => isBlankSection(s)).length;
  console.log(`\n空节：摘除前 ${before} → 摘掉 ${removed} → 剩余 ${after}`);
  if (files.length === 1) {
    console.log('摘除后各页首段：');
    Array.from(w.querySelectorAll(':scope > section')).forEach((s, i) => {
      const t = (s.querySelector(':scope > article')?.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 24);
      console.log(`  [${String(i).padStart(2)}] ${JSON.stringify(t)}`);
    });
  }
  host.remove();
  }
  process.exit(0);
})().catch((e) => { console.error(e); process.exit(1); });
