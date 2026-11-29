// ============================================================================
//  UiExtras.cs  —  两个附加对话框（C# 5 + WinForms）
//    · ProcessGuardForm  进程清理设置（契约 §7.2）
//    · BackupForm        备份列表与「从此备份恢复」（契约 §7.3）
//
//  与主窗口的约定：
//    · 两个窗体都只通过 Action<string> log 回调把过程写到主窗口日志区，
//      自己不落盘、不弹进度条 —— 主窗口已经统一了日志格式。
//    · 成功后置 DialogResult.OK，主窗口据此刷新状态网格。
//    · 所有耗时动作都在 UI 线程里同步跑（单次安装/恢复都是秒级），
//      期间切 WaitCursor 并禁用按钮，避免重复点击。**
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace WpsAutostartKiller
{
    // ════════════════════════════════════════════════════════════════
    //  进程清理设置
    // ════════════════════════════════════════════════════════════════
    internal sealed class ProcessGuardForm : Form
    {
        private readonly Action<string> _log;

        private Label _lblTask, _lblProc, _lblBeat, _lblLast, _lblExe, _lblNote;
        private RadioButton _rbOff, _rbAll, _rbKeep;
        private NumericUpDown _numGrace;
        private Button _btnApply, _btnOnce, _btnUninstall, _btnLog, _btnClose;

        public ProcessGuardForm(Action<string> log)
        {
            _log = log;
            InitializeUi();
            Load += delegate { Reload(); };
        }

        private void InitializeUi()
        {
            Text = "进程清理（WPS 残留进程守护）";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(640, 560);
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = Color.FromArgb(246, 247, 249);

            // ── 状态（只读）──
            GroupBox st = new GroupBox();
            st.Text = "当前状态";
            st.Location = new Point(12, 10);
            st.Size = new Size(616, 176);
            Controls.Add(st);

            _lblTask = MakeLabel(14, 26, 580);
            _lblProc = MakeLabel(14, 52, 580);
            _lblBeat = MakeLabel(14, 78, 580);
            _lblLast = MakeLabel(14, 104, 580);
            _lblExe = MakeLabel(14, 130, 580);
            st.Controls.Add(_lblTask);
            st.Controls.Add(_lblProc);
            st.Controls.Add(_lblBeat);
            st.Controls.Add(_lblLast);
            st.Controls.Add(_lblExe);

            // ── 模式 ──
            GroupBox md = new GroupBox();
            md.Text = "清理模式";
            md.Location = new Point(12, 194);
            md.Size = new Size(616, 164);
            Controls.Add(md);

            _rbOff = MakeRadio(14, 24, 570, "不启用（恢复原状）—— 不装守护、不结束任何进程");
            _rbAll = MakeRadio(14, 60, 570, "全清 —— 关闭 WPS 后结束所有 WPS 相关进程");
            _rbKeep = MakeRadio(14, 96, 570, "保留同步与云盘 —— 只结束编辑器与周边进程，保留 wpscloudsvr / wpscloudlaunch");
            md.Controls.Add(_rbOff);
            md.Controls.Add(_rbAll);
            md.Controls.Add(_rbKeep);

            Label gl = new Label();
            gl.Text = "宽限期（秒）：";
            gl.Location = new Point(16, 130);
            gl.Size = new Size(96, 22);
            gl.TextAlign = ContentAlignment.MiddleLeft;
            md.Controls.Add(gl);

            _numGrace = new NumericUpDown();
            _numGrace.Location = new Point(114, 129);
            _numGrace.Size = new Size(70, 24);
            _numGrace.Minimum = 0;
            _numGrace.Maximum = 120;
            _numGrace.Value = 1;
            md.Controls.Add(_numGrace);

            Label gn = new Label();
            gn.Text = "（0 = 立即清理，默认 1 秒；范围 0–120）";
            gn.Location = new Point(192, 130);
            gn.Size = new Size(400, 22);
            gn.ForeColor = Color.FromArgb(90, 96, 104);
            gn.TextAlign = ContentAlignment.MiddleLeft;
            md.Controls.Add(gn);

            // ── 说明 ──
            _lblNote = new Label();
            _lblNote.Location = new Point(16, 366);
            _lblNote.Size = new Size(612, 88);
            _lblNote.ForeColor = Color.FromArgb(70, 76, 84);
            _lblNote.Text = "说明：\r\n" +
                            "· 本功能不改动 WPS 的任何文件与注册表，只负责结束残留进程；\r\n" +
                            "· 「卸载守护」= 恢复原状：删计划任务、结束守护、删 guard.json；\r\n" +
                            "· 守护由登录计划任务拉起（延迟 15s），关掉本窗口不影响它继续工作。";
            Controls.Add(_lblNote);

            // ── 按钮 ──
            _btnApply = MakeButton(16, 462, 92, "应用", delegate { Apply(); });
            _btnOnce = MakeButton(116, 462, 110, "立即清理一次", delegate { Once(); });
            _btnUninstall = MakeButton(234, 462, 104, "卸载守护", delegate { DoUninstall(); });
            _btnLog = MakeButton(346, 462, 96, "查看日志", delegate { ShowLog(); });
            _btnClose = MakeButton(524, 462, 96, "关闭", delegate { Close(); });
            Controls.Add(_btnApply);
            Controls.Add(_btnOnce);
            Controls.Add(_btnUninstall);
            Controls.Add(_btnLog);
            Controls.Add(_btnClose);

            CancelButton = _btnClose;
        }

        private static Label MakeLabel(int x, int y, int w)
        {
            Label l = new Label();
            l.Location = new Point(x, y);
            l.Size = new Size(w, 22);
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.AutoEllipsis = true;
            l.Text = "—";
            return l;
        }

        private static RadioButton MakeRadio(int x, int y, int w, string text)
        {
            RadioButton r = new RadioButton();
            r.Location = new Point(x, y);
            r.Size = new Size(w, 24);
            r.Text = text;
            return r;
        }

        private static Button MakeButton(int x, int y, int w, string text, EventHandler h)
        {
            Button b = new Button();
            b.Location = new Point(x, y);
            b.Size = new Size(w, 32);
            b.Text = text;
            b.FlatStyle = FlatStyle.System;
            b.Click += h;
            return b;
        }

        // ── 刷新 ──
        private void Reload()
        {
            ProcessGuard.Status s = null;
            try { s = ProcessGuard.Read(); }
            catch { }

            if (s == null)
            {
                _lblNote.Text = "读取守护状态失败。";
                return;
            }

            _lblTask.Text = "计划任务 : " + ProcessGuard.TaskName + "   " + (s.TaskExists ? "存在" : "不存在");
            _lblProc.Text = "守护进程 : " + s.DaemonCount + " 个   " + (s.DaemonCount > 0 ? "运行中" : "未运行");
            _lblBeat.Text = "心跳     : " + (string.IsNullOrEmpty(s.Heartbeat) ? "（无）" : s.Heartbeat)
                          + (s.DaemonAlive ? "   （存活）" : "   （已过期或缺失）");
            _lblLast.Text = "上次清理 : " + (string.IsNullOrEmpty(s.LastCleanupAt) ? "（无记录）" : s.LastCleanupAt)
                          + (string.IsNullOrEmpty(s.LastKilled) || s.LastKilled == "0" ? "" : "   结束 " + s.LastKilled + " 个")
                          + (string.IsNullOrEmpty(s.LastKept) ? "" : "   保留 " + s.LastKept);
            _lblExe.Text = "守护 exe : " + ProcessGuard.GuardExePath + "   " + s.GuardExeText;

            string mode = ProcessGuard.NormalizeMode(s.Mode);
            if (mode == ProcessGuard.ModeAll) _rbAll.Checked = true;
            else if (mode == ProcessGuard.ModeKeepSync) _rbKeep.Checked = true;
            else _rbOff.Checked = true;

            string cfg = "";
            try { if (File.Exists(ProcessGuard.ConfigPath)) cfg = File.ReadAllText(ProcessGuard.ConfigPath); }
            catch { }
            string g = ProcessGuard.JsonGet(cfg, "graceSeconds");
            int gi;
            if (int.TryParse(g, out gi))
            {
                if (gi < _numGrace.Minimum) gi = (int)_numGrace.Minimum;
                if (gi > _numGrace.Maximum) gi = (int)_numGrace.Maximum;
                _numGrace.Value = gi;
            }
        }

        private string SelectedMode()
        {
            if (_rbAll.Checked) return ProcessGuard.ModeAll;
            if (_rbKeep.Checked) return ProcessGuard.ModeKeepSync;
            return ProcessGuard.ModeOff;
        }

        private void SetBusy(bool busy)
        {
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
            _btnApply.Enabled = !busy;
            _btnOnce.Enabled = !busy;
            _btnUninstall.Enabled = !busy;
            _btnLog.Enabled = !busy;
            _rbOff.Enabled = !busy;
            _rbAll.Enabled = !busy;
            _rbKeep.Enabled = !busy;
            _numGrace.Enabled = !busy;
            Application.DoEvents();
        }

        // ── 应用 ──
        private void Apply()
        {
            string mode = SelectedMode();
            int grace = (int)_numGrace.Value;

            if (mode == ProcessGuard.ModeOff)
            {
                string msg0 = "将卸载进程清理守护并恢复原状：\r\n\r\n" +
                              "· 结束 WpsProcessGuard.exe 守护进程\r\n" +
                              "· 删除计划任务 " + ProcessGuard.TaskName + "\r\n" +
                              "· 删除 guard.json / guard-state.json（保留 guard.log 便于审计）\r\n\r\n" +
                              "此后关闭 WPS 不会再结束任何残留进程。确认继续？";
                if (MessageBox.Show(this, msg0, "确认恢复原状", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                    return;

                SetBusy(true);
                bool ok = false;
                try { ok = ProcessGuard.Uninstall(delegate(string s) { Log(s); }); }
                catch (Exception ex) { Log("异常：" + ex.Message); }
                SetBusy(false);

                MessageBox.Show(this, ok ? "已卸载守护，WPS 行为回到未启用之前。" : "卸载未完全成功，详见主窗口日志。",
                    "进程清理", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                _lastOk = ok;
                Reload();
                if (ok) { DialogResult = DialogResult.OK; Close(); }
                return;
            }

            string killed, kept;
            if (mode == ProcessGuard.ModeAll)
            {
                killed = "编辑器：wps / et / wpp / wpspdf / wpsoffice / wpscenter / wpslingxi\r\n" +
                         "周边：promecefpluginhost / ksomisc / pintaskbar / photolaunch / wpscli …\r\n" +
                         "更新器：ksolaunch / wpsupdate / updateself\r\n" +
                         "云同步：wpscloudsvr / wpscloudlaunch";
                kept = "（无 —— 全清模式不保留任何 WPS 进程）";
            }
            else
            {
                killed = "编辑器：wps / et / wpp / wpspdf / wpsoffice / wpscenter / wpslingxi\r\n" +
                         "周边：promecefpluginhost / ksomisc / pintaskbar / photolaunch / wpscli …\r\n" +
                         "更新器：ksolaunch / wpsupdate / updateself";
                kept = "云同步：wpscloudsvr / wpscloudlaunch（同步与云盘继续可用）";
            }

            // grace = 0 是合法值（用户要的「关掉就马上清」），文案不要写「0 秒后」
            string graceText = grace <= 0 ? "立即（0 秒）" : (grace + " 秒");
            string whenText = grace <= 0 ? "WPS 窗口全部关闭后立刻" : ("WPS 窗口全部关闭 " + grace + " 秒后");

            string msg = "将安装进程清理守护：\r\n\r\n" +
                         "模式     ：" + ProcessGuard.ModeText(mode) + "\r\n" +
                         "宽限期   ：" + graceText + "\r\n" +
                         "计划任务 ：" + ProcessGuard.TaskName + "（登录触发，延迟 15s）\r\n\r\n" +
                         whenText + "，会结束：\r\n" + killed + "\r\n\r\n" +
                         "会保留：\r\n" + kept + "\r\n\r\n" +
                         "只有 WPS 真的被关闭（含托盘隐藏）才会动手；窗口最小化不算关闭。\r\n" +
                         "确认继续？";

            if (MessageBox.Show(this, msg, "确认安装进程清理", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;

            SetBusy(true);
            bool dok = false;
            try { dok = ProcessGuard.Install(mode, grace, delegate(string s) { Log(s); }); }
            catch (Exception ex) { Log("异常：" + ex.Message); }
            SetBusy(false);

            MessageBox.Show(this, dok ? "守护已安装并启动。" : "安装未完全成功，详见主窗口日志（可能已注册任务，下次登录生效）。",
                "进程清理", MessageBoxButtons.OK, dok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            _lastOk = dok;
            Reload();
            if (dok) { DialogResult = DialogResult.OK; Close(); }
        }

        private bool _lastOk;

        // ── 立即清理一次 ──
        private void Once()
        {
            string mode = SelectedMode();
            if (mode == ProcessGuard.ModeOff)
            {
                MessageBox.Show(this, "请先选择「全清」或「保留同步与云盘」，再点『立即清理一次』。",
                    "进程清理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (MessageBox.Show(this, "立即结束当前所有 WPS 残留进程（" + ProcessGuard.ModeText(mode) + "）？\r\n\r\n" +
                (mode == ProcessGuard.ModeAll ? "包括 wpscloudsvr（同步会中断）。" : "保留 wpscloudsvr / wpscloudlaunch。") +
                "\r\n未保存的文档内容会丢失。",
                "确认立即清理", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;

            SetBusy(true);
            int n = -1;
            try { n = ProcessGuard.Once(mode, (int)_numGrace.Value, delegate(string s) { Log(s); }); }
            catch (Exception ex) { Log("异常：" + ex.Message); }
            SetBusy(false);

            MessageBox.Show(this, n < 0 ? "立即清理失败，详见主窗口日志。" : "已结束 " + n + " 个 WPS 进程。",
                "进程清理", MessageBoxButtons.OK, n < 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            _lastOk = n >= 0;
            Reload();
        }

        private void DoUninstall()
        {
            _rbOff.Checked = true;
            Apply();
        }

        private void ShowLog()
        {
            try
            {
                if (!File.Exists(ProcessGuard.GuardLogPath))
                {
                    MessageBox.Show(this, "还没有守护日志：" + ProcessGuard.GuardLogPath,
                        "进程清理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Process.Start("notepad.exe", "\"" + ProcessGuard.GuardLogPath + "\"");
            }
            catch (Exception ex) { Log("打开日志失败：" + ex.Message); }
        }



        private void Log(string s)
        {
            if (_log != null) _log(s);
        }
    }

    // ════════════════════════════════════════════════════════════════
    //  备份管理
    // ════════════════════════════════════════════════════════════════
    internal sealed class BackupForm : Form
    {
        private readonly Action<string> _log;
        private readonly List<Restorer.BackupInfo> _items = new List<Restorer.BackupInfo>();

        private ListView _list;
        private CheckBox _chkUpgrade;
        private Label _lblHint;
        private Button _btnRefresh, _btnOpen, _btnManifest, _btnRestore, _btnClose;

        public BackupForm(Action<string> log)
        {
            _log = log;
            InitializeUi();
            Load += delegate { ReloadList(); };
        }

        private void InitializeUi()
        {
            Text = "备份管理（选一份备份恢复）";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(940, 500);
            MinimumSize = new Size(780, 420);
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = Color.FromArgb(246, 247, 249);

            _lblHint = new Label();
            _lblHint.Location = new Point(12, 10);
            _lblHint.Size = new Size(910, 38);
            _lblHint.ForeColor = Color.FromArgb(70, 76, 84);
            _lblHint.Text = "每份 backup-* 都是「关闭自启」前的现场快照（含任务 XML、manifest、进程清理状态）；" +
                            "upgrade-backup-* 只记录升级服务器原值。恢复会先解除 DENY，再换回原版 ksolaunch.exe。";
            Controls.Add(_lblHint);

            _list = new ListView();
            _list.Location = new Point(12, 52);
            _list.Size = new Size(910, 340);
            _list.View = View.Details;
            _list.FullRowSelect = true;
            _list.GridLines = true;
            _list.MultiSelect = false;
            _list.HideSelection = false;
            _list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            _list.Columns.Add("序号", 50);
            _list.Columns.Add("时间", 140);
            _list.Columns.Add("类型", 70);
            _list.Columns.Add("进程模式", 100);
            _list.Columns.Add("升级备份", 70);
            _list.Columns.Add("文件数", 60);
            _list.Columns.Add("目录", 400);
            _list.DoubleClick += delegate { ShowManifest(); };
            Controls.Add(_list);

            _chkUpgrade = new CheckBox();
            _chkUpgrade.Text = "同时恢复升级服务器地址";
            _chkUpgrade.Location = new Point(14, 402);
            _chkUpgrade.Size = new Size(240, 24);
            _chkUpgrade.Checked = false;
            _chkUpgrade.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            Controls.Add(_chkUpgrade);

            _btnRefresh = MakeButton(12, 436, 80, "刷新", delegate { ReloadList(); });
            _btnOpen = MakeButton(100, 436, 90, "打开目录", delegate { OpenDir(); });
            _btnManifest = MakeButton(198, 436, 110, "查看 manifest", delegate { ShowManifest(); });
            _btnRestore = MakeButton(316, 436, 130, "从此备份恢复", delegate { Restore(); });
            _btnClose = MakeButton(840, 436, 82, "关闭", delegate { Close(); });
            _btnRefresh.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            _btnOpen.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            _btnManifest.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            _btnRestore.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            _btnClose.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
            Controls.Add(_btnRefresh);
            Controls.Add(_btnOpen);
            Controls.Add(_btnManifest);
            Controls.Add(_btnRestore);
            Controls.Add(_btnClose);

            CancelButton = _btnClose;
        }

        private static Button MakeButton(int x, int y, int w, string text, EventHandler h)
        {
            Button b = new Button();
            b.Location = new Point(x, y);
            b.Size = new Size(w, 32);
            b.Text = text;
            b.FlatStyle = FlatStyle.System;
            b.Click += h;
            return b;
        }

        private void ReloadList()
        {
            _items.Clear();
            _list.Items.Clear();
            List<Restorer.BackupInfo> all = null;
            try { all = Restorer.ListBackups(); }
            catch (Exception ex) { Log("列出备份失败：" + ex.Message); return; }
            if (all == null) all = new List<Restorer.BackupInfo>();

            int i = 0;
            foreach (Restorer.BackupInfo b in all)
            {
                i++;
                _items.Add(b);
                ListViewItem it = new ListViewItem(i.ToString());
                it.SubItems.Add(b.CreatedText);
                it.SubItems.Add(b.Kind == "full" ? "完整" : "升级");
                it.SubItems.Add(string.IsNullOrEmpty(b.Mode) ? "-" : b.Mode);
                it.SubItems.Add(b.HasUpgrade ? "有" : "-");
                it.SubItems.Add(b.FileCount.ToString());
                it.SubItems.Add(b.Dir);
                it.Tag = b;
                _list.Items.Add(it);
            }

            if (_list.Items.Count > 0) _list.Items[0].Selected = true;
            _lblHint.Text = "共 " + _items.Count + " 份备份（新 → 旧）。恢复整份现场用「完整」类；upgrade-backup-* 只有升级地址原值。";
        }

        private Restorer.BackupInfo Selected()
        {
            if (_list.SelectedItems.Count == 0) return null;
            return _list.SelectedItems[0].Tag as Restorer.BackupInfo;
        }

        private void OpenDir()
        {
            Restorer.BackupInfo b = Selected();
            string dir = b == null ? Paths.ExeDir : b.Dir;
            try { Process.Start("explorer.exe", "\"" + dir + "\""); }
            catch (Exception ex) { Log("打开目录失败：" + ex.Message); }
        }

        private void ShowManifest()
        {
            Restorer.BackupInfo b = Selected();
            if (b == null) { MessageBox.Show(this, "请先在列表里选一份备份。", "备份管理", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            string mf = Path.Combine(b.Dir, "manifest.json");
            if (!File.Exists(mf))
            {
                MessageBox.Show(this, "该备份没有 manifest.json：" + mf, "备份管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { Process.Start("notepad.exe", "\"" + mf + "\""); }
            catch (Exception ex) { Log("打开 manifest 失败：" + ex.Message); }
        }

        private void Restore()
        {
            Restorer.BackupInfo b = Selected();
            if (b == null)
            {
                MessageBox.Show(this, "请先在列表里选一份备份。", "备份管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            bool withUpgrade = _chkUpgrade.Checked;
            string msg = "将从该备份恢复现场：\r\n\r\n" +
                         "目录     ：" + b.Dir + "\r\n" +
                         "时间     ：" + b.CreatedText + "（" + (b.Kind == "full" ? "完整备份" : "升级备份") + "）\r\n" +
                         "进程清理 ：" + (string.IsNullOrEmpty(b.Mode) ? "-" : b.Mode) + "\r\n" +
                         "升级地址 ：" + (withUpgrade ? "同时恢复" : "不恢复") + "\r\n\r\n" +
                         "动作：解 DENY → 换回原版 ksolaunch.exe → 按 XML 重建计划任务 → 服务启动类型恢复 → Run 回写" +
                         " → 进程清理状态恢复" + (withUpgrade ? " → 升级地址回写" : "") + "\r\n\r\n" +
                         "确认继续？";
            if (MessageBox.Show(this, msg, "确认从此备份恢复", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;

            Cursor = Cursors.WaitCursor;
            _btnRestore.Enabled = false;
            _btnRefresh.Enabled = false;
            Application.DoEvents();
            try
            {
                Log("");
                Log("──────── 从备份恢复 · " + b.Name + " ────────");
                Restorer.Run(b.Dir, withUpgrade, delegate(string s) { Log(s); });
                Log("────────────────────────────────────");
            }
            catch (Exception ex) { Log("恢复异常：" + ex.Message); }
            _btnRestore.Enabled = true;
            _btnRefresh.Enabled = true;
            Cursor = Cursors.Default;

            ReloadList();
            MessageBox.Show(this, "恢复流程已执行，详细结果见主窗口日志。", "备份管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
        }

        private void Log(string s)
        {
            if (_log != null) _log(s);
        }


    }
}
