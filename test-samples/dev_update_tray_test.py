# -*- coding: utf-8 -*-
"""更新窗口：最小化到托盘 + 后台升级 的行为回归。

编译真实的 UpdateForm.cs（配最小桩，不拖整包宿主），在 STA 线程里：
  1) 最小化按钮存在、窗口最小化后隐藏（收进托盘），ShowUpdateWindow 能重新打开；
  2) 点「后台升级」窗口立刻隐藏、弹后台下载提示，下载完成后启动安装器并请求退出；
  3) 后台升级失败：窗口仍收在托盘，气泡报「后台更新失败」，按钮状态恢复、托盘文字复原；
  4) 便携版（非安装副本）不显示「后台升级」。

用法：python test-samples/dev_update_tray_test.py
退出码 0 = 全部通过。
"""
import os
import shutil
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
DOTNET = os.path.join(os.path.dirname(REPO), ".dotnet-sdk", "dotnet.exe")
SRC_DIR = os.path.join(REPO, "dotnet", "QuickPreview")

CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <UseWindowsForms>true</UseWindowsForms>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <AssemblyName>updatetraytest</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
    <Compile Include="Stubs.cs" />
    <Compile Include="UpdateForm.cs" />
  </ItemGroup>
</Project>
"""

STUBS = r'''using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace QuickPreview
{
    public enum LogKind { Update }

    public static class Log
    {
        public static void I(LogKind k, string s) { }
        public static void W(LogKind k, string s) { }
        public static void E(LogKind k, string s, Exception ex = null) { }
    }

    public static class AppVersion { public static string Current = "1.0.0"; }

    public static class AppConfig
    {
        public static void SnoozeUpdate(int hours) { }
        public static void SkipUpdateVersion(string v) { }
        public static void MarkUpdateChecked() { }
        public static void SetLastUpdatedVersion(string v) { }
    }

    public static class MainForm
    {
        public static Icon AppIcon() { return SystemIcons.Application; }
    }

    public sealed class UpdateInfo
    {
        public string Version = "";
        public string TagName = "";
        public string Name = "";
        public string Notes = "";
        public string HtmlUrl = "";
        public DateTime PublishedAtUtc = DateTime.MinValue;
        public string AssetName = "";
        public string AssetUrl = "";
        public long AssetSize;
        public string AssetSha256 = "";
        public bool HasAsset { get { return !string.IsNullOrEmpty(AssetUrl); } }
    }

    public sealed class DownloadProgress
    {
        public long Received;
        public long Total;
        public double BytesPerSecond;
        public double Fraction { get { return Total > 0 ? Math.Min(1.0, (double)Received / Total) : 0; } }
    }

    public sealed class UpdateCheckResult
    {
        public bool Ok;
        public string Message = "";
        public UpdateInfo Info;
        public bool NewerAvailable { get { return Ok && Info != null; } }
    }

    public static class UpdateService
    {
        public const string ReleasesPage = "https://example.invalid/releases";

        public static bool Installed = true;
        public static bool InstallerRan;
        public static bool DownloadStarted;
        public static string DownloadMode = "success";   // success | gate | fail
        public static TaskCompletionSource<string> Gate;

        public static bool IsInstalledCopy() { return Installed; }
        public static void CleanupOldDownloads(string p) { }
        public static void RunInstaller(string p) { InstallerRan = true; }

        public static Task<UpdateCheckResult> CheckAsync(string cur, CancellationToken ct)
        {
            return Task.FromResult(new UpdateCheckResult { Ok = true, Message = "ok" });
        }

        public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<DownloadProgress> progress,
            CancellationToken ct)
        {
            DownloadStarted = true;
            if (progress != null)
            {
                progress.Report(new DownloadProgress { Received = 500, Total = 1000, BytesPerSecond = 100 });
                progress.Report(new DownloadProgress { Received = 1000, Total = 1000, BytesPerSecond = 100 });
            }
            if (DownloadMode == "fail") { await Task.Delay(60); throw new InvalidOperationException("模拟网络失败"); }
            if (DownloadMode == "gate") return await Gate.Task;
            return "C:\\fake\\QuickPreview-Setup-9.9.9-x64.exe";
        }
    }
}
'''

PROGRAM = r'''using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using QuickPreview;

// 控制台里没有 Application.Run 的消息循环，用队列式同步上下文把
// await 续体 / Progress 回调拉回主线程，Pump() 时统一执行 —— 与真实消息循环等价
sealed class PumpSync : SynchronizationContext
{
    readonly ConcurrentQueue<Tuple<SendOrPostCallback, object>> q = new ConcurrentQueue<Tuple<SendOrPostCallback, object>>();
    public override void Post(SendOrPostCallback d, object state) { q.Enqueue(Tuple.Create(d, state)); }
    public override void Send(SendOrPostCallback d, object state) { d(state); }
    public void Drain()
    {
        Tuple<SendOrPostCallback, object> t;
        while (q.TryDequeue(out t)) t.Item1(t.Item2);
    }
}

static class Program
{
    static PumpSync _sync;

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    static int pass = 0, fail = 0;

    static void Check(string name, bool ok, string detail = null)
    {
        if (ok) { pass++; Console.WriteLine("  PASS  " + name); }
        else
        {
            fail++;
            Console.WriteLine("  FAIL  " + name);
            if (detail != null) Console.WriteLine("          " + detail);
        }
    }

    static T Field<T>(object o, string name) where T : class
    {
        var f = o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        return f == null ? null : f.GetValue(o) as T;
    }

    static void Pump(int ms)
    {
        int end = Environment.TickCount + ms;
        while (Environment.TickCount - end < 0)
        {
            Application.DoEvents();
            _sync.Drain();
            Thread.Sleep(10);
        }
    }

    static UpdateInfo MakeInfo()
    {
        return new UpdateInfo
        {
            Version = "9.9.9",
            TagName = "v9.9.9",
            Name = "v9.9.9 — test",
            Notes = "### 更新\n- 示例",
            HtmlUrl = "https://example.invalid/v9.9.9",
            AssetName = "QuickPreview-Setup-9.9.9-x64.exe",
            AssetUrl = "https://github.com/mengyuefeitian/quickpreview/releases/download/v9.9.9/QuickPreview-Setup-9.9.9-x64.exe",
            AssetSize = 1000
        };
    }

    static UpdateForm NewForm(List<string> notes, List<string> tray, Action onExit)
    {
        var f = new UpdateForm(MakeInfo(), onExit,
            (t, b, i) => notes.Add(t), s => tray.Add(s));
        f.StartPosition = FormStartPosition.Manual;
        f.Location = new Point(-3200, -3200);   // 移出屏幕，别打扰用户
        return f;
    }

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Application.EnableVisualStyles();
        _sync = new PumpSync();
        SynchronizationContext.SetSynchronizationContext(_sync);

        // ---- 1. 最小化 / 托盘恢复 ----
        Console.WriteLine("[最小化到托盘]");
        var notes = new List<string>();
        var tray = new List<string>();
        int exitCalls = 0;
        UpdateService.Installed = true;
        UpdateService.InstallerRan = false;
        UpdateService.DownloadStarted = false;
        UpdateService.DownloadMode = "gate";
        UpdateService.Gate = new TaskCompletionSource<string>();

        var f = NewForm(notes, tray, () => exitCalls++);
        f.ShowUpdateWindow(true);
        Pump(150);

        Check("标题栏有最小化按钮", f.MinimizeBox);
        Check("不占任务栏按钮", !f.ShowInTaskbar);
        var bg = Field<Button>(f, "_btnBackground");
        Check("有「后台升级」按钮", bg != null && bg.Text == "后台升级");
        Check("安装版可见「后台升级」", bg != null && bg.Visible && bg.Enabled);

        f.WindowState = FormWindowState.Minimized;
        Pump(200);
        Check("最小化后窗口隐藏（收进托盘）", !f.Visible);
        Check("隐藏后 WindowState 复位为 Normal", f.WindowState == FormWindowState.Normal, "实际=" + f.WindowState);
        Check("最小化有气泡说明去哪了", notes.Exists(s => s.Contains("收进托盘")));

        f.ShowUpdateWindow(true);
        Pump(120);
        Check("托盘恢复后窗口可见且非最小化", f.Visible && f.WindowState == FormWindowState.Normal,
            "Visible=" + f.Visible + " State=" + f.WindowState);

        // 真实点标题栏最小化按钮发出的就是 WM_SYSCOMMAND / SC_MINIMIZE
        SendMessage(f.Handle, 0x0112, new IntPtr(0xF020), IntPtr.Zero);
        Pump(200);
        Check("点最小化按钮同样收进托盘", !f.Visible && f.WindowState == FormWindowState.Normal,
            "Visible=" + f.Visible + " State=" + f.WindowState);
        f.ShowUpdateWindow(true);
        Pump(120);
        Check("再次从托盘恢复可见且非最小化", f.Visible && f.WindowState == FormWindowState.Normal,
            "Visible=" + f.Visible + " State=" + f.WindowState);

        // ---- 2. 后台升级成功 ----
        Console.WriteLine("[后台升级：成功]");
        notes.Clear(); tray.Clear();
        UpdateService.InstallerRan = false;
        UpdateService.DownloadStarted = false;
        bg.PerformClick();
        Pump(250);

        Check("点「后台升级」后窗口立刻收进托盘", !f.Visible);
        Check("弹出后台下载气泡", notes.Exists(s => s.Contains("正在后台下载更新")));
        Check("后台下载已经开始", UpdateService.DownloadStarted);
        Check("下载中托盘文字显示进度", tray.Exists(s => s != null && s.Contains("后台更新") && s.Contains("100%")));

        UpdateService.Gate.TrySetResult("C:\\fake\\QuickPreview-Setup-9.9.9-x64.exe");
        Pump(600);

        Check("下载完成后启动安装程序", UpdateService.InstallerRan);
        Check("下载完成后请求宿主退出以完成安装", exitCalls == 1);
        Check("退出前托盘文字恢复默认", tray.Exists(s => s == null));

        f.Dispose();

        // ---- 3. 后台升级失败 ----
        Console.WriteLine("[后台升级：失败]");
        notes.Clear(); tray.Clear();
        exitCalls = 0;
        UpdateService.DownloadMode = "fail";
        UpdateService.InstallerRan = false;
        UpdateService.DownloadStarted = false;

        var f2 = NewForm(notes, tray, () => exitCalls++);
        f2.ShowUpdateWindow(true);
        Pump(150);
        Field<Button>(f2, "_btnBackground").PerformClick();
        Pump(500);

        Check("失败后窗口仍收在托盘", !f2.Visible);
        Check("失败有托盘气泡", notes.Exists(s => s.Contains("后台更新失败")));
        Check("失败未启动安装程序", !UpdateService.InstallerRan);
        Check("失败后托盘文字恢复默认", tray.Exists(s => s == null));

        f2.ShowUpdateWindow(true);
        Pump(120);
        Check("失败后可从托盘打开查看原因", f2.Visible);
        Check("状态栏写明失败原因", Field<Label>(f2, "_status").Text.Contains("更新失败"), "实际=" + Field<Label>(f2, "_status").Text);
        var bg2 = Field<Button>(f2, "_btnBackground");
        Check("失败后「后台升级」按钮恢复可用", bg2.Visible && bg2.Enabled, "Visible=" + bg2.Visible + " Enabled=" + bg2.Enabled);
        f2.Dispose();

        // ---- 4. 便携版不给「后台升级」 ----
        Console.WriteLine("[便携版]");
        UpdateService.Installed = false;
        var f3 = new UpdateForm(MakeInfo(), () => { }, null, null);
        f3.StartPosition = FormStartPosition.Manual;
        f3.Location = new Point(-3200, -3200);
        f3.ShowUpdateWindow(true);
        Pump(150);
        var bg3 = Field<Button>(f3, "_btnBackground");
        Check("便携版不显示「后台升级」", bg3 != null && !bg3.Visible);
        f3.Dispose();

        Console.WriteLine();
        Console.WriteLine("通过 " + pass + " 项，失败 " + fail + " 项");
        return fail == 0 ? 0 : 1;
    }
}
'''


def main():
    if not os.path.exists(DOTNET):
        print("找不到 dotnet：" + DOTNET)
        return 3

    work = tempfile.mkdtemp(prefix="qp_updtray_")
    try:
        with open(os.path.join(work, "updatetraytest.csproj"), "w", encoding="utf-8") as f:
            f.write(CSPROJ)
        with open(os.path.join(work, "Stubs.cs"), "w", encoding="utf-8") as f:
            f.write(STUBS)
        with open(os.path.join(work, "Program.cs"), "w", encoding="utf-8") as f:
            f.write(PROGRAM)
        shutil.copyfile(os.path.join(SRC_DIR, "UpdateForm.cs"), os.path.join(work, "UpdateForm.cs"))

        env = dict(os.environ)
        env["DOTNET_ROOT"] = os.path.dirname(DOTNET)

        build = subprocess.run([DOTNET, "build", "-c", "Release", "--nologo", "-v", "q"],
                               cwd=work, capture_output=True, env=env)
        if build.returncode != 0:
            print("编译失败：")
            print(build.stdout.decode("utf-8", "replace")[-3000:])
            print(build.stderr.decode("utf-8", "replace")[-2000:])
            return 2

        exe = os.path.join(work, "bin", "Release", "net8.0-windows", "updatetraytest.exe")
        run = subprocess.run([exe], cwd=work, capture_output=True, env=env, timeout=120)
        print(run.stdout.decode("utf-8", "replace").rstrip())
        if run.returncode != 0:
            print(run.stderr.decode("utf-8", "replace")[-1000:])
        return run.returncode
    finally:
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
