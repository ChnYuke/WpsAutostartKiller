// ============================================================================
//  ProcessGuard.cs  —  主程序内的「进程清理」管理器
//
//  职责（契约 §4）：
//    · EnsureGuardExe  把 dist\WpsProcessGuard.exe 复制到状态目录，或在现场用 csc 编译
//    · Install         写 guard.json + 注册计划任务 + 立刻拉起守护
//    · Uninstall       结束守护、删任务、删 guard.json（保留 guard.log 审计）
//    · Once            转调 WpsProcessGuard.exe --once，返回结束进程数
//    · Read / Status   汇总任务、进程、心跳、上次清理
//    · Snapshot        备份时写进 manifest.processGuard 的一行
//
//  三条硬规则：
//    1) 本功能不改 WPS 任何文件与注册表，所以「恢复原状」== 卸载守护。
//       任何在这里动手改 WPS 的代码都是错的。
//    2) 结束守护进程时必须先核对镜像路径在 BinDir 下 —— 只按进程名杀会误伤
//       用户自己从 dist 目录直接跑起来的那一个。
//    3) 任务名与状态目录必须与 PowerShell 脚本、GUI、CLI 完全一致，
//       否则「同一套 exe + 同一套任务名」就断了，脚本与 GUI 会各装一套。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WpsAutostartKiller
{
    // BEGIN-Detach-Launcher
    /// <summary>
    /// 完全脱离调用方的进程启动器。
    ///
    /// 血泪教训（QA 实测，2026-11-29）：安装守护原本用
    ///   UseShellExecute=false + CreateNoWindow=true + Process.Start
    /// 启动。这样起的子进程会【继承调用方的标准句柄】——脚本里
    ///   $out = & WpsAutostartKiller.exe --guard-install all
    /// 捕获 stdout 时，PowerShell 要等管道 EOF，而管道另一头就握在常驻守护手里，
    /// 于是一条本该 1 秒返回的 install 实测挂了 140.86 / 161.4 秒，
    /// 直到那个守护被杀掉才返回。
    ///
    /// 修法：UseShellExecute=true（走 ShellExecuteEx，句柄不继承）+ WindowStyle=Hidden。
    /// 守护是 winexe，本来就没有窗口；这里只是确保它不弹任何东西。
    ///
    /// 需要等子进程结果的地方（--guard-once）不要用这个，那条路要同步捕获输出。
    /// </summary>
    internal static class Detach
    {
        public static void Start(string exe, string args, string workDir)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = true;                       // 关键：不继承 stdout/stderr
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            if (!string.IsNullOrEmpty(workDir)) psi.WorkingDirectory = workDir;
            Process p = Process.Start(psi);
            if (p != null) { try { p.Dispose(); } catch { } }
        }
    }
    // END-Detach-Launcher

    internal static class ProcessGuard
    {
        public const string ModeAll = "all";
        public const string ModeKeepSync = "keep-sync";
        public const string ModeOff = "off";
        public const string TriggerOnDemand = "ondemand";
        public const string TriggerResident = "resident";

        private const string GuardExeName = "WpsProcessGuard.exe";

        // ── 路径 ──
        public static string TaskName
        {
            get { return "WpsProcessGuard_" + Environment.UserName; }
        }

        public static string StateDir
        {
            get { return Path.Combine(Paths.LocalAppData, @"Kingsoft\WpsAutostartKiller"); }
        }

        public static string BinDir { get { return Path.Combine(StateDir, "bin"); } }
        public static string GuardExePath { get { return Path.Combine(BinDir, GuardExeName); } }
        public static string ConfigPath { get { return Path.Combine(StateDir, "guard.json"); } }
        public static string StatePath { get { return Path.Combine(StateDir, "guard-state.json"); } }
        public static string GuardLogPath { get { return Path.Combine(StateDir, "guard.log"); } }
        public static string TaskXmlPath { get { return Path.Combine(StateDir, "guard-task.xml"); } }
        public static string BuildLogPath { get { return Path.Combine(StateDir, "guard-build.log"); } }

        // ── 状态 ──
        public sealed class Status
        {
            public string Mode = ModeOff;
            public bool TaskExists;
            public int DaemonCount;
            public bool DaemonAlive;
            public string LastCleanupAt = "";
            public string LastKilled = "";
            public string LastKept = "";
            public string GuardExeText = "缺失";
            public string RawState = "";
            public string Heartbeat = "";
            public string Trigger = TriggerOnDemand;   // ondemand / resident
            public string Phase = "";                  // monitoring / cleaning / exited
            public string LastExitAt = "";
            public string LastExitReason = "";
        }

        // ════════════════════════════════════════════════════════════════
        //  读取状态
        // ════════════════════════════════════════════════════════════════
        public static Status Read()
        {
            Status s = new Status();

            string cfg = "";
            try { if (File.Exists(ConfigPath)) cfg = File.ReadAllText(ConfigPath, Encoding.UTF8); }
            catch { }
            string mode = JsonGet(cfg, "mode");
            s.Mode = string.IsNullOrEmpty(mode) ? ModeOff : mode;
            // 旧配置没有 trigger → 视为按需（v2.0.1 的默认行为）
            string trig = JsonGet(cfg, "trigger");
            s.Trigger = string.IsNullOrEmpty(trig) ? TriggerOnDemand : trig;

            s.TaskExists = TaskExists(TaskName);
            s.DaemonCount = CountDaemons();
            s.GuardExeText = File.Exists(GuardExePath) ? "存在" : "缺失";

            try
            {
                if (File.Exists(StatePath)) s.RawState = File.ReadAllText(StatePath, Encoding.UTF8);
            }
            catch { }

            if (s.RawState.Length > 0)
            {
                s.Heartbeat = JsonGet(s.RawState, "heartbeat");
                s.LastCleanupAt = JsonGet(s.RawState, "lastCleanupAt");
                s.LastKilled = JsonGet(s.RawState, "lastKilled");
                s.LastKept = JsonGet(s.RawState, "lastKept");
                s.DaemonAlive = HeartbeatFresh(s.Heartbeat, 90);
                s.Phase = JsonGet(s.RawState, "phase");
                s.LastExitAt = JsonGet(s.RawState, "lastExitAt");
                s.LastExitReason = JsonGet(s.RawState, "lastExitReason");
            }
            return s;
        }

        public static bool IsInstalled()
        {
            Status s = Read();
            return s.TaskExists || s.DaemonCount > 0
                || !string.Equals(s.Mode, ModeOff, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HeartbeatFresh(string text, int withinSeconds)
        {
            if (string.IsNullOrEmpty(text)) return false;
            DateTime t;
            if (!DateTime.TryParse(text, out t)) return false;
            double age = (DateTime.Now - t).TotalSeconds;
            return age >= -5 && age <= withinSeconds;
        }

        public static bool TaskExists(string name)
        {
            string o, e;
            int rc = Shell.Run("schtasks.exe", "/query /tn " + Q(name), 15000, out o, out e);
            return rc == 0;
        }

        public static int CountDaemons()
        {
            int n = 0;
            try
            {
                Process[] ps = Process.GetProcessesByName("WpsProcessGuard");
                foreach (Process p in ps)
                {
                    bool ours = true;
                    try
                    {
                        string path = null;
                        try { path = p.MainModule.FileName; }
                        catch { path = null; }
                        // 路径可读就核对，必须在 BinDir 下；不可读时按名字算（老系统上取镜像路径会失败）
                        if (!string.IsNullOrEmpty(path))
                        {
                            string bin = BinDir.TrimEnd('\\') + "\\";
                            ours = path.StartsWith(bin, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(path, GuardExePath, StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    catch { }
                    if (ours) n++;
                    try { p.Dispose(); } catch { }
                }
            }
            catch { }
            return n;
        }

        // ════════════════════════════════════════════════════════════════
        //  EnsureGuardExe
        // ════════════════════════════════════════════════════════════════
        public static bool EnsureGuardExe(Action<string> log)
        {
            try { Directory.CreateDirectory(BinDir); }
            catch (Exception ex)
            {
                log("✘ 无法创建状态目录：" + BinDir + "（" + ex.Message + "）");
                return false;
            }

            // ① 与主程序同目录的 dist 产物：直接复制
            //    注意：守护自己运行时 Windows 会锁住它的镜像 —— 先 File.Delete/Copy 必然 Access denied。
            //    这里的职责是「尽力而为 + 重试 3 次」；真正的顺序保证在 Install：它先 KillDaemons 再调本方法。
            string shipped = Path.Combine(Paths.ExeDir, GuardExeName);
            if (File.Exists(shipped))
            {
                long want = 0;
                try { want = new FileInfo(shipped).Length; } catch { }

                bool alreadySame = false;
                if (File.Exists(GuardExePath))
                {
                    // 先比大小（便宜），大小一致再比 SHA256 —— 只比大小会漏掉「同尺寸的新版本」。
                    try
                    {
                        if (want > 0 && new FileInfo(GuardExePath).Length == want)
                            alreadySame = string.Equals(WpsProbe.Sha256(GuardExePath), WpsProbe.Sha256(shipped),
                                StringComparison.OrdinalIgnoreCase);
                    }
                    catch { alreadySame = false; }
                }
                if (alreadySame)
                {
                    log("✔ 守护程序已就位：" + GuardExePath + "（与 " + shipped + " 一致，无需复制）");
                    return true;
                }

                string lastErr = "";
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        if (File.Exists(GuardExePath)) File.Delete(GuardExePath);
                        File.Copy(shipped, GuardExePath, true);
                        log("✔ 守护程序已就位：" + GuardExePath + "（复制自 " + shipped
                            + (attempt > 1 ? "，第 " + attempt + " 次尝试成功" : "") + "）");
                        return true;
                    }
                    catch (Exception ex)
                    {
                        lastErr = ex.Message;
                        if (attempt < 3)
                        {
                            log("  第 " + attempt + " 次复制失败：" + Short2(ex.Message) + "，300ms 后重试");
                            Thread.Sleep(300);
                        }
                    }
                }

                log("✘ 复制守护程序失败（已重试 3 次）：" + Short2(lastErr));
                if (File.Exists(GuardExePath))
                {
                    log("  目标文件仍被运行中的守护进程占用。请按顺序处理：");
                    log("   1) 先卸载旧守护：WpsAutostartKiller.exe --guard-uninstall");
                    log("   2) 再重新安装：  WpsAutostartKiller.exe --guard-install " + ModeAll + "|" + ModeKeepSync);
                    log("  也可手动结束 WpsProcessGuard.exe 后重试。");
                    return false;
                }
                log("  改为现场编译。");
            }

            // ② 仓库布局：exe 在 dist\，源码在 ..\src\
            string repoCs = Path.GetFullPath(Path.Combine(Paths.ExeDir, @"..\src\WpsProcessGuard.cs"));
            if (File.Exists(repoCs))
            {
                if (CompileGuard(repoCs, log)) return true;
            }

            // ③ 发布布局：exe 旁 assets\WpsProcessGuard.cs
            string assetsCs = Path.Combine(Paths.ExeDir, @"assets\WpsProcessGuard.cs");
            if (File.Exists(assetsCs))
            {
                if (CompileGuard(assetsCs, log)) return true;
            }

            log("✘ 找不到 WpsProcessGuard.exe，也没有可编译的 WpsProcessGuard.cs。");
            log("  · 请确认 dist\\WpsProcessGuard.exe 与 WpsAutostartKiller.exe 在同一目录；");
            log("  · 或回到仓库执行 src\\build.cmd 重新编译两个 exe。");
            return false;
        }

        private static bool CompileGuard(string csFile, Action<string> log)
        {
            string csc = Guard.FindCsc();
            if (csc == null)
            {
                log("✘ 未找到 csc.exe，无法现场编译 WpsProcessGuard.cs");
                return false;
            }
            try
            {
                if (File.Exists(GuardExePath)) File.Delete(GuardExePath);
            }
            catch { }

            string args = "/nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 "
                        + "/r:System.dll /r:System.Core.dll "
                        + "/out:\"" + GuardExePath + "\" \"" + csFile + "\"";

            string o, e;
            Shell.Run(csc, args, 120000, out o, out e);
            try { File.WriteAllText(BuildLogPath, "csc " + args + Environment.NewLine + (o ?? "") + (e ?? ""), Encoding.UTF8); }
            catch { }

            if (File.Exists(GuardExePath))
            {
                log("✔ 守护程序已现场编译：" + GuardExePath + "（源 " + csFile + "）");
                return true;
            }
            log("✘ 现场编译失败：" + ((o ?? "") + (e ?? "")).Trim());
            log("  编译日志：" + BuildLogPath);
            return false;
        }

        // ════════════════════════════════════════════════════════════════
        //  Install
        // ════════════════════════════════════════════════════════════════
        public static bool Install(string mode, int graceSeconds, Action<string> log)
        {
            return Install(mode, graceSeconds, TriggerOnDemand, log);
        }

        /// <summary>v2.0.1：trigger = ondemand（按需，默认）| resident（旧常驻行为）。</summary>
        public static bool Install(string mode, int graceSeconds, string trigger, Action<string> log)
        {
            log("=== 安装进程清理守护 ===");
            string m = NormalizeMode(mode);
            if (m == ModeOff)
            {
                log("模式 " + (mode ?? "") + " 不是 all / keep-sync —— 按「不启用」处理，转为卸载守护。");
                return Uninstall(log);
            }
            bool onDemand = !string.Equals(NormalizeTrigger(trigger), TriggerResident, StringComparison.OrdinalIgnoreCase);
            string trig = onDemand ? TriggerOnDemand : TriggerResident;

            // ★ 升级路径（P1 事故）：必须先结束旧守护，再复制新 exe。
            //   顺序反了的话，运行中的旧 exe 被 Windows 锁定 → 复制 Access denied →
            //   用户看到「安装失败」但旧配置（grace=8）还在跑，以为升上去了其实没有。
            int stopped = KillDaemons();
            if (stopped > 0)
            {
                log("✔ 已结束旧守护进程 " + stopped + " 个（升级前先释放镜像锁）");
                Thread.Sleep(300);   // 等镜像段彻底释放，避免随后的 Delete/Copy 仍报 Access denied
            }

            if (!EnsureGuardExe(log)) return false;

            int grace = graceSeconds;
            if (grace < 0) grace = 0;
            if (grace > 120) grace = 120;

            // guard.json
            try
            {
                Json j = new Json();
                j.Open();
                j.Str("mode", m);
                j.Str("graceSeconds", grace.ToString());
                j.Str("trigger", trig);
                j.Str("taskName", TaskName);
                j.Str("installedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                j.Str("guardExe", GuardExePath);
                j.Str("version", Program.Version);
                j.Close();
                Directory.CreateDirectory(StateDir);
                File.WriteAllText(ConfigPath, j.ToString(), Encoding.UTF8);
                log("✔ 已写配置：" + ConfigPath + "（mode=" + m + "，grace=" + grace + "s，trigger=" + trig + "）");
            }
            catch (Exception ex)
            {
                log("✘ 写 guard.json 失败：" + ex.Message);
                return false;
            }

            // 计划任务：先 XML，再回退 onlogon
            bool taskOk = false;
            try
            {
                string xml = BuildTaskXml(m, grace, trig);
                File.WriteAllText(TaskXmlPath, xml, Encoding.Unicode);   // UTF-16，schtasks /xml 需要
                string o, e;
                int rc = Shell.Run("schtasks.exe", "/create /tn " + Q(TaskName) + " /xml " + Q(TaskXmlPath) + " /f", 30000, out o, out e);
                taskOk = rc == 0 && TaskExists(TaskName);
                if (taskOk)
                {
                    if (onDemand)
                        log("✔ 已注册计划任务（XML）：" + TaskName + "  登录延迟 15s + 每 1 分钟唤醒 --auto + 异常重试 3 次");
                    else
                        log("✔ 已注册计划任务（XML）：" + TaskName + "  登录延迟 15s + 每 1 分钟唤醒 --daemon（常驻）+ 异常重试 3 次");
                }
                else log("  计划任务 XML 注册未成功：" + Trim1((o ?? "") + (e ?? "")));
            }
            catch (Exception ex)
            {
                log("  计划任务 XML 路径异常：" + ex.Message);
            }

            if (!taskOk)
            {
                // 不再回退 schtasks /create /tr … /sc onlogon：
                // 非提权下它建的是「任意用户」登录触发器，必然 Access is denied，
                // 只会让用户以为是权限问题而不是「XML 方式才是正解」，属于错误归因。
                log("✘ 计划任务注册失败（XML 方式）。已按设计不再回退 /sc onlogon：");
                log("   · /sc onlogon 在非提权下生成的是「任意用户」登录触发器，必然 Access is denied；");
                log("   · 正确的注册方式是 XML，且 <LogonTrigger> 里必须带 <UserId>" + Acl.DomainUser + "</UserId>。");
                log("   处理建议：");
                log("     ① 用管理员身份重跑 --guard-install（任务名 " + TaskName + "）；");
                log("     ② 或手工检查 " + TaskXmlPath + " 后执行：schtasks /create /tn \"" + TaskName + "\" /xml \"" + TaskXmlPath + "\" /f；");
                log("     ③ 只想临时用一次：\"" + GuardExePath + "\" --daemon --mode=" + m + " --grace=" + grace);
                log("   为免留下半安装状态，已回滚 guard.json / guard-state.json。");
                try { if (File.Exists(ConfigPath)) File.Delete(ConfigPath); } catch { }
                try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
                return false;
            }

            // 立刻拉起守护（不等下次登录）
            // ★ 必须用 Detach.Start：普通 Process.Start 会让守护继承本进程的 stdout/stderr，
            //   调用方（PowerShell / CI / 便携脚本）等管道 EOF 就会一直挂到守护退出。
            string runArgs = onDemand
                ? ("--auto --mode=" + m + " --grace=" + grace)
                : ("--daemon --mode=" + m + " --grace=" + grace);
            try
            {
                Detach.Start(GuardExePath, runArgs, BinDir);
                log("✔ 已启动守护进程：" + runArgs + "（已脱离调用方标准句柄）");
            }
            catch (Exception ex)
            {
                log("✘ 启动守护进程失败：" + ex.Message);
                return false;
            }

            if (onDemand)
            {
                // 按需模式：WPS 没开时 --auto 会在毫秒级自行退出，
                // 所以「有没有常驻进程」不能当成功判据 —— 任务已注册 + 配置已写就是成功。
                Thread.Sleep(800);
                int live = CountDaemons();
                log(live > 0
                    ? "✔ 按需守护正在监控（WPS 已开着）：" + live + " 个实例"
                    : "✔ 按需守护已就绪（WPS 未运行时不会常驻，点图标/每分钟轮询时拉起）");
                log("完成：WPS 关闭后 " + (grace <= 0 ? "立即" : (grace + " 秒内")) + "清理残留（" + ModeText(m) + "）。恢复原状请点『卸载守护』。");
                return true;
            }

            Thread.Sleep(800);
            int n = CountDaemons();
            if (n > 0)
            {
                log("✔ 守护进程在运行：" + n + " 个");
                log("完成：" + (grace <= 0 ? "WPS 关闭后立即清理残留" : ("WPS 关闭后 " + grace + " 秒内清理残留"))
                    + "（" + ModeText(m) + "）。恢复原状请点『卸载守护』。");
                return true;
            }
            log("！守护进程未在 800ms 内出现，但计划任务已注册 —— 下次登录会自动起来。");
            return false;
        }

        // ════════════════════════════════════════════════════════════════
        //  Uninstall
        // ════════════════════════════════════════════════════════════════
        public static bool Uninstall(Action<string> log)
        {
            log("=== 卸载进程清理守护（= 恢复原状）===");
            log("说明：本功能从不改动 WPS 的文件与注册表，所以「恢复原状」就是卸掉守护与计划任务。");

            int killed = KillDaemons();
            log(killed > 0 ? "✔ 已结束守护进程 " + killed + " 个" : "  没有正在运行的守护进程");

            string o, e;
            Shell.Run("schtasks.exe", "/end /tn " + Q(TaskName), 15000, out o, out e);   // 忽略失败
            Shell.Run("schtasks.exe", "/delete /tn " + Q(TaskName) + " /f", 20000, out o, out e);

            bool taskGone = !TaskExists(TaskName);
            log(taskGone ? "✔ 计划任务已删除：" + TaskName : "✘ 计划任务仍存在：" + TaskName + "（可能需要管理员）");

            try
            {
                if (File.Exists(ConfigPath)) { File.Delete(ConfigPath); log("✔ 已删除 " + ConfigPath); }
            }
            catch (Exception ex) { log("✘ 删除 guard.json 失败：" + ex.Message); }

            try
            {
                if (File.Exists(StatePath)) { File.Delete(StatePath); log("✔ 已删除 guard-state.json"); }
            }
            catch { }

            log("  保留 guard.log（审计）与 bin\\WpsProcessGuard.exe（下次安装免复制）");

            int left = CountDaemons();
            if (taskGone && left == 0)
            {
                log("完成：守护与任务都已清除，WPS 行为回到未安装本功能之前。");
                return true;
            }
            log("！卸载未完全成功：任务" + (taskGone ? "已删" : "仍在") + "，守护进程 " + left + " 个。");
            return false;
        }

        private static int KillDaemons()
        {
            int n = 0;
            try
            {
                Process[] ps = Process.GetProcessesByName("WpsProcessGuard");
                foreach (Process p in ps)
                {
                    bool ours = false;
                    try
                    {
                        string path = null;
                        try { path = p.MainModule.FileName; }
                        catch { path = null; }
                        if (!string.IsNullOrEmpty(path))
                        {
                            string bin = BinDir.TrimEnd('\\') + "\\";
                            ours = path.StartsWith(bin, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(path, GuardExePath, StringComparison.OrdinalIgnoreCase);
                        }
                        else
                        {
                            // 镜像路径读不到（跨会话/受限令牌）：按名字认领。
                            // 宁可多结束一个「用户自己从 dist 直接跑的」守护，也不能让升级卡死在
                            // Access denied 上 —— 那个进程本来也是一次性的调试实例。
                            ours = true;
                        }
                    }
                    catch { }

                    if (!ours) { try { p.Dispose(); } catch { } continue; }
                    try
                    {
                        p.Kill();
                        try { p.WaitForExit(3000); } catch { }
                        n++;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return n;
        }

        // ════════════════════════════════════════════════════════════════
        //  Once
        // ════════════════════════════════════════════════════════════════
        public static int Once(string mode, int graceSeconds, Action<string> log)
        {
            LastOnceFailed = 0;
            string m = NormalizeMode(mode);
            if (m == ModeOff)
            {
                log("✘ --once 需要 all 或 keep-sync 模式，收到：" + (mode ?? "（空）"));
                return -1;
            }
            // --once 不结束守护、也不做升级：只有「复制/编译彻底没戏且本地也没有 exe」才算失败。
            // 目标被运行中的守护锁住时，直接用它现有那份跑一次性清理即可。
            if (!EnsureGuardExe(log) && !File.Exists(GuardExePath))
            {
                log("✘ 本地没有可用的 WpsProcessGuard.exe，无法立即清理。");
                return -1;
            }

            int grace = graceSeconds;
            if (grace < 0) grace = 0;
            if (grace > 120) grace = 120;

            string stdout, stderr;
            int rc = RunExe(GuardExePath, "--once --mode=" + m + " --grace=" + grace, 120000, out stdout, out stderr);

            if (!string.IsNullOrEmpty(stdout))
            {
                string[] lines = stdout.Replace("\r", "").Split('\n');
                foreach (string line in lines)
                {
                    string s = line.TrimEnd();
                    if (s.Length > 0) log(s);
                }
            }
            if (!string.IsNullOrEmpty(stderr))
                log("守护 stderr：" + stderr.Trim());

            int n = ParseKilled(stdout);
            if (n < 0)
            {
                // 标准输出被吞掉时退回读 guard.log（winexe + 控制台附加的老问题）
                string tail = JoinTail(8);
                if (tail.Length > 0)
                {
                    log("--- guard.log 末尾 ---");
                    log(tail);
                }
                n = ParseKilled(tail);
            }
            if (n < 0) n = 0;
            if (rc != 0 && n == 0)
            {
                log("✘ 立即清理未成功（退出码 " + rc + "）");
                LastOnceFailed = 0;
                return -1;
            }
            LastOnceFailed = ParseFailed(stdout, rc);
            return n;
        }

        /// <summary>--once 里没能结束的进程数（供 CLI 决定退出码；0 表示全部成功）。</summary>
        public static int LastOnceFailed { get; private set; }

        private static int ParseFailed(string text, int rc)
        {
            if (!string.IsNullOrEmpty(text))
            {
                int n = 0;
                Match m = Regex.Match(text, "失败\\s*:\\s*([^\\r\\n]*)");
                if (m.Success)
                {
                    string v = m.Groups[1].Value.Trim();
                    if (v.Length > 0 && v.IndexOf("（无", StringComparison.Ordinal) != 0)
                    {
                        foreach (string p in v.Split(';')) if (p.Trim().Length > 0) n++;
                    }
                }
                // 多轮清理后仍有残留也算没清干净
                Match left = Regex.Match(text, "清理后残留\\s*:\\s*(\\d+)");
                if (left.Success)
                {
                    int lv;
                    if (int.TryParse(left.Groups[1].Value, out lv))
                    {
                        if (lv > n) n = lv;
                        if (lv > 0 && n == 0) n = 1;
                    }
                }
                if (n > 0) return n;
            }
            return rc != 0 ? 1 : 0;
        }

        private static int ParseKilled(string text)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            // v2.0.1：--once 变成多轮清理，[CLEAN] 行是逐轮的，
            // 汇总请取「已结束   : N 个」那一行；拿不到再退回首轮的 killed=。
            Match m = Regex.Match(text, "已结束\\s*:\\s*(\\d+)\\s*个");
            if (m.Success)
            {
                int v;
                if (int.TryParse(m.Groups[1].Value, out v)) return v;
            }
            m = Regex.Match(text, "killed=(\\d+)");
            if (m.Success)
            {
                int v;
                if (int.TryParse(m.Groups[1].Value, out v)) return v;
            }
            return -1;
        }

        public static string[] Tail(int lines)
        {
            if (lines <= 0) lines = 20;
            try
            {
                if (!File.Exists(GuardLogPath)) return new string[0];
                string[] all = File.ReadAllLines(GuardLogPath, Encoding.UTF8);
                int start = all.Length - lines;
                if (start < 0) start = 0;
                List<string> r = new List<string>();
                for (int i = start; i < all.Length; i++) r.Add(all[i]);
                return r.ToArray();
            }
            catch { return new string[0]; }
        }

        private static string JoinTail(int lines)
        {
            string[] t = Tail(lines);
            if (t.Length == 0) return "";
            StringBuilder sb = new StringBuilder();
            foreach (string s in t) sb.AppendLine(s);
            return sb.ToString();
        }

        // ════════════════════════════════════════════════════════════════
        //  备份快照（manifest.processGuard 的一行）
        // ════════════════════════════════════════════════════════════════
        public static Dictionary<string, string> Snapshot()
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Status s = Read();

            string cfg = "";
            try { if (File.Exists(ConfigPath)) cfg = File.ReadAllText(ConfigPath, Encoding.UTF8); }
            catch { }
            string grace = JsonGet(cfg, "graceSeconds");
            if (string.IsNullOrEmpty(grace)) grace = "1";

            bool installed = s.TaskExists || s.DaemonCount > 0
                || !string.Equals(s.Mode, ModeOff, StringComparison.OrdinalIgnoreCase);

            d["modeAtBackup"] = string.IsNullOrEmpty(s.Mode) ? ModeOff : s.Mode;
            d["installedAtBackup"] = installed ? "true" : "false";
            d["taskName"] = TaskName;
            d["taskExistedBefore"] = s.TaskExists ? "true" : "false";
            d["guardExePath"] = GuardExePath;
            d["configPath"] = ConfigPath;
            d["graceSeconds"] = grace;
            d["trigger"] = string.IsNullOrEmpty(s.Trigger) ? TriggerOnDemand : s.Trigger;
            d["version"] = Program.Version;
            return d;
        }

        // ════════════════════════════════════════════════════════════════
        //  辅助
        // ════════════════════════════════════════════════════════════════
        public static string NormalizeMode(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            if (m == ModeAll) return ModeAll;
            if (m == ModeKeepSync) return ModeKeepSync;
            if (m == ModeOff) return ModeOff;
            return ModeOff;
        }

        /// <summary>ondemand | resident；其它值一律按 ondemand（v2.0.1 默认，也是旧配置的语义）。</summary>
        public static string NormalizeTrigger(string trigger)
        {
            string t = (trigger ?? "").Trim().ToLowerInvariant();
            if (t == TriggerResident) return TriggerResident;
            return TriggerOnDemand;
        }

        public static string TriggerText(string trigger)
        {
            return string.Equals(NormalizeTrigger(trigger), TriggerResident, StringComparison.OrdinalIgnoreCase)
                ? "常驻（旧行为）" : "按需（WPS 启动时拉起）";
        }

        public static string ModeText(string mode)
        {
            string m = NormalizeMode(mode);
            if (m == ModeAll) return "全清";
            if (m == ModeKeepSync) return "保留同步与云盘";
            return "未启用";
        }

        private static string BuildTaskXml(string mode, int grace, string trigger)
        {
            bool onDemand = !string.Equals(NormalizeTrigger(trigger), TriggerResident, StringComparison.OrdinalIgnoreCase);
            string user = Acl.DomainUser;
            string desc = "WPS Autostart Killer v" + Program.Version + " — WPS 残留进程清理守护（" + ModeText(mode)
                        + "，" + (onDemand ? "按需" : "常驻") + "）";
            // 每分钟唤醒：Task Scheduler 的重复间隔最小 1 分钟（PT15S 会被拒），
            // 所以「点图标立即拉起」靠守卫壳启动钩子，这里只做兜底轮询。
            string start = DateTime.Now.ToString("yyyy-MM-dd") + "T"
                         + DateTime.Now.ToString("HH:mm") + ":00";
            string action = onDemand
                ? ("--auto --mode=" + mode + " --grace=" + grace)
                : ("--daemon --mode=" + mode + " --grace=" + grace);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <RegistrationInfo>");
            sb.AppendLine("    <Author>WpsAutostartKiller</Author>");
            sb.AppendLine("    <Description>" + XmlEsc(desc) + "</Description>");
            sb.AppendLine("  </RegistrationInfo>");
            sb.AppendLine("  <Triggers>");
            sb.AppendLine("    <LogonTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("      <UserId>" + XmlEsc(user) + "</UserId>");
            sb.AppendLine("      <Delay>PT15S</Delay>");
            sb.AppendLine("    </LogonTrigger>");
            sb.AppendLine("    <TimeTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("      <StartBoundary>" + start + "</StartBoundary>");
            sb.AppendLine("      <Repetition>");
            sb.AppendLine("        <Interval>PT1M</Interval>");
            sb.AppendLine("        <Duration>P3650D</Duration>");
            sb.AppendLine("        <StopAtDurationEnd>false</StopAtDurationEnd>");
            sb.AppendLine("      </Repetition>");
            sb.AppendLine("    </TimeTrigger>");
            sb.AppendLine("  </Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            sb.AppendLine("      <UserId>" + XmlEsc(user) + "</UserId>");
            sb.AppendLine("      <LogonType>InteractiveToken</LogonType>");
            sb.AppendLine("      <RunLevel>LeastPrivilege</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
            sb.AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>");
            sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            sb.AppendLine("    <IdleSettings>");
            sb.AppendLine("      <StopOnIdleEnd>false</StopOnIdleEnd>");
            sb.AppendLine("      <RestartOnIdle>false</RestartOnIdle>");
            sb.AppendLine("    </IdleSettings>");
            sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("    <Hidden>false</Hidden>");
            sb.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            sb.AppendLine("    <WakeToRun>false</WakeToRun>");
            sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            sb.AppendLine("    <Priority>7</Priority>");
            sb.AppendLine("    <RestartOnFailure>");
            sb.AppendLine("      <Interval>PT1M</Interval>");
            sb.AppendLine("      <Count>3</Count>");
            sb.AppendLine("    </RestartOnFailure>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec>");
            sb.AppendLine("      <Command>" + XmlEsc(GuardExePath) + "</Command>");
            sb.AppendLine("      <Arguments>" + XmlEsc(action) + "</Arguments>");
            sb.AppendLine("    </Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            return sb.ToString();
        }

        private static string XmlEsc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        private static string Q(string s) { return "\"" + (s ?? "") + "\""; }

        private static string Trim1(string s)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 200 ? s.Substring(0, 200) + "…" : s;
        }

        private static string Short2(string s)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 160 ? s.Substring(0, 160) + "…" : s;
        }

        /// <summary>极简 JSON 取值：只认 "key": "value" / "key": 123 两种。</summary>
        public static string JsonGet(string json, string key)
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

        /// <summary>带 UTF-8 解码的进程调用（守护输出是 UTF-8，不能走 Shell.Run 的默认编码）。</summary>
        private static int RunExe(string file, string args, int timeoutMs, out string stdout, out string stderr)
        {
            stdout = "";
            stderr = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.WorkingDirectory = Path.GetDirectoryName(file);
                try { psi.StandardOutputEncoding = new UTF8Encoding(false); } catch { }
                try { psi.StandardErrorEncoding = new UTF8Encoding(false); } catch { }

                using (Process p = Process.Start(psi))
                {
                    if (p == null) { stderr = "启动失败"; return -1; }
                    string errBuf = "";
                    Thread t = new Thread(delegate()
                    {
                        try { errBuf = p.StandardError.ReadToEnd(); }
                        catch { }
                    });
                    t.IsBackground = true;
                    t.Start();

                    try { stdout = p.StandardOutput.ReadToEnd(); }
                    catch { }

                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        stderr = "超时";
                        return -1;
                    }
                    t.Join(3000);
                    stderr = errBuf;
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch (Exception ex)
            {
                stderr = ex.Message;
                return -1;
            }
        }
    }
}
