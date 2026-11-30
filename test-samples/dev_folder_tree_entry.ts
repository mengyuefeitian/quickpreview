// 文件夹目录树的离线验证入口：把真实的 renderFolder 挂到假宿主上跑。
// 只做 re-export，esbuild 会把它打成 IIFE，暴露成 window.QPTest。
export { renderPreview } from '../src/renderer/lib/preview';
