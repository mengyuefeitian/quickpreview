// 压缩包中文名解码探针
//
// 用途：验证 zipdir.ts 的 decodeName 在「GBK 名字 + 无 UTF-8 标志位」的包上
// 能解出正确中文（这是压缩包预览"全是乱码"的根因）。
//
// 用法：node test-samples/dev_zip_names_probe.mjs <包路径>
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..');
const target = process.argv[2];
if (!target) {
  console.error('用法：node test-samples/dev_zip_names_probe.mjs <压缩包路径>');
  process.exit(2);
}

// 中间产物放系统临时目录，别往仓库里丢文件
const out = path.join(os.tmpdir(), 'qp_zipdir_' + process.pid + '.mjs');
await build({
  entryPoints: [path.join(root, 'src/renderer/lib/zipdir.ts')],
  bundle: true,
  format: 'esm',
  platform: 'neutral',
  outfile: out,
  logLevel: 'silent'
});

const { readZipDirectory, extractEntryByRange } = await import('file://' + out.replace(/\\/g, '/'));
const buf = fs.readFileSync(target);
const ab = buf.buffer.slice(buf.byteOffset, buf.byteOffset + buf.byteLength);
const dir = readZipDirectory(ab);

let bad = 0;
for (const e of dir.entries) {
  const broken = e.path.includes('\uFFFD');
  if (broken) bad++;
  console.log((e.dir ? '[D] ' : '[F] ') + e.path + (broken ? '   <== 含替换字符' : ''));
}
console.log(`\n条目 ${dir.entries.length} 个，乱码 ${bad} 个`);

// 再验证「按条目取内容」这条路（STORE / Deflate 都要能走通）：
// 取第一个带扩展名的文件，解开后看前 4 字节 —— docx/xlsx/pptx 解出来必然是 PK\3\4。
const bytes = new Uint8Array(ab);
const read = async (s, e) => bytes.subarray(s, e + 1);
const one = dir.entries.find((x) => !x.dir && /\.[a-z0-9]+$/i.test(x.path));
if (one) {
  try {
    const data = await extractEntryByRange(one, read);
    const head = new Uint8Array(data.slice(0, 4));
    const isPk = head[0] === 0x50 && head[1] === 0x4b;
    console.log(`取内容：${one.path} → ${data.byteLength} 字节${isPk ? '（PK 头，正常）' : ''}`);
  } catch (err) {
    bad++;
    console.log('取内容失败：' + (err?.message || err));
  }
}

fs.unlinkSync(out);
process.exit(bad ? 1 : 0);
