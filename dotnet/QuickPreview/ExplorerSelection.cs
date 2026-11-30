using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickPreview
{
    /// <summary>
    /// 读取当前前台「文件资源管理器」窗口中选中的文件（通过 Shell.Application COM）。
    /// 每一步都写日志，便于定位「按空格没反应」的原因。
    /// </summary>
    public static class ExplorerSelection
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        private delegate bool EnumWindowProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowProc lpEnumFunc, IntPtr lParam);

        [DllImport("shell32.dll")]
        private static extern int SHGetNameFromIDList(IntPtr pidl, int sigdnName, out IntPtr ppszName);

        /// <summary>把 STRRET 转成字符串，并负责释放其中的 pOleStr。</summary>
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrRetToBufW(ref STRRET pstr, IntPtr pidl, StringBuilder pszBuf, int cchBuf);

        /// <summary>
        /// 资源管理器「名称」列用的比较函数：带数字感知（文件2 排在 文件10 前面）、
        /// 按系统 locale 排序。.NET 的 StringComparer.Ordinal 是 UTF-16 码点序，
        /// 对中文名和数字名都和资源管理器对不上，只能当兜底。
        /// </summary>
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int StrCmpLogicalW(string psz1, string psz2);

        /// <summary>
        /// STRRET：GetDisplayNameOf 的输出。
        /// 它是个 union（pOleStr / uOffset / cStr[260]），这里只声明 uType 并把结构撑到 272 字节，
        /// 保证 cStr 形态也有足够空间 —— 声明小了会踩坏栈。
        /// </summary>
        [StructLayout(LayoutKind.Sequential, Size = 272)]
        private struct STRRET
        {
            public uint uType;
        }

        /// <summary>
        /// IShellFolder（IID 000214E6-…），只用到 GetDisplayNameOf，
        /// 但前面的方法必须按 vtable 顺序占位，否则槽位错位。
        /// </summary>
        [ComImport, Guid("000214E6-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellFolder
        {
            int ParseDisplayName(IntPtr hwnd, IntPtr pbc,
                [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName,
                out uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
            int EnumObjects(IntPtr hwnd, int grfFlags, out IntPtr ppenumIDList);
            int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
            int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
            int GetAttributesOf(uint cidl, IntPtr apidl, ref uint rgfInOut);
            int GetUIObjectOf(IntPtr hwndOwner, uint cidl, IntPtr apidl,
                ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
            int GetDisplayNameOf(IntPtr pidl, uint uFlags, out STRRET lpName);
            int SetNameOf(IntPtr hwnd, IntPtr pidl,
                [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
        }

        private const int SVGIO_ALLVIEW = 0x2;
        private const int SIGDN_DESKTOPABSOLUTEPARSING = unchecked((int)0x80058000);
        private const uint SHGDN_FORPARSING = 0x8000;

        /// <summary>
        /// IShellBrowser（IID 000214E2-…-C000-000000000046）。
        /// 方法顺序必须严格照 shlobj.h 排：对 InterfaceIsIUnknown 接口，C# 声明的方法从 vtable 槽 3 起，
        /// 少写一个或写错顺序，后面所有调用都会落到别的槽位上（轻则返回 E_FAIL，重则进程崩）。
        /// 这里用到两个：GetWindow()（槽 3，反查标签页 hwnd）与
        /// QueryActiveShellView()（槽 14，取当前视图 —— 拿视图顺序用）。
        /// </summary>
        [ComImport, Guid("000214E2-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            // ---- IOleWindow ----
            IntPtr GetWindow();
            int ContextSensitiveHelp(int fEnterMode);
            // ---- IShellBrowser ----
            int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);
            int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);
            int RemoveMenusSB(IntPtr hmenuShared);
            int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string pszStatusText);
            int EnableModelessSB(int bEnable);
            int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);
            int BrowseObject(IntPtr pidl, uint wFlags);
            int GetViewStateStream(uint grfMode, out IntPtr ppStrm);
            IntPtr GetControlWindow(uint id);
            int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);
            int QueryActiveShellView(out IntPtr ppshv);
            int OnViewWindowActive(IntPtr pshv);
            int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags);
        }

        /// <summary>
        /// IFolderView（IID cde725b0-…），只用到 Item / ItemCount。
        /// 它给出的是「资源管理器当前视图里的项顺序」，会跟随用户选的排序方式
        /// （名称/日期/类型/大小、升序降序），也就是用户眼睛看到的那个顺序。
        /// </summary>
        [ComImport, Guid("cde725b0-ccc9-4519-917e-325d72fab4ce")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFolderView
        {
            int GetCurrentViewMode(out uint pViewMode);
            int SetCurrentViewMode(uint ViewMode);
            int GetFolder(ref Guid riid, out IntPtr ppv);
            int Item(int iItemIndex, out IntPtr ppidl);
            int ItemCount(uint uFlags, out int pcItems);
        }

        /// <summary>
        /// IServiceProvider（IID 6D5140C1-7436-11CE-8034-00AA006009FA）。
        /// IShellBrowser 不能直接从 ShellWindow 上 QueryInterface（实测返回 E_NOINTERFACE），
        /// 必须先拿 IServiceProvider 再 QueryService —— 这也是 AHK 里 ComObjQuery 的做法。
        /// </summary>
        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellServiceProvider
        {
            int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        }

        public static string ClassNameOf(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            try { GetClassName(hWnd, sb, sb.Capacity); } catch { }
            return sb.ToString();
        }

        public static string TitleOf(IntPtr hWnd)
        {
            var sb = new StringBuilder(512);
            try { GetWindowText(hWnd, sb, sb.Capacity); } catch { }
            return sb.ToString();
        }

        /// <summary>
        /// 可能承载「文件选中项」的窗口类：文件资源管理器、桌面、打开/保存对话框。
        /// 仅使用 Win32 调用即可判断，因此可以在键盘钩子回调（输入同步调用）内安全执行，
        /// 用于快速决定要不要吞掉空格键——避免在任何软件里打字都被影响。
        /// </summary>
        private static readonly string[] CandidateClasses =
        {
            "CabinetWClass",        // 文件资源管理器（Win7 ~ Win11）
            "ExploreWClass",        // 旧版资源管理器
            "Progman",              // 桌面
            "WorkerW",              // 桌面（含壁纸层）
            "SHELLDLL_DefView",     // 桌面/资源管理器文件视图
            "SysListView32",        // 桌面的图标列表（点击桌面后焦点通常落在它上面）
            "#32770"                // 通用对话框（打开/保存）——可预览已选文件
        };

        public static bool IsCandidateClass(string className)
        {
            if (string.IsNullOrEmpty(className)) return false;
            foreach (var c in CandidateClasses)
                if (string.Equals(c, className, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// 读取选中项。
        /// 注意：本方法内部有跨进程 COM 调用，**绝不能在键盘钩子回调里同步调用**
        /// （会抛 RPC_E_CANTCALLOUT_ININPUTSYNCCALL），必须由异步上下文调用。
        /// </summary>
        public static List<string> GetForegroundSelection()
        {
            var result = new List<string>();

            try
            {
                IntPtr fg = GetForegroundWindow();
                string fgClass = ClassNameOf(fg);
                string fgTitle = TitleOf(fg);
                Log.D(LogKind.Hook, string.Format("前台窗口 hwnd={0} class={1} title={2}",
                    fg.ToInt64(), fgClass, fgTitle));

                // 桌面：前台 hwnd 与桌面 ShellWindow 的 hwnd 不同，精确匹配必然落空，
                // 需要单独按 LocationName=="桌面" 去找窗口再读 SelectedItems。
                if (DesktopSelection.IsDesktopContext(fg))
                {
                    Log.D(LogKind.Hook, "前台处于桌面上下文（class=" + fgClass + "），走桌面专用读取");
                    return DesktopSelection.GetSelection();
                }

                // Windows 11 22H2+ 的资源管理器支持多标签页：同一个顶层窗口（hwnd）下挂了
                // 多个 ShellWindow（每个标签页一个），而它们的 HWND 属性全都等于顶层 hwnd
                // —— 只比 hwnd 根本分不出当前看的是哪个标签页。
                // 判据 1（精确）：每个标签页有一个 ShellTabWindowClass 子窗口，z-order 最上那个
                //   恒为当前激活标签页；再用 IShellBrowser::GetWindow() 反查每个 ShellWindow
                //   属于哪个标签页，两边比对。
                // 判据 2（兜底）：前台窗口标题 = 激活标签页的文件夹名，与 ShellWindow.LocationName 比对。
                //   不依赖 COM 接口 —— 某次 Windows 更新让判据 1 失效时靠它兜住，
                //   只赌一条路的话，一失效就整体退化成"永远取第一个标签页"。
                var tabWindows = EnumTabWindows(fg);
                IntPtr activeTab = tabWindows.Count > 0 ? tabWindows[0] : IntPtr.Zero;
                Log.D(LogKind.Hook, string.Format(
                    "标签子窗口 {0} 个；活动标签 hwnd={1}{2}",
                    tabWindows.Count, activeTab.ToInt64(),
                    tabWindows.Count > 1 ? " —— 确认为多标签页窗口" : "（无标签页或类名已变）"));
                if (tabWindows.Count == 0)
                    Log.D(LogKind.Hook, "前台窗口直接子窗口 class 列表：" + ChildClassList(fg));

                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null)
                {
                    Log.E(LogKind.Hook, "Shell.Application COM 不可用（无法读取选中项）");
                    return result;
                }

                dynamic shell = Activator.CreateInstance(shellType);
                Log.D(LogKind.Hook, "Shell.Application 已创建，正在枚举 ShellWindows …");
                dynamic windows = shell.Windows();
                Log.D(LogKind.Hook, "ShellWindows 枚举接口已获取");

                // strict：判据 1（活动标签 hwnd）命中 —— 多标签页下的正确答案
                var strict = new List<dynamic>();
                // byTitle：判据 2（窗口标题）命中 —— 判据 1 失效时的兜底
                var byTitle = new List<dynamic>();
                // loose：都没命中时的回退，绝不能因为识别失败就让「按空格」彻底没反应
                var loose = new List<dynamic>();

                int index = 0;
                foreach (var w in windows)
                {
                    index++;
                    try
                    {
                        long hwnd = Convert.ToInt64(w.HWND);
                        bool isForeground = hwnd == fg.ToInt64();
                        Log.D(LogKind.Hook, string.Format("shell 窗口#{0} hwnd={1} name={2} location={3}{4}",
                            index, hwnd, SafeName(w), SafeLocation(w), isForeground ? "  <== 前台" : ""));

                        if (!isForeground) continue;

                        // 同一个 hwnd 可能对应多个 ShellWindow（资源管理器多标签页、
                        // 以及桌面那个 ShellWindow）。先看 class 是否与前台一致。
                        string wCls = ClassNameOf(new IntPtr(hwnd));
                        if (!string.IsNullOrEmpty(wCls)
                            && !string.Equals(wCls, fgClass, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.D(LogKind.Hook, string.Format(
                                "跳过窗口#{0}：hwnd 与前台相同但 class={1} ≠ 前台 {2}", index, wCls, fgClass));
                            continue;
                        }

                        loose.Add(w);

                        if (activeTab != IntPtr.Zero)
                        {
                            IntPtr? tab = TabHwndOf(w);
                            if (!tab.HasValue)
                            {
                                Log.D(LogKind.Hook, string.Format(
                                    "窗口#{0}：IShellBrowser 取不到标签 hwnd（接口不可用）", index));
                            }
                            else if (tab.Value == activeTab)
                            {
                                Log.D(LogKind.Hook, string.Format(
                                    "窗口#{0} 属于活动标签页（tab hwnd={1}）", index, tab.Value.ToInt64()));
                                strict.Add(w);
                            }
                            else
                            {
                                Log.D(LogKind.Hook, string.Format(
                                    "窗口#{0} 非活动标签页（tab hwnd={1}，活动={2}）",
                                    index, tab.Value.ToInt64(), activeTab.ToInt64()));
                            }
                        }

                        if (TitleMatches(w, fgTitle))
                        {
                            Log.D(LogKind.Hook, string.Format(
                                "窗口#{0} 标题匹配（LocationName={1}，前台标题={2}）",
                                index, SafeLocation(w), fgTitle));
                            byTitle.Add(w);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.D(LogKind.Hook, "遍历 shell 窗口#" + index + " 异常：" + ex.Message);
                    }
                }

                Log.D(LogKind.Hook, string.Format(
                    "ShellWindows 共 {0} 个窗口；活动标签命中 {1} 个，标题命中 {2} 个，宽松命中 {3} 个",
                    index, strict.Count, byTitle.Count, loose.Count));

                var targets = strict;
                if (targets.Count == 0 && byTitle.Count > 0)
                {
                    SortByLongestName(byTitle);
                    Log.W(LogKind.Hook, "活动标签判据未命中，改用窗口标题匹配（IShellBrowser 可能已失效）");
                    targets = byTitle;
                }
                if (targets.Count == 0 && loose.Count > 0)
                {
                    Log.W(LogKind.Hook, "标签页识别全部未命中，退化为按整窗口读取，避免按空格完全无反应");
                    targets = loose;
                }

                // 命中即停：多标签页下绝不能把每个标签页的选中项都累加进来，
                // 否则取第一个永远是「标签页1 选中的东西」——在任何标签页里预览都是同一个文件。
                foreach (var w in targets)
                {
                    var picked = ReadSelection(w);
                    if (picked != null && picked.Count > 0)
                    {
                        result.AddRange(picked);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.E(LogKind.Hook, "获取前台选中项失败", ex);

                int hr = System.Runtime.InteropServices.Marshal.GetHRForException(ex);
                if (hr == unchecked((int)0x8001010D))
                    Log.E(LogKind.Hook, "命中 RPC_E_CANTCALLOUT_ININPUTSYNCCALL："
                        + "仍在键盘钩子的输入同步调用中执行了 COM 调用，必须改为异步执行。");
                else if (hr == unchecked((int)0x80070005))
                    Log.E(LogKind.Hook, "命中 E_ACCESSDENIED：本程序与资源管理器权限级别不一致"
                        + "（常见于本程序以管理员运行、资源管理器为普通权限）。请以普通权限重启本程序。");
            }

            return result;
        }

        /// <summary>
        /// 枚举前台窗口下所有标签页子窗口，按 z-order 排列（第一个即当前激活的标签页）。
        /// </summary>
        private static List<IntPtr> EnumTabWindows(IntPtr fg)
        {
            var found = new List<IntPtr>();
            if (fg == IntPtr.Zero) return found;

            EnumWindowProc proc = (h, l) =>
            {
                if (string.Equals(ClassNameOf(h), "ShellTabWindowClass", StringComparison.OrdinalIgnoreCase))
                    found.Add(h);
                return true;
            };
            try { EnumChildWindows(fg, proc, IntPtr.Zero); }
            catch { }
            GC.KeepAlive(proc);   // 防止委托在 P/Invoke 返回前被回收
            return found;
        }

        /// <summary>
        /// 前台窗口直接子窗口的 class 列表，仅用于诊断：
        /// 万一微软把 ShellTabWindowClass 改了名，日志里能直接看到真实类名。
        /// </summary>
        private static string ChildClassList(IntPtr fg)
        {
            var names = new List<string>();
            EnumWindowProc proc = (h, l) => { names.Add(ClassNameOf(h)); return true; };
            try { EnumChildWindows(fg, proc, IntPtr.Zero); }
            catch { }
            GC.KeepAlive(proc);

            if (names.Count == 0) return "(无子窗口)";
            var sb = new StringBuilder();
            for (int i = 0; i < names.Count && i < 12; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(names[i]);
            }
            if (names.Count > 12) sb.Append(" …(+").Append(names.Count - 12).Append(")");
            return sb.ToString();
        }

        /// <summary>
        /// 判据 2：前台窗口标题等于该 ShellWindow 显示的文件夹名。
        /// 多标签页下切换到哪个标签，顶层窗口标题就变成那个标签的文件夹名，
        /// 而 ShellWindow.LocationName 也是文件夹名 —— 两者相等即说明它是当前标签。
        /// </summary>
        private static bool TitleMatches(dynamic w, string fgTitle)
        {
            if (string.IsNullOrEmpty(fgTitle)) return false;
            string name = LocationNameOf(w);
            if (string.IsNullOrEmpty(name)) return false;

            // 多标签页时标题形如「下载 和 2 个其他选项卡 - 文件资源管理器」：
            // 当前标签名排在最前面，还带着"和 N 个其他选项卡"的后缀，
            // 用 StartsWith 才匹配得上（精确相等必然全部落空）。
            return fgTitle.Trim().StartsWith(name.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private static string LocationNameOf(dynamic w)
        {
            try { return Convert.ToString(w.LocationName); }
            catch { return null; }
        }

        /// <summary>
        /// 标题命中多个时（例如一个叫「下载」、一个叫「下载中心」，标题前缀都能对上），
        /// 取名字最长的那个 —— 最长的前缀才是真正显示在标题栏里的标签。
        /// </summary>
        private static void SortByLongestName(List<dynamic> list)
        {
            list.Sort((a, b) =>
            {
                int la = (LocationNameOf(a) ?? "").Trim().Length;
                int lb = (LocationNameOf(b) ?? "").Trim().Length;
                return lb.CompareTo(la);
            });
        }

        /// <summary>
        /// 取某个 ShellWindow 所属的标签页窗口 hwnd（经 IShellBrowser::GetWindow）。
        /// 取不到返回 null —— 调用方会退化处理，绝不能因为这一步失败就让按空格没反应。
        /// </summary>
        private static IntPtr? TabHwndOf(object w)
        {
            IntPtr pUnk = IntPtr.Zero, pSp = IntPtr.Zero, pBr = IntPtr.Zero;
            try
            {
                pUnk = Marshal.GetIUnknownForObject(w);
                if (pUnk == IntPtr.Zero) return null;

                // 先取 IServiceProvider，再由它 QueryService 出 IShellBrowser。
                // 直接对 ShellWindow 做 QueryInterface(IID_IShellBrowser) 会返回 E_NOINTERFACE。
                Guid iidSp = typeof(IShellServiceProvider).GUID;
                int hr = Marshal.QueryInterface(pUnk, ref iidSp, out pSp);
                if (hr != 0 || pSp == IntPtr.Zero)
                {
                    Log.D(LogKind.Hook, string.Format("取 IServiceProvider 失败：hr=0x{0:X8}", hr));
                    return null;
                }

                var sp = (IShellServiceProvider)Marshal.GetObjectForIUnknown(pSp);
                Guid iidBr = typeof(IShellBrowser).GUID;
                hr = sp.QueryService(ref iidBr, ref iidBr, out pBr);
                if (hr != 0 || pBr == IntPtr.Zero)
                {
                    Log.D(LogKind.Hook, string.Format("QueryService(IShellBrowser) 失败：hr=0x{0:X8}", hr));
                    return null;
                }

                var browser = (IShellBrowser)Marshal.GetObjectForIUnknown(pBr);
                IntPtr h = browser.GetWindow();
                return h == IntPtr.Zero ? (IntPtr?)null : h;
            }
            catch (Exception ex)
            {
                Log.D(LogKind.Hook, "IShellBrowser 取标签 hwnd 失败：" + ex.Message);
                return null;
            }
            finally
            {
                if (pBr != IntPtr.Zero) Marshal.Release(pBr);
                if (pSp != IntPtr.Zero) Marshal.Release(pSp);
                if (pUnk != IntPtr.Zero) Marshal.Release(pUnk);
            }
        }

        /// <summary>
        /// 在指定资源管理器窗口里选中某个文件（预览里按方向键换文件时调用）。
        ///
        /// 【为什么用 Shell.Application 的 Document.SelectItem 而不是 IShellView】
        /// SelectItem 是 ShellFolderView 的自动化方法，参数就是 FolderItem + SVSIF 标志，
        /// 不用自己拼 PIDL / IShellFolder::ParseDisplayName，也不用担心 View 的进程内对象
        /// 跨进程封送。FolderItem 用 Folder.ParseName 直接按文件名取，大目录也不用全量枚举。
        ///
        /// 标志：SVSI_SELECT(0x1) 选中、SVSI_DESELECTOTHERS(0x4) 取消其它选中、
        /// SVSI_ENSUREVISIBLE(0x8) 滚到可见；**不要**加 SVSI_FOCUSED，那会抢焦点。
        /// </summary>
        public static bool SelectIn(IntPtr explorerHwnd, string path)
        {
            if (explorerHwnd == IntPtr.Zero || string.IsNullOrEmpty(path)) return false;

            // 方向键连按时同一个文件会被重复请求（每次都是一轮跨进程 COM），
            // 400ms 内同路径直接跳过，避免把资源管理器的 UI 线程打满。
            long now = Environment.TickCount64;
            if (string.Equals(path, _lastSelectedPath, StringComparison.OrdinalIgnoreCase)
                && now - _lastSelectTick < 400)
                return true;

            try
            {
                string dir = Path.GetDirectoryName(path);
                string name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name)) return false;

                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null)
                {
                    Log.W(LogKind.Hook, "Shell.Application COM 不可用（无法同步选中项）");
                    return false;
                }

                dynamic shell = Activator.CreateInstance(shellType);
                dynamic windows = shell.Windows();

                // 同一个 hwnd 下可能有多个 ShellWindow（Win11 多标签页）：
                // 优先挑「活动标签」那个，判据与读取选中项时一致。
                var tabWindows = EnumTabWindows(explorerHwnd);
                IntPtr activeTab = tabWindows.Count > 0 ? tabWindows[0] : IntPtr.Zero;

                var strict = new List<dynamic>();
                var loose = new List<dynamic>();
                foreach (var w in windows)
                {
                    try
                    {
                        if (Convert.ToInt64(w.HWND) != explorerHwnd.ToInt64()) continue;
                        loose.Add(w);
                        if (activeTab == IntPtr.Zero) continue;
                        IntPtr? tab = TabHwndOf(w);
                        if (tab.HasValue && tab.Value == activeTab) strict.Add(w);
                    }
                    catch { /* 单个窗口出错不影响其它窗口 */ }
                }

                var targets = strict.Count > 0 ? strict : loose;
                if (targets.Count == 0)
                {
                    Log.D(LogKind.Hook, "同步选中项：没找到 hwnd=" + explorerHwnd.ToInt64() + " 对应的 ShellWindow");
                    return false;
                }

                foreach (var w in targets)
                {
                    if (TrySelect(w, dir, name, path))
                    {
                        _lastSelectedPath = path;
                        _lastSelectTick = now;
                        Log.I(LogKind.Hook, "已同步资源管理器选中项：" + name);
                        return true;
                    }
                }

                Log.D(LogKind.Hook, "同步选中项未命中（文件可能不在该窗口目录里）：" + path);
            }
            catch (Exception ex)
            {
                Log.W(LogKind.Hook, "同步资源管理器选中项失败：" + ex.Message);
            }
            return false;
        }

        /// <summary>
        /// 前台窗口就是资源管理器时返回它，否则返回零。
        /// 「按空格那一刻」用它确定翻页列表应该取自哪个窗口。
        /// </summary>
        public static IntPtr HostWindow()
        {
            IntPtr fg = GetForegroundWindow();
            string cls = ClassNameOf(fg);
            return (cls == "CabinetWClass" || cls == "ExploreWClass") ? fg : IntPtr.Zero;
        }

        /// <summary>
        /// 取资源管理器**当前视图里的项顺序**（绝对路径）。
        ///
        /// 【为什么必须问资源管理器，而不是自己排序】
        /// 用户看到的是「按名称/日期/类型/大小」排好序的列表，规则由资源管理器决定，
        /// 甚至同一批中文文件名用 StringComparer.Ordinal 和 StrCmpLogicalW 排出来的
        /// 结果都不一致。以前自己 Directory.GetFiles + Ordinal 排序，导致按方向键时
        /// 「下一个」跑到的文件跟看到的完全对不上，表现为毫无规律地乱跳。
        /// 现在直接取视图顺序：VisualHost → IShellBrowser::QueryActiveShellView → IFolderView，
        /// 拿到的就是屏幕上那个顺序，用户改排序方式也自动跟随。
        ///
        /// 取不到时返回 null，调用方退回自己的排序（绝不能因为这个失败就不给翻页）。
        /// </summary>
        public static List<string> GetViewOrder(IntPtr explorerHwnd, string mustContain = null)
        {
            if (explorerHwnd == IntPtr.Zero) return null;

            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return null;
                dynamic shell = Activator.CreateInstance(shellType);

                // 多标签页时同一个 hwnd 下有多个 ShellWindow，优先取活动标签那个
                var tabWindows = EnumTabWindows(explorerHwnd);
                IntPtr activeTab = tabWindows.Count > 0 ? tabWindows[0] : IntPtr.Zero;

                var strict = new List<object>();
                var loose = new List<object>();
                foreach (var w in shell.Windows())
                {
                    try
                    {
                        if (Convert.ToInt64(w.HWND) != explorerHwnd.ToInt64()) continue;
                        loose.Add(w);
                        if (activeTab == IntPtr.Zero) continue;
                        IntPtr? tab = TabHwndOf(w);
                        if (tab.HasValue && tab.Value == activeTab) strict.Add(w);
                    }
                    catch { /* 单个窗口出错不影响其它窗口 */ }
                }

                // 活动标签判据不一定可靠（Win11 各版本表现不同），
                // 所以不是"只试第一个"：顺着候选挨个试，谁能给出包含当前文件的顺序就用谁。
                List<string> fallback = null;
                foreach (var w in (strict.Concat(loose)))
                {
                    var list = ViewOrderOf(w);
                    if (list == null || list.Count == 0) continue;

                    if (string.IsNullOrEmpty(mustContain)) return list;

                    foreach (var p in list)
                    {
                        if (!string.Equals(p, mustContain, StringComparison.OrdinalIgnoreCase)) continue;
                        Log.D(LogKind.Hook, "视图顺序：" + list.Count + " 项，已定位当前文件");
                        return list;
                    }
                    if (fallback == null) fallback = list;
                }
                return fallback;
            }
            catch (Exception ex)
            {
                Log.D(LogKind.Hook, "取资源管理器视图顺序失败：" + ex.Message);
            }
            return null;
        }

        /// <summary>单个 ShellWindow 的视图顺序；失败返回 null。</summary>
        private static List<string> ViewOrderOf(object shellWindow)
        {
            IntPtr pUnk = IntPtr.Zero, pSp = IntPtr.Zero, pBr = IntPtr.Zero, pView = IntPtr.Zero, pFv = IntPtr.Zero;
            try
            {
                pUnk = Marshal.GetIUnknownForObject(shellWindow);
                if (pUnk == IntPtr.Zero) return null;

                Guid iidSp = typeof(IShellServiceProvider).GUID;
                if (Marshal.QueryInterface(pUnk, ref iidSp, out pSp) != 0 || pSp == IntPtr.Zero)
                    return null;

                var sp = (IShellServiceProvider)Marshal.GetObjectForIUnknown(pSp);
                Guid iidBr = typeof(IShellBrowser).GUID;
                // 【坑，v1.9.4】第一个参数必须是 SID_STopLevelBrowser。
                // 拿 IShellBrowser 的 IID 顶替不会报错，但返回的是默认浏览器（实测是桌面那个），
                // 于是 QueryActiveShellView 给出桌面视图、枚举出来的路径全是
                // C:\Users\<用户>\Desktop\...，与当前文件永远匹配不上。
                Guid sidTopLevel = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
                if (sp.QueryService(ref sidTopLevel, ref iidBr, out pBr) != 0 || pBr == IntPtr.Zero)
                    return null;

                var browser = (IShellBrowser)Marshal.GetObjectForIUnknown(pBr);
                if (browser.QueryActiveShellView(out pView) != 0 || pView == IntPtr.Zero)
                    return null;

                Guid iidFv = typeof(IFolderView).GUID;
                if (Marshal.QueryInterface(pView, ref iidFv, out pFv) != 0 || pFv == IntPtr.Zero)
                    return null;

                var fv = (IFolderView)Marshal.GetObjectForIUnknown(pFv);
                if (fv.ItemCount(SVGIO_ALLVIEW, out int count) != 0 || count <= 0)
                    return null;

                // 【坑，v1.9.4】IFolderView::Item 返回的是「相对于该文件夹的子 PIDL」。
                // 直接丢给 SHGetNameFromIDList，它会把子 PIDL 当成桌面命名空间下的项来解析，
                // 于是所有路径都变成 C:\Users\<用户>\Desktop\<文件名> —— 列表能列出来、名字也对，
                // 但路径全错，跟当前文件永远匹配不上（表现为"视图顺序里没有当前文件"）。
                // 正确做法：拿父 IShellFolder 用 GetDisplayNameOf(SHGDN_FORPARSING)。
                IntPtr pFolder = IntPtr.Zero;
                IShellFolder folder = null;
                try
                {
                    Guid iidSf = typeof(IShellFolder).GUID;
                    if (fv.GetFolder(ref iidSf, out pFolder) == 0 && pFolder != IntPtr.Zero)
                        folder = (IShellFolder)Marshal.GetObjectForIUnknown(pFolder);
                }
                catch { /* 拿不到父文件夹就返回空，调用方回退自排序 */ }

                var list = new List<string>(count);
                for (int i = 0; i < count; i++)
                {
                    if (fv.Item(i, out IntPtr pidl) != 0 || pidl == IntPtr.Zero) continue;
                    try
                    {
                        string s = null;
                        if (folder != null && folder.GetDisplayNameOf(pidl, SHGDN_FORPARSING, out STRRET sr) == 0)
                        {
                            var sb = new StringBuilder(520);
                            if (StrRetToBufW(ref sr, pidl, sb, sb.Capacity) == 0) s = sb.ToString();
                        }
                        if (!string.IsNullOrEmpty(s)) list.Add(s);
                    }
                    finally { Marshal.FreeCoTaskMem(pidl); }
                }
                if (pFolder != IntPtr.Zero) Marshal.Release(pFolder);
                return list;
            }
            catch (Exception ex)
            {
                Log.D(LogKind.Hook, "读 IFolderView 失败：" + ex.Message);
                return null;
            }
            finally
            {
                if (pFv != IntPtr.Zero) Marshal.Release(pFv);
                if (pView != IntPtr.Zero) Marshal.Release(pView);
                if (pBr != IntPtr.Zero) Marshal.Release(pBr);
                if (pSp != IntPtr.Zero) Marshal.Release(pSp);
                if (pUnk != IntPtr.Zero) Marshal.Release(pUnk);
            }
        }

        /// <summary>兜底排序：资源管理器「名称」列的口径（数字感知 + locale）。</summary>
        public static void SortNatural(List<string> list)
        {
            try { list.Sort((a, b) => StrCmpLogicalW(a, b)); }
            catch { list.Sort(StringComparer.OrdinalIgnoreCase); }
        }

        /// <summary>两个文件名比较：与资源管理器「名称」列同口径（数字感知 + locale）。</summary>
        public static int CompareNames(string a, string b)
        {
            try { return StrCmpLogicalW(a, b); }
            catch { return string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase); }
        }

        private static string _lastSelectedPath;        private static long _lastSelectTick;

        private static bool TrySelect(dynamic w, string dir, string name, string path)
        {
            try
            {
                // 目录不一致说明这个 ShellWindow 显示的不是该文件所在的文件夹（多标签页取错）
                string locDir = FileUrlToDir(Convert.ToString(w.LocationURL));
                if (!string.IsNullOrEmpty(locDir) && !SameDir(dir, locDir)) return false;

                dynamic doc = w.Document;
                if (doc == null) return false;

                dynamic item = null;
                try { item = doc.Folder.ParseName(name); } catch { /* 下面再枚举兜底 */ }

                if (item == null)
                {
                    foreach (var it in doc.Folder.Items())
                    {
                        try
                        {
                            if (string.Equals(Convert.ToString(it.Path), path, StringComparison.OrdinalIgnoreCase))
                            {
                                item = it;
                                break;
                            }
                        }
                        catch { /* 跳过读不到属性的项 */ }
                    }
                }
                if (item == null) return false;

                doc.SelectItem(item, 0x1 | 0x4 | 0x8);
                return true;
            }
            catch (Exception ex)
            {
                Log.D(LogKind.Hook, "SelectItem 失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 读取单个 ShellWindow 的选中项；返回 null 表示该窗口没读到（调用方继续试下一个）。
        /// </summary>
        private static List<string> ReadSelection(dynamic w)
        {
            string locDir = null;
            try
            {
                string locUrl = Convert.ToString(w.LocationURL);
                locDir = FileUrlToDir(locUrl);
                if (!string.IsNullOrEmpty(locUrl))
                    Log.D(LogKind.Hook, "窗口目录：" + locUrl + " → " + (locDir ?? "非文件系统"));
            }
            catch { }

            var doc = w.Document;
            if (doc == null)
            {
                Log.W(LogKind.Hook, "窗口没有 Document 对象（不是资源管理器文件视图，或进程权限不匹配）");
                return null;
            }

            try
            {
                var picked = new List<string>();
                var items = doc.SelectedItems();
                foreach (var it in items)
                {
                    string p = it.Path;
                    if (string.IsNullOrEmpty(p)) continue;

                    // 选中项必须落在该窗口显示的目录里。
                    // 桌面 ShellWindow 与"桌面文件夹窗口"的 Location 常常都是「桌面」，
                    // 光靠 LocationName 分不开，用真实父目录比对才可靠。
                    if (locDir != null && !SameDir(Path.GetDirectoryName(p), locDir))
                    {
                        Log.D(LogKind.Hook, "跳过不属于当前窗口目录的选中项：" + p);
                        continue;
                    }
                    picked.Add(p);
                }
                if (picked.Count == 0) return null;

                Log.I(LogKind.Hook, "读取到选中项 " + picked.Count + " 个：" + Join(picked, 6));
                return picked;
            }
            catch (Exception ex)
            {
                Log.W(LogKind.Hook, "doc.SelectedItems() 读取失败：" + ex.Message);
                return null;
            }
        }

        private static string SafeName(dynamic w)
        {
            try { return Convert.ToString(w.Name); } catch { return "?"; }
        }

        private static string SafeLocation(dynamic w)
        {
            try { return Convert.ToString(w.LocationName); } catch { return "?"; }
        }

        /// <summary>file:/// 形式的 LocationURL → 本地目录；库 / 搜索结果这类虚拟位置返回 null。</summary>
        private static string FileUrlToDir(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var u = new Uri(url);
                return string.IsNullOrEmpty(u.LocalPath) ? null : u.LocalPath.TrimEnd('\\', '/');
            }
            catch { return null; }
        }

        /// <summary>目录比较：忽略大小写与末尾分隔符。任一为空则视为匹配（不误杀）。</summary>
        private static bool SameDir(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return true;
            return string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'),
                                 StringComparison.OrdinalIgnoreCase);
        }

        private static string Join(List<string> list, int max)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < list.Count && i < max; i++)
            {
                if (i > 0) sb.Append(" | ");
                sb.Append(list[i]);
            }
            if (list.Count > max) sb.Append(" | …(+" + (list.Count - max) + ")");
            return sb.ToString();
        }
    }
}
