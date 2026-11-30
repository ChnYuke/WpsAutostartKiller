// ============================================================================
//  WpsProcessGuard.cs  —  WPS 残留进程守护（独立 winexe，单独编译）
//  编译：csc /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001
//              /r:System.dll /r:System.Core.dll
//              /out:dist\WpsProcessGuard.exe src\WpsProcessGuard.cs
//  用法：
//    WpsProcessGuard.exe --daemon --mode=all|keep-sync [--grace=1] [--root=PATH]
//    WpsProcessGuard.exe --once   --mode=all|keep-sync [--grace=1]
//    WpsProcessGuard.exe --auto   [--mode=all|keep-sync] [--grace=1] [--ui-wait=0]
//    WpsProcessGuard.exe --status
//    WpsProcessGuard.exe --selftest
//
//  四条硬规则（都来自实测，改动前请先读）：
//    1) 只引用 System.dll / System.Core.dll。它是登录时由计划任务拉起的常驻小进程，
//       体积越小起来越快，也绝不能再拖进 WinForms / Drawing / ServiceProcess。
//    2) 目标判定优先看「进程镜像路径是否在 WPS 根下」，进程名只是路径读不到时的退路。
//       本机实测 office6\wps.exe 与用户目录里任意同名 exe 不可混为一谈。
//    3) 「WPS 是否开着」只看可见顶层窗口，并且必须排除 IME / 托盘 / Chrome 消息窗：
//       关掉主窗口后所有窗口 IsWindowVisible=false，正是要清残留的时刻；
//       而最小化窗口仍然 visible=true，绝不能误杀。
//    4) winexe 没有自己的控制台：任何输出都要先 AttachConsole(-1) 再
//       Console.OpenStandardOutput() 直接写句柄（照抄主程序 SelfTest.WriteStdout）。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace WpsAutostartKiller
{
    internal static class GuardProgram
    {
        // ── 版本 ──
        private const string Version = "2.0.1";

        // ── 进程名表（契约 §3.3；顺序即清理顺序）──
        private static readonly string[] EditorNames = new string[]
        {
            "wps", "et", "wpp", "wpspdf", "wpsoffice", "wpscenter", "wpslingxi"
        };

        private static readonly string[] HelperNames = new string[]
        {
            "promecefpluginhost", "ksomisc", "pintaskbar", "photolaunch", "wpscli",
            "kwpsconvert", "transerr", "kcrashdumper", "ksystemsharehost", "wpsaidraftcli",
            "kvpet", "kvpins", "wpsnotify", "kwinappinstaller", "updatepolicy"
        };

        private static readonly string[] UpdateNames = new string[]
        {
            "ksolaunch", "wpsupdate", "updateself"
        };

        private static readonly string[] CloudNames = new string[]
        {
            "wpscloudsvr", "wpscloudlaunch"
        };

        // 全部候选名（路径不可读时用）
        private static readonly string[] AllNames = BuildAllNames();

        // 绝不结束的进程名
        private static readonly string[] NeverNames = new string[]
        {
            "explorer", "conhost", "wpsprocessguard", "wpsautostartkiller", "system", "idle"
        };

        // 窗口类名黑名单（精确）
        private static readonly string[] ClassBlackExact = new string[]
        {
            "IME", "MSCTFIME UI", "Qt5QWindowToolSaveBits", "Chrome_SystemMessageWindow",
            "Base_PowerMessageWindow", "FileMonHideWnd", "tooltips_class32", "#32768",
            "GDI+ Hook Window Class", "Shell_TrayWnd", "Progman", "WorkerW"
        };

        // 窗口类名黑名单（前缀，对应契约里的 xxx* 写法）
        private static readonly string[] ClassBlackPrefix = new string[]
        {
            "QEventDispatcherWin32_Internal_Widget", "__#_ACCOUNTSDK", "KAccountWnd"
        };

        // ── 运行期状态（daemon 单线程写，其它命令只读）──
        private static string _mode = "off";
        private static int _grace = 1;
        private static DateTime _started = DateTime.Now;
        private static bool _sawUi = false;
        private static DateTime _lastAlive = DateTime.MinValue;
        private static DateTime _lastCleanup = DateTime.MinValue;
        private static string _lastReason = "";
        private static int _lastKilled = 0;
        private static int _lastGone = 0;
        private static string _lastKilledList = "";
        private static string _lastKept = "";
        private static string _lastFailed = "";
        private static string _phase = "";          // monitoring / cleaning / exited（--auto 与 --daemon 用）
        private static DateTime _lastExitAt = DateTime.MinValue;
        private static string _lastExitReason = "";
        private static bool _uiNow = false;

        // ── 输出 ──
        private static StreamWriter _out;

        // ════════════════════════════════════════════════════════════════
        //  入口
        // ════════════════════════════════════════════════════════════════
        private static int Main(string[] args)
        {
            // winexe 没有自己的控制台。父进程已经重定向了标准输出（自动化 / QA 脚本）时
            // 必须保留那个句柄 —— 盲目 AttachConsole(-1) 会把句柄换回控制台，重定向就空了。
            // 只有句柄无效（双击 / 计划任务 / 纯控制台）时才去借父进程的控制台。
            try
            {
                IntPtr h = GetStdHandle(-11);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) AttachConsole(-1);
            }
            catch { }

            string cmd = "";
            string modeArg = null;
            int graceArg = -1;
            int uiWaitArg = -1;
            string rootArg = null;

            if (args != null)
            {
                foreach (string raw in args)
                {
                    string a = (raw ?? "").Trim();
                    if (a.Length == 0) continue;
                    string low = a.ToLowerInvariant();
                    if (low.StartsWith("--mode=", StringComparison.Ordinal)) { modeArg = a.Substring(7).Trim(); continue; }
                    if (low.StartsWith("--grace=", StringComparison.Ordinal))
                    {
                        int g;
                        if (int.TryParse(a.Substring(8).Trim(), out g)) graceArg = g;
                        continue;
                    }
                    if (low.StartsWith("--ui-wait=", StringComparison.Ordinal))
                    {
                        int uw;
                        if (int.TryParse(a.Substring(10).Trim(), out uw)) uiWaitArg = uw;
                        continue;
                    }
                    if (low.StartsWith("--root=", StringComparison.Ordinal)) { rootArg = a.Substring(7).Trim().Trim('"'); continue; }
                    if (cmd.Length == 0) cmd = low.TrimStart('-', '/');
                }
            }

            if (cmd == "selftest") return DoSelfTest(rootArg);
            if (cmd == "status") return DoStatus();
            if (cmd == "once") return DoOnce(modeArg, graceArg);
            if (cmd == "auto") return DoAuto(modeArg, graceArg, uiWaitArg);
            if (cmd == "daemon") return DoDaemon(modeArg, graceArg, rootArg);

            Write(Usage());
            return 2;
        }

        private static string Usage()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("WpsProcessGuard v" + Version + "  —  WPS 残留进程守护");
            sb.AppendLine();
            sb.AppendLine("用法：");
            sb.AppendLine("  WpsProcessGuard.exe --daemon --mode=all|keep-sync [--grace=1] [--root=PATH]");
            sb.AppendLine("  WpsProcessGuard.exe --once   --mode=all|keep-sync [--grace=1]");
            sb.AppendLine("  WpsProcessGuard.exe --auto   [--mode=all|keep-sync] [--grace=1] [--ui-wait=0]");
            sb.AppendLine("  WpsProcessGuard.exe --status");
            sb.AppendLine("  WpsProcessGuard.exe --selftest");
            sb.AppendLine();
            sb.AppendLine("模式：");
            sb.AppendLine("  all        关闭 WPS 后结束所有 WPS 相关进程");
            sb.AppendLine("  keep-sync  只结束编辑器与周边进程，保留 wpscloudsvr / wpscloudlaunch");
            sb.AppendLine();
            sb.AppendLine("状态目录：" + StateDir);
            return sb.ToString();
        }

        private static void Write(string s)
        {
            try
            {
                if (_out == null)
                {
                    Stream stdout = Console.OpenStandardOutput();
                    if (stdout == null) return;
                    _out = new StreamWriter(stdout, new UTF8Encoding(false));
                }
                _out.Write(s);
                if (s == null || s.Length == 0 || s[s.Length - 1] != '\n') _out.Write(Environment.NewLine);
                _out.Flush();
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════════
        //  路径（契约 §2.1）
        // ════════════════════════════════════════════════════════════════
        private static string LocalAppData
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
        }

        private static string StateDir
        {
            get { return Path.Combine(LocalAppData, @"Kingsoft\WpsAutostartKiller"); }
        }

        private static string ConfigFile { get { return Path.Combine(StateDir, "guard.json"); } }
        private static string StateFile { get { return Path.Combine(StateDir, "guard-state.json"); } }
        private static string LogFile { get { return Path.Combine(StateDir, "guard.log"); } }

        private static string ProgramFiles
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles); }
        }

        private static string ProgramFilesX86
        {
            get
            {
                string p = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
                return string.IsNullOrEmpty(p) ? ProgramFiles : p;
            }
        }

        private static string TempDir
        {
            get
            {
                try { return Path.GetTempPath(); }
                catch { return null; }
            }
        }

        private static string SelfExeDir
        {
            get
            {
                try { return Path.GetDirectoryName(typeof(GuardProgram).Assembly.Location); }
                catch { return null; }
            }
        }

        // ════════════════════════════════════════════════════════════════
        //  日志
        // ════════════════════════════════════════════════════════════════
        private static void Log(string msg)
        {
            try
            {
                Directory.CreateDirectory(StateDir);
                FileInfo fi = new FileInfo(LogFile);
                if (fi.Exists && fi.Length > 1024 * 1024)
                {
                    // >1MB 轮转为 guard.log.1（只留一代，避免无限膨胀）
                    try
                    {
                        string bak = LogFile + ".1";
                        if (File.Exists(bak)) File.Delete(bak);
                        File.Move(LogFile, bak);
                    }
                    catch { }
                }
                File.AppendAllText(LogFile,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════════
        //  WPS 根（契约 §3.2）
        // ════════════════════════════════════════════════════════════════
        private static List<string> CollectRoots(string extra)
        {
            List<string> roots = new List<string>();

            // ① 注册表 InstallRoot（大小写两种写法都试，HKCU 优先）
            AddRegRoot(roots, Registry.CurrentUser, @"SOFTWARE\Kingsoft\Office\6.0\Common");
            AddRegRoot(roots, Registry.CurrentUser, @"SOFTWARE\Kingsoft\Office\6.0\common");
            AddRegRoot(roots, Registry.LocalMachine, @"SOFTWARE\Kingsoft\Office\6.0\Common");
            AddRegRoot(roots, Registry.LocalMachine, @"SOFTWARE\Kingsoft\Office\6.0\common");
            AddRegRoot(roots, Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Kingsoft\Office\6.0\Common");
            AddRegRoot(roots, Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Kingsoft\Office\6.0\common");

            // ②③④ 固定目录
            AddDirRoot(roots, Path.Combine(LocalAppData, @"Kingsoft\WPS Office"));
            AddDirRoot(roots, Path.Combine(LocalAppData, @"Kingsoft\WPS Cloud Files"));
            AddDirRoot(roots, Path.Combine(ProgramFiles, "Kingsoft"));
            AddDirRoot(roots, Path.Combine(ProgramFilesX86, "Kingsoft"));

            // --root=PATH 显式补充（计划任务里可用来钉死非常规安装）
            if (!string.IsNullOrEmpty(extra)) AddDirRoot(roots, extra);

            return roots;
        }

        private static void AddRegRoot(List<string> roots, RegistryKey root, string sub)
        {
            try
            {
                using (RegistryKey k = root.OpenSubKey(sub))
                {
                    if (k == null) return;
                    string ir = k.GetValue("InstallRoot") as string;
                    if (string.IsNullOrEmpty(ir)) return;
                    AddDirRoot(roots, ir);
                }
            }
            catch { }
        }

        private static void AddDirRoot(List<string> roots, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                if (!Directory.Exists(dir)) return;
                string norm = dir.TrimEnd('\\');
                foreach (string r in roots)
                    if (string.Equals(r, norm, StringComparison.OrdinalIgnoreCase)) return;
                roots.Add(norm);
            }
            catch { }
        }

        private static bool IsUnderWps(string path, List<string> roots)
        {
            if (string.IsNullOrEmpty(path)) return false;
            foreach (string root in roots)
            {
                string prefix = root.TrimEnd('\\') + "\\";
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>排除前缀：状态目录、守护自身 exe 所在目录、%TEMP%。</summary>
        private static bool IsExcluded(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string sd = StateDir.TrimEnd('\\') + "\\";
            if (path.StartsWith(sd, StringComparison.OrdinalIgnoreCase)) return true;

            string selfDir = SelfExeDir;
            if (!string.IsNullOrEmpty(selfDir))
            {
                string sd2 = selfDir.TrimEnd('\\') + "\\";
                if (path.StartsWith(sd2, StringComparison.OrdinalIgnoreCase)) return true;
            }

            string tmp = TempDir;
            if (!string.IsNullOrEmpty(tmp))
            {
                string td = tmp.TrimEnd('\\') + "\\";
                if (path.StartsWith(td, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // ════════════════════════════════════════════════════════════════
        //  进程判定（契约 §3.3）
        // ════════════════════════════════════════════════════════════════
        private sealed class Item
        {
            public int Pid;
            public string Name;   // ProcessName
            public string Path;   // 镜像路径；取不到为 "unknown"
            public int Rank;      // 0 编辑器 1 周边 2 更新 3 云 4 其它

            public string Tag
            {
                get { return Name + "#" + Pid; }
            }
        }

        private sealed class KillSet
        {
            public List<Item> Targets = new List<Item>();
            public List<Item> Kept = new List<Item>();
        }

        private static string[] BuildAllNames()
        {
            List<string> l = new List<string>();
            l.AddRange(EditorNames);
            l.AddRange(HelperNames);
            l.AddRange(UpdateNames);
            l.AddRange(CloudNames);
            return l.ToArray();
        }

        private static bool NameIn(string[] table, string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string s in table)
                if (string.Equals(s, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool NameInAll(string name)
        {
            return NameIn(AllNames, name);
        }

        private static string SafePath(Process p)
        {
            try
            {
                string f = p.MainModule.FileName;
                return string.IsNullOrEmpty(f) ? null : f;
            }
            catch { return null; }
        }

        private static int OwnPid
        {
            get { try { return Process.GetCurrentProcess().Id; } catch { return -1; } }
        }

        private static KillSet CollectTargets(List<string> roots, bool keepSync)
        {
            KillSet ks = new KillSet();
            Process[] all;
            try { all = Process.GetProcesses(); }
            catch { return ks; }

            int self = OwnPid;
            foreach (Process p in all)
            {
                try
                {
                    int pid = p.Id;
                    if (pid == self) continue;

                    string name = null;
                    try { name = p.ProcessName; } catch { }
                    if (string.IsNullOrEmpty(name)) continue;
                    if (NameIn(NeverNames, name)) continue;

                    string path = SafePath(p);
                    bool hit;
                    if (!string.IsNullOrEmpty(path))
                    {
                        // 路径可读：只按路径判定，名字不参与
                        if (IsExcluded(path)) { continue; }
                        hit = IsUnderWps(path, roots);
                    }
                    else
                    {
                        // 路径不可读：名字必须在四张表里
                        hit = NameInAll(name);
                        path = "unknown";
                    }
                    if (!hit) continue;

                    Item it = new Item();
                    it.Pid = pid;
                    it.Name = name;
                    it.Path = path;
                    it.Rank = RankOf(name, !keepSync);

                    if (keepSync && NameIn(CloudNames, name)) ks.Kept.Add(it);
                    else ks.Targets.Add(it);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            ks.Targets.Sort(CompareItem);
            return ks;
        }

        /// <summary>
        /// 清理顺序。实测教训（2026-11-29）：先杀编辑器、最后杀 wpscloudsvr 时，
        /// 云服务会在窗口期用 `wps.exe Run -Entry=EntryPoint … --from=qing` 重新拉起一个
        /// 隐藏的 wps.exe（父进程正是 wpscloudsvr），杀完立刻复活。
        /// 所以 all 模式必须「先杀复活器（云服务），再杀编辑器」。
        /// keep-sync 模式不碰云服务，按编辑器 → 周边 → 更新器排序。
        /// </summary>
        private static int RankOf(string name, bool cloudFirst)
        {
            if (cloudFirst)
            {
                if (NameIn(CloudNames, name)) return 0;
                if (NameIn(EditorNames, name)) return 1;
                if (NameIn(HelperNames, name)) return 2;
                if (NameIn(UpdateNames, name)) return 3;
                return 4;
            }
            if (NameIn(EditorNames, name)) return 0;
            if (NameIn(HelperNames, name)) return 1;
            if (NameIn(UpdateNames, name)) return 2;
            if (NameIn(CloudNames, name)) return 3;
            return 4;
        }

        private static int CompareItem(Item a, Item b)
        {
            if (a.Rank != b.Rank) return a.Rank.CompareTo(b.Rank);
            return a.Pid.CompareTo(b.Pid);
        }

        // ════════════════════════════════════════════════════════════════
        //  父进程查询（Toolhelp32 快照）
        //
        //  用 kernel32 的 CreateToolhelp32Snapshot 而不是 WMI / System.Management：
        //    · 守护 exe 只引用 System.dll / System.Core.dll，加 System.Management 会破坏这条约束；
        //    · WMI 首次查询要起 COM/WMI 服务，冷启动 50–200ms，服务被禁用时还会直接失败；
        //    · Toolhelp 一次快照 ~1ms，纯 P/Invoke，和本文件其它 user32 调用同风格。
        // ════════════════════════════════════════════════════════════════
        private const uint TH32CS_SNAPPROCESS = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        /// <summary>pid → 父 pid 快照；取不到时返回空表（调用方按「未知父进程」处理）。</summary>
        private static Dictionary<int, int> SnapshotParents()
        {
            Dictionary<int, int> map = new Dictionary<int, int>();
            IntPtr snap = IntPtr.Zero;
            try
            {
                snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
                if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;

                PROCESSENTRY32 pe = new PROCESSENTRY32();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (!Process32First(snap, ref pe)) return map;
                do
                {
                    map[(int)pe.th32ProcessID] = (int)pe.th32ParentProcessID;
                }
                while (Process32Next(snap, ref pe));
            }
            catch { }
            finally
            {
                if (snap != IntPtr.Zero && snap != new IntPtr(-1))
                {
                    try { CloseHandle(snap); } catch { }
                }
            }
            return map;
        }

        // ════════════════════════════════════════════════════════════════
        //  UI 存活判定（契约 §3.4）
        // ════════════════════════════════════════════════════════════════
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        private static string ClassOf(IntPtr h)
        {
            try
            {
                StringBuilder sb = new StringBuilder(512);
                int n = GetClassName(h, sb, sb.Capacity);
                return n > 0 ? sb.ToString() : "";
            }
            catch { return ""; }
        }

        private static string TitleOf(IntPtr h)
        {
            try
            {
                StringBuilder sb = new StringBuilder(512);
                int n = GetWindowText(h, sb, sb.Capacity);
                return n > 0 ? sb.ToString() : "";
            }
            catch { return ""; }
        }

        private static bool IsBlackClass(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            foreach (string s in ClassBlackExact)
                if (string.Equals(s, cls, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string s in ClassBlackPrefix)
                if (cls.StartsWith(s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>pid 是否属于 WPS（路径优先，名字兜底）。cache 用于一次枚举内复用。</summary>
        private static bool IsWpsPid(int pid, List<string> roots, Dictionary<int, bool> cache)
        {
            bool v;
            if (cache != null && cache.TryGetValue(pid, out v)) return v;

            bool result = false;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    string name = null;
                    try { name = p.ProcessName; } catch { }
                    if (!string.IsNullOrEmpty(name) && NameIn(NeverNames, name)) result = false;
                    else
                    {
                        string path = SafePath(p);
                        if (!string.IsNullOrEmpty(path))
                        {
                            if (IsExcluded(path)) result = false;
                            else result = IsUnderWps(path, roots);
                        }
                        else result = NameInAll(name);
                    }
                }
            }
            catch { result = false; }

            if (cache != null) cache[pid] = result;
            return result;
        }

        private static bool UiAlive(List<string> roots)
        {
            bool alive = false;
            Dictionary<int, bool> cache = new Dictionary<int, bool>();

            EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
            {
                if (alive) return false;
                try
                {
                    if (!IsWindowVisible(h)) return true;

                    string cls = ClassOf(h);
                    if (IsBlackClass(cls)) return true;

                    uint rawPid;
                    GetWindowThreadProcessId(h, out rawPid);
                    if (rawPid == 0) return true;

                    if (!IsWpsPid((int)rawPid, roots, cache)) return true;

                    // 尺寸门槛：≥ 200x120，或主窗口类 OpusApp（无条件算）
                    bool big = true;   // 拿不到矩形时按「开着」处理，宁可少杀也不误杀
                    RECT r;
                    if (GetWindowRect(h, out r))
                    {
                        int w = r.Right - r.Left;
                        int hh = r.Bottom - r.Top;
                        big = (w >= 200 && hh >= 120);
                    }

                    if (big || string.Equals(cls, "OpusApp", StringComparison.OrdinalIgnoreCase))
                    {
                        alive = true;
                        return false;
                    }
                }
                catch { }
                return true;
            };

            try { EnumWindows(cb, IntPtr.Zero); }
            catch { }
            GC.KeepAlive(cb);
            return alive;
        }

        // ════════════════════════════════════════════════════════════════
        //  状态文件（契约 §3.6，原子写）
        // ════════════════════════════════════════════════════════════════
        private static string J(string s)
        {
            if (s == null) return "";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string T(DateTime d)
        {
            return d == DateTime.MinValue ? "" : d.ToString("yyyy-MM-dd HH:mm:ss");
        }

        private static void WriteState()
        {
            try
            {
                Directory.CreateDirectory(StateDir);
                int pid = OwnPid;
                StringBuilder sb = new StringBuilder();
                sb.Append("{");
                sb.Append("\"pid\":").Append(pid);
                sb.Append(",\"mode\":\"").Append(J(_mode)).Append("\"");
                sb.Append(",\"grace\":").Append(_grace);
                sb.Append(",\"startedAt\":\"").Append(T(_started)).Append("\"");
                sb.Append(",\"uiAlive\":").Append(_uiNow ? "true" : "false");
                sb.Append(",\"sawUi\":").Append(_sawUi ? "true" : "false");
                sb.Append(",\"lastCleanupAt\":\"").Append(T(_lastCleanup)).Append("\"");
                sb.Append(",\"lastCleanupReason\":\"").Append(J(_lastReason)).Append("\"");
                sb.Append(",\"lastKilled\":").Append(_lastKilled);
                sb.Append(",\"lastKilledList\":\"").Append(J(_lastKilledList)).Append("\"");
                sb.Append(",\"lastGone\":").Append(_lastGone);
                sb.Append(",\"lastKept\":\"").Append(J(_lastKept)).Append("\"");
                sb.Append(",\"lastFailed\":\"").Append(J(_lastFailed)).Append("\"");
                sb.Append(",\"phase\":\"").Append(J(_phase)).Append("\"");
                sb.Append(",\"lastExitAt\":\"").Append(T(_lastExitAt)).Append("\"");
                sb.Append(",\"lastExitReason\":\"").Append(J(_lastExitReason)).Append("\"");
                sb.Append(",\"heartbeat\":\"").Append(T(DateTime.Now)).Append("\"");
                sb.Append("}");

                string text = sb.ToString();
                string tmp = StateFile + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                try
                {
                    if (File.Exists(StateFile)) File.Replace(tmp, StateFile, null);
                    else File.Move(tmp, StateFile);
                }
                catch
                {
                    try
                    {
                        File.Copy(tmp, StateFile, true);
                        File.Delete(tmp);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════════
        //  配置读取（guard.json）
        // ════════════════════════════════════════════════════════════════
        private static string JsonGet(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return "";
            int i = json.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return "";
            int c = json.IndexOf(':', i + key.Length + 2);
            if (c < 0) return "";
            int p = c + 1;
            while (p < json.Length && (json[p] == ' ' || json[p] == '\t')) p++;
            if (p >= json.Length) return "";
            if (json[p] == '"')
            {
                int e = p + 1;
                while (e < json.Length && json[e] != '"') e++;
                if (e >= json.Length) return "";
                return json.Substring(p + 1, e - p - 1);
            }
            int e2 = p;
            while (e2 < json.Length && json[e2] != ',' && json[e2] != '}' && json[e2] != '\r' && json[e2] != '\n') e2++;
            return json.Substring(p, e2 - p).Trim();
        }

        private static string ReadConfigText()
        {
            try
            {
                if (!File.Exists(ConfigFile)) return "";
                return File.ReadAllText(ConfigFile, Encoding.UTF8);
            }
            catch { return ""; }
        }

        // ════════════════════════════════════════════════════════════════
        //  清理（契约 §3.5 Cleanup + 复活/失败分类修正）
        // ════════════════════════════════════════════════════════════════

        // KillOne 的三种结果
        private const int KillOk = 0;
        private const int KillGone = 1;     // 进程已经自己退了（父进程死后的正常连带退出）
        private const int KillFail = 2;     // 真正的失败（权限等）
        private const int MaxPasses = 3;
        private const int PassIntervalMs = 500;

        /// <summary>
        /// 结束一个进程并分类结果。
        /// 关键点：promecefpluginhost 在 wps.exe 死掉后会自己退出，此时 Kill() 抛
        /// InvalidOperationException / ArgumentException / ERROR_ACCESS_DENIED —— 这都不是
        /// 「我们没杀成」，而是「它已经没了」。所以杀之前先看 HasExited，杀之后再看一次，
        /// 已退出的一律算 gone；只有真正拿不到权限/句柄的才算 failed 并带上 Win32 错误码。
        /// </summary>
        private static int KillOne(int pid, out int win32)
        {
            win32 = 0;
            Process p = null;
            try
            {
                try { p = Process.GetProcessById(pid); }
                catch (ArgumentException) { return KillGone; }        // 已经不在
                catch (Exception ex)
                {
                    win32 = ErrCode(ex);
                    return KillFail;
                }

                bool exited;
                try { exited = p.HasExited; }
                catch { exited = true; }
                if (exited) return KillGone;

                p.Kill();
                try { p.WaitForExit(3000); } catch { }
                try { return p.HasExited ? KillOk : KillOk; }
                catch { return KillOk; }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                win32 = ex.NativeErrorCode;
                // 5 = ERROR_ACCESS_DENIED，87 = ERROR_INVALID_PARAMETER（进程刚退）
                if (win32 == 87) return KillGone;
                // 杀失败后再确认一次：多半是它已经自己退了
                if (!StillAlive(pid)) return KillGone;
                return KillFail;
            }
            catch (InvalidOperationException)
            {
                return KillGone;   // 进程在 Kill 之前就退出了
            }
            catch (Exception ex)
            {
                win32 = ErrCode(ex);
                if (!StillAlive(pid)) return KillGone;
                return KillFail;
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        private static int ErrCode(Exception ex)
        {
            System.ComponentModel.Win32Exception w = ex as System.ComponentModel.Win32Exception;
            if (w != null) return w.NativeErrorCode;
            try { return Marshal.GetLastWin32Error(); }
            catch { return 0; }
        }

        private static bool StillAlive(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid)) { return !p.HasExited; }
            }
            catch { return false; }
        }

        private static string Join(List<string> list)
        {
            if (list == null || list.Count == 0) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(';');
                sb.Append(list[i]);
            }
            return sb.ToString();
        }

        private sealed class CleanStats
        {
            public List<string> Killed = new List<string>();
            public List<string> Gone = new List<string>();
            public List<string> Failed = new List<string>();
            public List<string> Kept = new List<string>();
            // pid → 首次判定为 cloud-host 时的那条标签（含轮次），保证「按 PID 去重」
            public Dictionary<int, string> CloudHostTags = new Dictionary<int, string>();
            public int Passes;
            public int LastPassKilled;
        }

        /// <summary>
        /// keep-sync 专用：祖先链上出现「被保留的云服务」的进程不再追杀。
        /// 只判直接父进程不够 —— 实测 wpscloudsvr 拉起隐藏 wps.exe，那个 wps.exe 又拉起
        /// 一整套 promecefpluginhost；只保留 wps.exe 而继续杀它的子进程，就会变成
        /// 「杀子 → 父再造一个子」的无限churn（2026-11-29 实测：一轮里 promecef 换了 4 个 PID）。
        /// 所以沿父链往上走，命中云进程即整枝保留。
        /// </summary>
        private static bool DescendsFromCloud(int pid, Dictionary<int, int> parents, HashSet<int> clouds)
        {
            if (clouds == null || clouds.Count == 0) return false;
            int cur = pid;
            int guard = 0;
            while (guard++ < 16)
            {
                int pp;
                if (!parents.TryGetValue(cur, out pp)) return false;
                if (clouds.Contains(pp)) return true;
                if (pp == cur || pp <= 4) return false;   // 4 以下都是系统进程，走到顶了
                cur = pp;
            }
            return false;
        }

        private static void AddUnique(List<string> list, string tag)
        {
            if (tag == null) return;
            if (!list.Contains(tag)) list.Add(tag);
        }

        private static void FilterCloudHost(KillSet ks, Dictionary<int, int> parents, CleanStats st)
        {
            if (ks.Kept.Count == 0) return;
            HashSet<int> clouds = new HashSet<int>();
            foreach (Item it in ks.Kept)
                if (NameIn(CloudNames, it.Name)) clouds.Add(it.Pid);
            if (clouds.Count == 0) return;

            List<Item> move = new List<Item>();
            foreach (Item it in ks.Targets)
            {
                if (!DescendsFromCloud(it.Pid, parents, clouds)) continue;
                move.Add(it);

                // 按 PID 去重：同一个进程只在「首次判定那一轮」写一条 [KEEP]，
                // 后续轮次再枚举到它也仍然保留，但不再重复刷屏与重复计入 kept。
                if (!st.CloudHostTags.ContainsKey(it.Pid))
                {
                    string tag = it.Tag + "(cloud-host@p" + st.Passes + ")";
                    st.CloudHostTags[it.Pid] = tag;
                    AddUnique(st.Kept, tag);
                    Log("[KEEP] " + it.Tag + " 的祖先链上有保留的云服务，判定为 cloud-host（首次 pass " + st.Passes + "），不再追杀");
                }
            }
            foreach (Item it in move) ks.Targets.Remove(it);
        }

        /// <summary>
        /// 多轮清理：最多 3 轮，每轮重新枚举、只处理没试过的 PID（= 只杀新出现的）。
        /// 这样即使 wpscloudsvr 在窗口期又拉起一个隐藏 wps.exe，也会在第 2/3 轮被收掉。
        /// </summary>
        private static CleanStats RunCleanup(string reason, List<string> roots, bool logSkip)
        {
            CleanStats st = new CleanStats();
            bool keepSync = string.Equals(_mode, "keep-sync", StringComparison.OrdinalIgnoreCase);
            HashSet<int> attempted = new HashSet<int>();

            for (int pass = 1; pass <= MaxPasses; pass++)
            {
                st.Passes = pass;
                KillSet ks = CollectTargets(roots, keepSync);
                Dictionary<int, int> parents = SnapshotParents();

                if (keepSync) FilterCloudHost(ks, parents, st);
                else
                    foreach (Item it in ks.Kept) AddUnique(st.Kept, it.Tag);

                List<Item> todo = new List<Item>();
                foreach (Item it in ks.Targets)
                    if (!attempted.Contains(it.Pid)) todo.Add(it);

                if (todo.Count == 0)
                {
                    st.LastPassKilled = 0;
                    if (pass == 1)
                    {
                        if (logSkip) Log("[SKIP] reason=" + reason + " no target");
                        return st;
                    }
                    // 前一轮刚杀完：再等一轮，看会不会有复活；最多 3 轮就收手
                    if (pass < MaxPasses) Thread.Sleep(PassIntervalMs);
                    continue;
                }

                List<string> pk = new List<string>();
                List<string> pg = new List<string>();
                List<string> pf = new List<string>();
                foreach (Item it in todo)
                {
                    attempted.Add(it.Pid);
                    int win32;
                    int r = KillOne(it.Pid, out win32);
                    if (r == KillFail) r = KillOne(it.Pid, out win32);   // 失败再试一次
                    if (r == KillOk) pk.Add(it.Tag);
                    else if (r == KillGone) pg.Add(it.Tag);
                    else pf.Add(it.Tag + "(err=" + win32 + ")");
                }

                st.LastPassKilled = pk.Count;
                st.Killed.AddRange(pk);
                st.Gone.AddRange(pg);
                st.Failed.AddRange(pf);

                Log("[CLEAN] mode=" + _mode + " reason=" + reason + " pass=" + pass
                    + " killed=" + pk.Count + " gone=" + pg.Count
                    + " [" + Join(pk) + "] kept=[" + Join(st.Kept) + "]"
                    + " gone=[" + Join(pg) + "] failed=[" + Join(pf) + "]");

                if (pass < MaxPasses) Thread.Sleep(PassIntervalMs);
            }

            // 收尾：再枚举一次，报告「是否干净」
            try
            {
                int left = CountLeft(roots, keepSync);
                if (left > 0) Log("[NOT-CLEAN] reason=" + reason + " leftover=" + left);
                else if (keepSync) Log("[DONE] reason=" + reason + " clean（cloud-host 保留项除外）");
                else Log("[DONE] reason=" + reason + " clean");
            }
            catch { }

            return st;
        }

        /// <summary>现场还剩几个「该杀的目标」（keep-sync 下排除 cloud-host 整枝）。</summary>
        private static int CountLeft(List<string> roots, bool keepSync)
        {
            KillSet rest = CollectTargets(roots, keepSync);
            Dictionary<int, int> parents = SnapshotParents();
            HashSet<int> clouds = new HashSet<int>();
            if (keepSync)
            {
                foreach (Item it in rest.Kept)
                    if (NameIn(CloudNames, it.Name)) clouds.Add(it.Pid);
            }
            int n = 0;
            foreach (Item it in rest.Targets)
            {
                if (keepSync && DescendsFromCloud(it.Pid, parents, clouds)) continue;
                n++;
            }
            return n;
        }

        private static int Cleanup(string reason, List<string> roots)
        {
            CleanStats st = RunCleanup(reason, roots, true);
            if (st.Killed.Count == 0 && st.Failed.Count == 0 && st.Gone.Count == 0) return 0;

            _lastCleanup = DateTime.Now;
            _lastReason = reason;
            _lastKilled = st.Killed.Count;
            _lastKilledList = Join(st.Killed);
            _lastKept = Join(st.Kept);
            _lastFailed = Join(st.Failed);
            _lastGone = st.Gone.Count;

            Log("[SUM] mode=" + _mode + " reason=" + reason + " passes=" + st.Passes
                + " killed=" + st.Killed.Count + " gone=" + st.Gone.Count
                + " kept=" + st.Kept.Count + " failed=" + st.Failed.Count);

            WriteState();
            return st.Killed.Count;
        }

        // ════════════════════════════════════════════════════════════════
        //  --daemon
        // ════════════════════════════════════════════════════════════════
        private static int DoDaemon(string modeArg, int graceArg, string rootArg)
        {
            string mode = NormalizeMode(modeArg, true);
            if (mode == null)
            {
                Write("错误：--daemon 需要 --mode=all 或 --mode=keep-sync");
                return 2;
            }

            Mutex mutex = null;
            bool created = false;
            try
            {
                mutex = new Mutex(true, @"Local\WpsAutostartKiller.Guard", out created);
            }
            catch { created = true; }

            if (!created)
            {
                Write("已有守护实例在运行（Local\\WpsAutostartKiller.Guard 已被占用），本实例退出。");
                Log("[EXIT] second instance ignored");
                return 0;
            }

            _mode = mode;
            _grace = ClampGrace(graceArg);
            _started = DateTime.Now;

            List<string> roots = null;
            try { roots = CollectRoots(rootArg); }
            catch { roots = new List<string>(); }

            Log("[START] mode=" + _mode + " grace=" + _grace + " pid=" + OwnPid
                + " roots=" + roots.Count + " exe=" + (SelfExeDir == null ? "?" : SelfExeDir));

            bool sawUi = false;
            bool startupDone = false;
            DateTime lastClean = DateTime.MinValue;
            DateTime? retryAt = null;
            int tick = 0;

            while (true)
            {
                try
                {
                    tick++;
                    if (tick % 30 == 1)
                    {
                        try { roots = CollectRoots(rootArg); } catch { }
                    }

                    DateTime now = DateTime.Now;
                    bool ui = UiAlive(roots);
                    _uiNow = ui;

                    if (ui)
                    {
                        sawUi = true;
                        _sawUi = true;
                        _lastAlive = now;
                    }

                    if (retryAt.HasValue && now >= retryAt.Value)
                    {
                        Cleanup("retry", roots);
                        lastClean = DateTime.Now;
                        retryAt = null;
                    }

                    if (ui)
                    {
                        if (tick % 5 == 0) WriteState();
                        Thread.Sleep(1000);
                        continue;
                    }

                    if (sawUi && (now - _lastAlive).TotalSeconds >= _grace && (now - lastClean).TotalSeconds >= 20)
                    {
                        int n = Cleanup("ui-closed", roots);
                        lastClean = DateTime.Now;
                        sawUi = false;
                        _sawUi = false;
                        if (n > 0) retryAt = DateTime.Now.AddSeconds(6);
                    }
                    else if (!sawUi && !startupDone && (now - _started).TotalSeconds >= Math.Max(_grace, 5))
                    {
                        startupDone = true;
                        int n = Cleanup("startup-residual", roots);
                        lastClean = DateTime.Now;
                        if (n > 0) retryAt = DateTime.Now.AddSeconds(6);
                    }

                    if (tick % 5 == 0) WriteState();
                }
                catch (Exception ex)
                {
                    Log("[ERROR] tick: " + ex.Message);
                }
                Thread.Sleep(1000);
            }
        }

        private static int DoOnce(string modeArg, int graceArg)
        {
            string mode = NormalizeMode(modeArg, true);
            if (mode == null)
            {
                Write("错误：--once 需要 --mode=all 或 --mode=keep-sync");
                return 2;
            }

            _mode = mode;
            _grace = ClampGrace(graceArg);
            _started = DateTime.Now;

            List<string> roots = CollectRoots(null);
            bool keepSync = string.Equals(mode, "keep-sync", StringComparison.OrdinalIgnoreCase);
            KillSet ks = CollectTargets(roots, keepSync);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== WpsProcessGuard --once ===");
            sb.AppendLine("时间     : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("模式     : " + mode + (keepSync ? "（保留同步与云盘）" : "（全清）"));
            sb.AppendLine("WPS 根   : " + roots.Count + " 个");
            foreach (string r in roots) sb.AppendLine("           " + r);
            sb.AppendLine("UI 存活  : " + (UiAlive(roots) ? "是（仍会清理，--once 是手动触发）" : "否"));
            sb.AppendLine("候选进程 : " + ks.Targets.Count + " 个");
            foreach (Item it in ks.Targets) sb.AppendLine("           - " + it.Tag + "   " + it.Path);
            sb.AppendLine("保留进程 : " + ks.Kept.Count + " 个");
            foreach (Item it in ks.Kept) sb.AppendLine("           = " + it.Tag + "   " + it.Path);

            if (ks.Targets.Count == 0)
            {
                sb.AppendLine("无目标进程，无需清理。");
                Log("[SKIP] reason=once no target");
                Write(sb.ToString());
                return 0;
            }

            sb.AppendLine();
            sb.AppendLine("--- 多轮清理（最多 " + MaxPasses + " 轮，间隔 " + PassIntervalMs + "ms）---");
            CleanStats st = RunCleanup("once", roots, false);

            _lastCleanup = DateTime.Now;
            _lastReason = "once";
            _lastKilled = st.Killed.Count;
            _lastKilledList = Join(st.Killed);
            _lastKept = Join(st.Kept);
            _lastFailed = Join(st.Failed);
            _lastGone = st.Gone.Count;

            sb.AppendLine();
            sb.AppendLine("轮次     : " + st.Passes + " 轮");
            sb.AppendLine("已结束   : " + st.Killed.Count + " 个  [" + _lastKilledList + "]");
            sb.AppendLine("已自行退出: " + st.Gone.Count + " 个  " + (st.Gone.Count == 0 ? "" : "[" + Join(st.Gone) + "]"));
            sb.AppendLine("保留     : " + (_lastKept.Length == 0 ? "（无）" : _lastKept));
            sb.AppendLine("失败     : " + (st.Failed.Count == 0 ? "（无）" : _lastFailed));

            int left = CountLeft(roots, keepSync);
            if (left == 0)
            {
                sb.AppendLine("清理后残留: 0 个   ✔ 干净"
                    + (keepSync && st.Kept.Count > 0 ? "（按 keep-sync 保留云服务及其宿主）" : ""));
            }
            else
            {
                sb.AppendLine("清理后残留: " + left + " 个   ！仍有残留（既不是保留项又还活着，见 guard.log）");
            }
            Write(sb.ToString());
            return (st.Failed.Count == 0 && left == 0) ? 0 : 1;
        }

        // ════════════════════════════════════════════════════════════════
        //  --auto（v2.0.1 按需守护）
        //
        //  一次生命周期 = 一次「WPS 会话」的守夜人：
        //    · WPS 开着      → 每秒监控，关窗满 grace 后清理 → 退出；
        //    · WPS 没开有残留 → 等 grace 后补清 → 退出（short-session 漏网补刀）；
        //    · WPS 没开没残留 → 立即退出，且不写 state / 不写日志 ——
        //      它每分钟会被计划任务唤醒一次，刷盘会把审计日志淹掉。
        //  单实例：拿不到 Local\WpsAutostartKiller.Guard 就直接退出（已有实例在管）。
        //  拉起方式：守卫壳启动钩子（点图标时立即）+ 计划任务每 1 分钟兜底。
        // ════════════════════════════════════════════════════════════════
        private static int DoAuto(string modeArg, int graceArg, int uiWaitArg)
        {
            string mode = NormalizeMode(modeArg, true);
            if (mode == null || mode == "off") mode = NormalizeMode(null, false);
            if (mode == null || mode == "off") mode = "all";   // 缺省 all
            _mode = mode;
            _grace = ClampGrace(graceArg);
            int uiWait = uiWaitArg;
            if (uiWait < 0) uiWait = 0;
            if (uiWait > 120) uiWait = 120;

            Mutex mutex = null;
            bool created = false;
            try { mutex = new Mutex(true, @"Local\WpsAutostartKiller.Guard", out created); }
            catch { created = true; }
            if (!created) return 0;   // 已有实例在管

            List<string> roots = CollectRoots(null);
            bool keepSync = string.Equals(_mode, "keep-sync", StringComparison.OrdinalIgnoreCase);

            DateTime started = DateTime.Now;
            DateTime startupCap = started.AddSeconds(MaxStartupWait);   // 启动宽限总上限 40s
            _started = started;

            // ────────────────────────────────────────────────────────
            //  启动宽限（发布阻断项 B2 的修复）
            //
            //  事故：守卫壳先拉起守护、再转发给 wpsoffice.exe。本机实测 WPS 要 ~3.8s 才出窗口，
            //  这期间「有进程、无可见窗口」是【正常启动态】，旧逻辑却把它判成残留，
            //  于是 --auto 立刻清理，把正在启动的 wpsoffice/wpscloudsvr/wps 杀掉 → 用户点图标闪退。
            //
            //  现在的判定：
            //    a) --ui-wait=N（守卫壳传 20s）：先等 UI 最多 N 秒，500ms 轮询，出 UI 即转监控；
            //    b) 无 UI 但有目标进程，且【任一目标 StartTime 距今 < 20s】⇒ 判为「启动中」，
            //       把截止时间延长到「该进程启动时刻 + 20s」，但整体不超过本次 --auto 启动后 40s；
            //       等待期间出 UI 即转监控，超时仍无 UI 才按残留清理；
            //    c) 无 UI 且无目标：ui-wait=0 时立即退出（保持「WPS 不在就没有常驻进程」）；
            //       ui-wait>0 时先等满 N 秒（等用户把 WPS 点起来），再退。
            //  一句话：只要目标进程「很年轻」，就认为它还在长身体，不杀。
            // ────────────────────────────────────────────────────────

            bool ui = false;
            if (uiWait > 0)
            {
                Log("[AUTO] mode=" + _mode + " grace=" + _grace + " ui=waiting budget=" + uiWait + "s pid=" + OwnPid);
                ui = WaitForUi(roots, started.AddSeconds(uiWait));
            }
            else
            {
                ui = UiAlive(roots);
            }
            _uiNow = ui;

            // 启动中的年轻进程：反复评估直到「出 UI」或「都变老」或「到达 40s 上限」
            while (!ui)
            {
                int left = CountLeft(roots, keepSync);
                if (left == 0) break;

                double youngest = YoungestTargetAgeSeconds(roots, keepSync);
                if (youngest >= YoungStartSeconds) break;   // 全是老进程 ⇒ 确实是残留

                DateTime byProc = DateTime.Now.AddSeconds(YoungStartSeconds - youngest + 0.5);
                DateTime deadline = byProc < startupCap ? byProc : startupCap;
                if (deadline <= DateTime.Now) break;        // 已到总上限

                Log("[AUTO] ui=waiting-young youngest=" + ((int)youngest) + "s residual=" + left
                    + " deadline=" + deadline.ToString("HH:mm:ss"));
                ui = WaitForUi(roots, deadline);
            }
            _uiNow = ui;

            if (!ui)
            {
                int left = CountLeft(roots, keepSync);
                if (left == 0)
                {
                    if (uiWait == 0)
                    {
                        // 无 UI 无残留、也不需要等待 ⇒ 毫秒级退出，不写 state、不写日志
                        return 0;
                    }
                    _phase = "exited";
                    _lastExitAt = DateTime.Now;
                    _lastExitReason = "no-ui-no-target";
                    WriteState();
                    Log("[EXIT] auto reason=no-ui-no-target waited=" + ElapsedSeconds(started) + "s killed=0");
                    return 0;
                }

                // 真有残留（进程都已“成年”）⇒ 等 grace 后清理
                Log("[AUTO] mode=" + _mode + " grace=" + _grace + " ui=idle residual=" + left + " pid=" + OwnPid);
                if (_grace > 0) Thread.Sleep(_grace * 1000);

                _phase = "cleaning";
                WriteState();
                int n = Cleanup("residual-on-demand", roots);

                _phase = "exited";
                _lastExitAt = DateTime.Now;
                _lastExitReason = "residual-on-demand";
                WriteState();
                Log("[EXIT] auto reason=residual-on-demand waited=" + ElapsedSeconds(started) + "s killed=" + n);
                return 0;
            }

            // ── 监控阶段：WPS 开着就陪着，关窗满 grace 清理后退出 ──
            _sawUi = true;
            _phase = "monitoring";
            WriteState();
            Log("[AUTO] ui=monitoring waited=" + ElapsedSeconds(started) + "s pid=" + OwnPid);

            DateTime lastAlive = DateTime.Now;
            int tick = 0;
            while (true)
            {
                Thread.Sleep(1000);
                tick++;
                try
                {
                    DateTime now = DateTime.Now;
                    bool still = UiAlive(roots);
                    _uiNow = still;
                    if (still) { lastAlive = now; _sawUi = true; }
                    if (tick % 5 == 0) WriteState();
                    if (!still && (now - lastAlive).TotalSeconds >= _grace) break;
                }
                catch (Exception ex) { Log("[ERROR] auto tick: " + ex.Message); }
            }

            _phase = "cleaning";
            WriteState();
            int killed = Cleanup("ui-closed", roots);

            _phase = "exited";
            _lastExitAt = DateTime.Now;
            _lastExitReason = "ui-closed";
            WriteState();
            Log("[EXIT] auto reason=ui-closed waited=" + ElapsedSeconds(started) + "s killed=" + killed);
            return 0;
        }

        // 启动宽限参数：目标进程「年轻」的定义与总等待上限
        private const int YoungStartSeconds = 20;
        private const int MaxStartupWait = 40;

        /// <summary>500ms 轮询等 UI，直到出现或到 until；返回是否出现过 UI。</summary>
        private static bool WaitForUi(List<string> roots, DateTime until)
        {
            while (true)
            {
                try { if (UiAlive(roots)) return true; }
                catch { }
                if (DateTime.Now >= until) return false;
                int rest = (int)(until - DateTime.Now).TotalMilliseconds;
                Thread.Sleep(rest > 500 ? 500 : (rest > 0 ? rest : 0));
                if (DateTime.Now >= until)
                {
                    try { return UiAlive(roots); }
                    catch { return false; }
                }
            }
        }

        /// <summary>目标进程里最年轻的那个的「年龄」（秒）；没有目标返回 double.MaxValue。</summary>
        private static double YoungestTargetAgeSeconds(List<string> roots, bool keepSync)
        {
            double youngest = double.MaxValue;
            KillSet ks = CollectTargets(roots, keepSync);
            Dictionary<int, int> parents = SnapshotParents();
            HashSet<int> clouds = new HashSet<int>();
            if (keepSync)
            {
                foreach (Item it in ks.Kept)
                    if (NameIn(CloudNames, it.Name)) clouds.Add(it.Pid);
            }
            foreach (Item it in ks.Targets)
            {
                if (keepSync && DescendsFromCloud(it.Pid, parents, clouds)) continue;
                try
                {
                    using (Process p = Process.GetProcessById(it.Pid))
                    {
                        double age = (DateTime.Now - p.StartTime).TotalSeconds;
                        if (age < youngest) youngest = age;
                    }
                }
                catch { /* 拿不到启动时间：不把它当成“年轻”，避免误拖 40s */ }
            }
            return youngest;
        }

        private static string ElapsedSeconds(DateTime started)
        {
            int s = (int)(DateTime.Now - started).TotalSeconds;
            if (s < 0) s = 0;
            return s.ToString();
        }

        private static string NormalizeMode(string modeArg, bool required)
        {
            string m = (modeArg ?? "").Trim().ToLowerInvariant();
            if (m.Length == 0)
            {
                // 未显式传 --mode 时用 guard.json 里记录的模式
                string cfg = ReadConfigText();
                string cm = JsonGet(cfg, "mode").Trim().ToLowerInvariant();
                if (cm == "all" || cm == "keep-sync") return cm;
                if (required) return null;
                return "off";
            }
            if (m == "all" || m == "keep-sync") return m;
            return null;
        }

        /// <summary>
        /// 宽限期钳制：0–120 秒。0 = 「下一 tick 立刻清」（用户要的「关掉就马上清」），
        /// 默认 1 秒 —— 留一秒是为了避开「关窗瞬间还有窗口在销毁」的竞态。
        /// 注意用 -1 当「没传 --grace」的哨兵：0 是合法值，不能拿 &lt;=0 当缺省。
        /// 启动残留分支仍走 Math.Max(_grace,5)，那个 5 秒是刻意的（登录后用户可能正点开 WPS）。
        /// </summary>
        private static int ClampGrace(int graceArg)
        {
            int g = graceArg;
            if (g < 0)
            {
                // 未传 --grace：读 guard.json
                string cfg = ReadConfigText();
                string gv = JsonGet(cfg, "graceSeconds").Trim();
                if (!int.TryParse(gv, out g)) g = 1;
            }
            if (g < 0) g = 0;
            if (g > 120) g = 120;
            return g;
        }

        // ════════════════════════════════════════════════════════════════
        //  --status
        // ════════════════════════════════════════════════════════════════
        private static int DoStatus()
        {
            string cfg = ReadConfigText();
            string mode = JsonGet(cfg, "mode");
            if (mode.Length == 0) mode = "off";
            string grace = JsonGet(cfg, "graceSeconds");
            if (grace.Length == 0) grace = "1";

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== WpsProcessGuard --status ===");
            sb.AppendLine("version        : " + Version);
            sb.AppendLine("pid            : " + OwnPid);
            sb.AppendLine("stateDir       : " + StateDir);
            sb.AppendLine("exe            : " + (SelfExeDir == null ? "?" : Path.Combine(SelfExeDir, "WpsProcessGuard.exe")));
            sb.AppendLine("config         : " + ConfigFile + (File.Exists(ConfigFile) ? "  (存在)" : "  (缺失)"));
            sb.AppendLine("configMode     : " + mode);
            sb.AppendLine("configGrace    : " + grace);
            sb.AppendLine("stateFile      : " + StateFile + (File.Exists(StateFile) ? "  (存在)" : "  (缺失)"));

            string raw = "";
            try { if (File.Exists(StateFile)) raw = File.ReadAllText(StateFile, Encoding.UTF8); }
            catch { }
            sb.AppendLine("daemonPid      : " + (raw.Length == 0 ? "-" : JsonGet(raw, "pid")));
            sb.AppendLine("heartbeat      : " + (raw.Length == 0 ? "-" : JsonGet(raw, "heartbeat")));
            sb.AppendLine("uiAlive        : " + (raw.Length == 0 ? "-" : JsonGet(raw, "uiAlive")));
            sb.AppendLine("lastCleanupAt  : " + (raw.Length == 0 ? "-" : JsonGet(raw, "lastCleanupAt")));
            sb.AppendLine("lastReason     : " + (raw.Length == 0 ? "-" : JsonGet(raw, "lastCleanupReason")));
            sb.AppendLine("lastKilled     : " + (raw.Length == 0 ? "-" : JsonGet(raw, "lastKilled")));
            sb.AppendLine("lastKept       : " + (raw.Length == 0 ? "-" : JsonGet(raw, "lastKept")));
            sb.AppendLine("phase          : " + (raw.Length == 0 ? "-" : JsonGet(raw, "phase")));
            sb.AppendLine("lastExitAt     : " + (raw.Length == 0 ? "-" : JsonGet(raw, "lastExitAt")));
            sb.AppendLine("lastExitReason : " + (raw.Length == 0 ? "-" : JsonGet(raw, "lastExitReason")));
            sb.AppendLine();
            sb.AppendLine("--- guard-state.json ---");
            sb.AppendLine(raw.Length == 0 ? "(缺失)" : raw);
            Write(sb.ToString());
            return 0;
        }

        // ════════════════════════════════════════════════════════════════
        //  --selftest（只读）
        // ════════════════════════════════════════════════════════════════
        private static int DoSelfTest(string rootArg)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== WpsProcessGuard --selftest（只读）===");
            sb.AppendLine("时间       : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("版本       : " + Version);
            sb.AppendLine("exe        : " + Path.Combine(SelfExeDir == null ? "?" : SelfExeDir, "WpsProcessGuard.exe"));
            sb.AppendLine("状态目录   : " + StateDir);
            // 宽限期：有配置就显示生效值（并注明默认值），没配置就显示默认 1 秒。
            // 老配置 graceSeconds=8 的机器会显示 8 —— 重装/GUI 重新「应用」一次即可写成 1。
            string cfgNow = ReadConfigText();
            string gvCfg = JsonGet(cfgNow, "graceSeconds").Trim();
            if (gvCfg.Length > 0)
                sb.AppendLine("宽限期     : " + gvCfg + " 秒（来自 guard.json；默认 1 秒，0 = 立即，--grace 可覆盖，范围 0–120）");
            else
                sb.AppendLine("宽限期     : 1 秒（默认；0 = 关闭 WPS 后立即清理，--grace 可覆盖，范围 0–120）");
            sb.AppendLine();

            List<string> roots = CollectRoots(rootArg);
            sb.AppendLine("[WPS 根] 共 " + roots.Count + " 个");
            foreach (string r in roots) sb.AppendLine("  " + r);
            if (roots.Count == 0) sb.AppendLine("  （未找到任何 WPS 根 —— 本机可能没装 WPS）");
            sb.AppendLine();

            // 可见窗口清单（帮助确认 OpusApp 判定是否可靠）
            sb.AppendLine("[WPS 可见窗口]");
            int winCount = 0;
            Dictionary<int, bool> cache = new Dictionary<int, bool>();
            EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    string cls = ClassOf(h);
                    if (IsBlackClass(cls)) return true;
                    uint rawPid;
                    GetWindowThreadProcessId(h, out rawPid);
                    if (rawPid == 0) return true;
                    if (!IsWpsPid((int)rawPid, roots, cache)) return true;

                    RECT r;
                    int w = 0, hh = 0;
                    if (GetWindowRect(h, out r)) { w = r.Right - r.Left; hh = r.Bottom - r.Top; }
                    winCount++;
                    sb.AppendLine("  pid=" + rawPid + " class=" + cls + " size=" + w + "x" + hh
                        + " title=\"" + TitleOf(h) + "\"");
                }
                catch { }
                return true;
            };
            try { EnumWindows(cb, IntPtr.Zero); }
            catch { }
            GC.KeepAlive(cb);
            if (winCount == 0) sb.AppendLine("  （无）");
            sb.AppendLine();

            bool ui = UiAlive(roots);
            sb.AppendLine("UI 判定    : " + (ui ? "WPS 开着（可见窗口存活）" : "WPS 已关闭（可清理残留）"));
            sb.AppendLine();

            KillSet all = CollectTargets(roots, false);
            KillSet ks = CollectTargets(roots, true);
            sb.AppendLine("[候选进程 · all 模式] 共 " + all.Targets.Count + " 个");
            foreach (Item it in all.Targets) sb.AppendLine("  - " + it.Tag + "   " + it.Path);
            if (all.Targets.Count == 0) sb.AppendLine("  （无）");
            sb.AppendLine();
            sb.AppendLine("[候选进程 · keep-sync 模式] 结束 " + ks.Targets.Count + " 个，保留 " + ks.Kept.Count + " 个");
            foreach (Item it in ks.Kept) sb.AppendLine("  = 保留 " + it.Tag + "   " + it.Path);
            sb.AppendLine();

            sb.AppendLine("[配置与状态]");
            string cfg = ReadConfigText();
            sb.AppendLine("  guard.json        : " + (File.Exists(ConfigFile) ? "存在  mode=" + JsonGet(cfg, "mode") : "缺失"));
            sb.AppendLine("  guard-state.json  : " + (File.Exists(StateFile) ? "存在" : "缺失"));
            sb.AppendLine("  guard.log         : " + (File.Exists(LogFile) ? new FileInfo(LogFile).Length + " 字节" : "缺失"));
            sb.AppendLine("  其它守护进程      : " + CountGuardProcesses() + " 个");
            sb.AppendLine();

            sb.AppendLine("[结论]");
            sb.AppendLine("  只读自检完成，未结束任何进程、未改动任何配置。");
            sb.AppendLine("  keep-sync 会保留：" + string.Join(" / ", CloudNames));

            Write(sb.ToString());
            return 0;
        }

        private static int CountGuardProcesses()
        {
            int n = 0;
            try
            {
                Process[] ps = Process.GetProcessesByName("WpsProcessGuard");
                foreach (Process p in ps)
                {
                    bool mine;
                    try { mine = p.Id == OwnPid; } catch { mine = false; }
                    if (!mine) n++;
                    try { p.Dispose(); } catch { }
                }
            }
            catch { }
            return n;
        }
    }
}
