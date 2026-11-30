// 宿主桥接层：把 C#(WebView2) 服务模式与 Electron 开发模式统一成同一套接口。

/** 是否运行在 WebView2（C# 预览服务）中 */
export const isWebView2: boolean = !!(window as any).chrome?.webview;

/**
 * 运行中的预览服务宿主（WebView2 的宿主对象，或 Electron 的 preload 桥）。
 * 注意：WebView2 的 AddHostObjectToScript 把对象挂在 chrome.webview.hostObjects 下，
 * 不会直接挂到 window 上，取错会导致 QP 为 undefined、宿主方法全部不可用。
 */
export const QP: any =
  (window as any).QP ||
  (window as any).chrome?.webview?.hostObjects?.QP ||
  (window as any).qp;

/** 渲染层 → 宿主 */
export function postToHost(msg: any): void {
  if (isWebView2) {
    (window as any).chrome.webview.postMessage(JSON.stringify(msg));
  } else if ((window as any).qp?.send) {
    (window as any).qp.send(msg);
  }
}

/** 宿主 → 渲染层（open / close 等指令） */
export function onHostMessage(cb: (msg: any) => void): void {
  if (isWebView2) {
    (window as any).chrome.webview.addEventListener('message', (e: any) => {
      try {
        const data = typeof e.data === 'string' ? JSON.parse(e.data) : e.data;
        if (data) cb(data);
      } catch { /* 忽略非法消息 */ }
    });
  } else if ((window as any).qp?.onMessage) {
    (window as any).qp.onMessage(cb);
  }
}

// ---------- 读文件：消息往返通道 ----------
// 不走宿主对象方法调用（QP.readFileAsync 在部分环境会因 COM 参数封送失败报 0x80070057），
// 改用「页面发请求 → 宿主回消息」的方式，与已验证可用的 open/日志通道同一条链路。
type FileReply = { ok: boolean; base64?: string; error?: string };
const pendingFiles = new Map<number, (r: FileReply) => void>();
let fileSeq = 1;

onHostMessage((msg: any) => {
  if (msg && msg.type === 'fileData' && typeof msg.id === 'number') {
    const cb = pendingFiles.get(msg.id);
    if (cb) { pendingFiles.delete(msg.id); cb(msg as FileReply); }
  }
  if (msg && msg.type === 'mediaReady' && typeof msg.id === 'number') {
    const cb = pendingMedia.get(msg.id);
    if (cb) { pendingMedia.delete(msg.id); cb(msg as MediaReply); }
  }
  if (msg && msg.type === 'folderStatResult' && typeof msg.id === 'number') {
    const cb = pendingStats.get(msg.id);
    if (cb) { pendingStats.delete(msg.id); cb(msg as FolderStatReply); }
  }
  if (msg && msg.type === 'folderListResult' && typeof msg.id === 'number') {
    const cb = pendingLists.get(msg.id);
    if (cb) { pendingLists.delete(msg.id); cb(msg as FolderListReply); }
  }
  if (msg && msg.type === 'emfPng' && typeof msg.id === 'number') {
    const cb = pendingEmf.get(msg.id);
    if (cb) { pendingEmf.delete(msg.id); cb(msg as EmfReply); }
  }
});

export function requestFile(path: string, timeoutMs = 20000): Promise<FileReply> {
  return new Promise<FileReply>((resolve, reject) => {
    if (!isWebView2) { resolve({ ok: false, error: '非 WebView2 环境' }); return; }
    const id = fileSeq++;
    const timer = setTimeout(() => {
      if (pendingFiles.delete(id)) reject(new Error('读取文件超时'));
    }, timeoutMs);
    pendingFiles.set(id, (r) => { clearTimeout(timer); resolve(r); });
    postToHost({ type: 'readFile', id, path });
  });
}

// ---------- 媒体准备：消息往返通道 ----------
// 与 readFile 同理，不走宿主对象方法 QP.prepareMediaAsync（会报 0x80070057），
// 由宿主完成 ape/mkv 等格式的 ffmpeg 转码后，把可播放地址回传。
export type MediaReply = { ok: boolean; url?: string; mime?: string; error?: string };
const pendingMedia = new Map<number, (r: MediaReply) => void>();
let mediaSeq = 1;

// ---------- 文件夹统计：消息往返通道 ----------
// 递归遍历可能耗时数秒，由宿主后台线程统计（含超时截断）后回传，
// 页面先把「计算中」显示出来，拿到结果再刷新，避免一直卡在"解析中"。
export type FolderStatEntry = { name: string; size: number; dir: boolean; modified: string };
export type FolderStatReply = {
  ok: boolean; error?: string; path?: string;
  size?: number; files?: number; dirs?: number;
  truncated?: boolean; elapsedMs?: number;
  created?: string; modified?: string;
  /** 直接子项总数；entries 可能被上限截断 */
  entriesTotal?: number;
  entries?: FolderStatEntry[];
};
const pendingStats = new Map<number, (r: FolderStatReply) => void>();
let statSeq = 1;

export function requestFolderStat(path: string, timeoutMs = 30000): Promise<FolderStatReply> {
  return new Promise<FolderStatReply>((resolve, reject) => {
    if (!isWebView2) { resolve({ ok: false, error: '非 WebView2 环境' }); return; }
    const id = statSeq++;
    const timer = setTimeout(() => {
      if (pendingStats.delete(id)) reject(new Error('文件夹统计超时'));
    }, timeoutMs);
    pendingStats.set(id, (r) => { clearTimeout(timer); resolve(r); });
    postToHost({ type: 'folderStat', id, path });
  });
}

// ---------- 文件夹逐层展开：只列一层 ----------
// folderStat 会把整棵子树递归走一遍（最多 3 秒），展开一个子目录时用它既慢又没必要，
// 所以单独开一条「只列这一层」的通道。授权由宿主校验（已预览文件夹的子路径放行）。
export type FolderListReply = {
  ok: boolean; error?: string; path?: string;
  /** 直接子项总数；entries 可能因上限被截断 */
  total?: number;
  entries?: FolderStatEntry[];
};
const pendingLists = new Map<number, (r: FolderListReply) => void>();
let listSeq = 1;

export function requestFolderList(path: string, timeoutMs = 20000): Promise<FolderListReply> {
  return new Promise<FolderListReply>((resolve, reject) => {
    if (!isWebView2) { resolve({ ok: false, error: '非 WebView2 环境' }); return; }
    const id = listSeq++;
    const timer = setTimeout(() => {
      if (pendingLists.delete(id)) reject(new Error('列出文件夹超时'));
    }, timeoutMs);
    pendingLists.set(id, (r) => { clearTimeout(timer); resolve(r); });
    postToHost({ type: 'folderList', id, path });
  });
}

export function requestMedia(path: string, timeoutMs = 180000): Promise<MediaReply> {
  return new Promise<MediaReply>((resolve, reject) => {
    if (!isWebView2) { resolve({ ok: false, error: '非 WebView2 环境' }); return; }
    const id = mediaSeq++;
    const timer = setTimeout(() => {
      if (pendingMedia.delete(id)) reject(new Error('准备媒体超时'));
    }, timeoutMs);
    pendingMedia.set(id, (r) => { clearTimeout(timer); resolve(r); });
    postToHost({ type: 'prepareMedia', id, path });
  });
}

// ---------- EMF/WMF → PNG：消息往返通道 ----------
// Word 里的符号标记（警告/注意/说明/窍门）大多是 word/media/imageN.emf。
// 浏览器内核不解码 EMF/WMF，只能请宿主用 GDI+ 光栅化后回传（同一套消息往返通道）。
export type EmfReply = { ok: boolean; base64?: string; error?: string };
const pendingEmf = new Map<number, (r: EmfReply) => void>();
let emfSeq = 1;

export function requestEmfPng(base64: string, timeoutMs = 20000): Promise<EmfReply> {
  return new Promise<EmfReply>((resolve, reject) => {
    if (!isWebView2) { resolve({ ok: false, error: '非 WebView2 环境' }); return; }
    const id = emfSeq++;
    const timer = setTimeout(() => {
      if (pendingEmf.delete(id)) reject(new Error('EMF 转换超时'));
    }, timeoutMs);
    pendingEmf.set(id, (r) => { clearTimeout(timer); resolve(r); });
    postToHost({ type: 'emfToPng', id, base64 });
  });
}
