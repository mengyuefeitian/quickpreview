// 本地文件地址构造（用于音视频等需要 Range 的流式场景）：
// - WebView2（C# 服务）走 https://qpfile.local/__local ，由 C# 过滤器拦截并读取本地文件。
//   注意：这里必须用与 webroot（app.local）【不同】的主机名，否则请求会被
//   SetVirtualHostNameToFolderMapping 的虚拟目录映射吞掉，返回 404 而不触发拦截。
// - Electron（开发模式）走自定义 local:// 协议
export function appLocalUrl(absPath: string): string {
  const enc = encodeURIComponent(absPath);
  if ((window as any).chrome?.webview) return 'https://qpfile.local/__local?p=' + enc;
  return 'local://file?path=' + enc;
}

export function localUrl(absPath: string): string {
  return appLocalUrl(absPath);
}

/**
 * 猜测编码并解码：BOM → 严格 UTF-8 → GBK / GB18030 → windows-1252。
 *
 * 顺序不能反：GBK 几乎能把任意字节序列"解出来"且不产生替换字符，
 * 用它解 UTF-8 内容会得到「涓枃鏂囦欢」这种乱码，而且发现不了；
 * 反过来 UTF-8 有严格自校验，解 GBK 内容会直接失败 —— 所以「严格 UTF-8 能过就用它」是可信的。
 *
 * 末尾容忍最多 3 个字节解不出来：预览大文件时按 512KB 截断，
 * 截断点正好落在某个汉字的中间，严格解码必然失败，不能因此判定"不是 UTF-8"。
 */
export function decodeTextSmart(bytes: Uint8Array): { text: string; encoding: string } {
  if (bytes.length >= 3 && bytes[0] === 0xef && bytes[1] === 0xbb && bytes[2] === 0xbf) {
    return { text: new TextDecoder('utf-8').decode(bytes.subarray(3)), encoding: 'UTF-8 (BOM)' };
  }
  if (bytes.length >= 2 && bytes[0] === 0xff && bytes[1] === 0xfe) {
    return { text: new TextDecoder('utf-16le').decode(bytes.subarray(2)), encoding: 'UTF-16 LE' };
  }
  if (bytes.length >= 2 && bytes[0] === 0xfe && bytes[1] === 0xff) {
    return { text: new TextDecoder('utf-16be').decode(bytes.subarray(2)), encoding: 'UTF-16 BE' };
  }

  for (let cut = 0; cut <= 3 && cut < bytes.length; cut++) {
    try {
      const part = cut ? bytes.subarray(0, bytes.length - cut) : bytes;
      return { text: new TextDecoder('utf-8', { fatal: true }).decode(part), encoding: 'UTF-8' };
    } catch { /* 不是 UTF-8，或末尾被截断，继续试 */ }
  }

  for (const enc of ['gbk', 'gb18030']) {
    try {
      const text = new TextDecoder(enc).decode(bytes);
      if (text) return { text, encoding: enc.toUpperCase() };
    } catch { /* 继续 */ }
  }

  return { text: new TextDecoder('windows-1252').decode(bytes), encoding: 'Windows-1252' };
}

/** 同上，只要文本（调用方不关心命中哪种编码）。 */
export function decodeTextBytes(bytes: Uint8Array): string {
  return decodeTextSmart(bytes).text;
}

export function formatBytes(n: number): string {
  if (n < 1024) return n + ' B';
  if (n < 1024 * 1024) return (n / 1024).toFixed(1) + ' KB';
  if (n < 1024 * 1024 * 1024) return (n / 1024 / 1024).toFixed(1) + ' MB';
  return (n / 1024 / 1024 / 1024).toFixed(2) + ' GB';
}

/**
 * 创建元素。用泛型按标签名返回具体类型，
 * 这样 el('button') 直接就是 HTMLButtonElement，可以访问 .type/.disabled 等属性。
 */
export function el<K extends keyof HTMLElementTagNameMap>(
  tag: K, cls?: string, html?: string
): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (html !== undefined) e.innerHTML = html;
  return e;
}
