# Changelog

本项目由 AI 生成。版本号按「能力里程碑」编排，不是语义化版本。

---

## v2.0.1 — 2026-11-30

两项优化：**进程清理守护改为「按需」**（不再开机常驻）与**关闭自启支持两模式**（`all` / `keep-cloud`）。

### 新增

- **按需守护（默认）**：守护新增 `--auto` 运行模式 —— WPS 启动时由**守卫壳**（`ksolaunch.exe`，v2.0.0 起已是自编译替身）立即拉起，进入 1 秒 tick 的监控；窗口消失满宽限期后清理（最多 3 轮 / 每轮 500 ms），然后**写完状态自动退出**。WPS 没开时不常驻。
- **双通道触发**：计划任务 `WpsProcessGuard_<用户名>` 改为「登录（延迟 15s）+ 每 1 分钟」两个触发器，动作 `--auto`。**1 分钟是 Task Scheduler 的重复间隔下限**（`PT15S` 会被拒），所以轮询粒度只能到分钟级。
- **启动钩子**：守卫壳在「判定为正常启动、转发给 `wpsoffice.exe` 之前」异步拉起 `WpsProcessGuard.exe --auto`（失败静默，绝不影响 WPS 启动），并在 `wps-guard.log` 记 `GUARD-START pid=…` / `GUARD-START-FAIL`。
- **`--trigger=ondemand|resident`**：`--guard-install` 新增该参数，默认 `ondemand`；`resident` 保留 v2.0.0 的常驻 `--daemon` 行为（兼容用，不推荐）。`guard.json` 新增 `trigger` 字段（旧配置缺字段视为 `ondemand`）。
- **状态新增**：`guard-state.json` 增加 `phase`（`monitoring` / `cleaning` / `exited`）与 `lastExitAt` / `lastExitReason`；`--guard-status` 增加「触发方式」「当前阶段」两行；GUI 状态行按触发方式显示 `按需守护 · 待 WPS 启动` / `按需守护 · 正在监控 WPS` / `常驻守护 · 运行中`。
- **关闭自启两模式**：新增 `--kill-autostart <all|keep-cloud>` 与只读的 `--autostart-status`；GUI「关闭自启」改为先弹 `AutostartForm` 选模式。`keep-cloud` 保留：`wpscloudsvr` 服务（启动类型与状态一律不动）、名称/命令含云标记的 Run/RunOnce 与计划任务、`%LOCALAPPDATA%\Kingsoft\WPS Cloud Files\update` 目录锁，且应用时不结束 `wpscloudsvr.exe` / `wpscloudlaunch.exe`。云标记正则：`wpscloud|wpscloudsvr|wpscloudlaunch|wps cloud|cloudfiles|qing|kdocs|金山文档|云盘|云同步`。
- **备份 manifest 新增 `autostartMode`**：记录该次封锁用的是 `all` 还是 `keep-cloud`（未执行时为空），恢复时日志会打印出来；两种模式共用同一套「恢复原装」。
- **脚本参数**：`Wps-ProcessGuard.ps1` 增 `-Trigger <ondemand|resident>`（默认 ondemand，安装时透传 `--trigger`，`-Status` 输出触发方式/阶段）；`WPS-Autostart-Portable.ps1` 增 `-AutostartMode <all|keep-cloud>`（配 `-Apply`；显式给出时转调 `--kill-autostart`，主程序缺失则回退到脚本内置流程并按云标记过滤）与只读的 `-AutostartStatus`。

### 变更

- 版本号 → **2.0.1**：窗口标题、`--selftest`、`guard.json` 的 `version`、CHANGELOG 同步。
- 计划任务动作由 `--daemon --mode=… --grace=…` 改为 `--auto …`（`resident` 仍为 `--daemon`）；任务 XML 的触发器由 1 个变 2 个（`ondemand`）。
- 「安装成功」的判据变了：按需模式**不再检查「守护进程数 > 0」**（WPS 没开时本就应为 0），改为确认任务已注册。
- 覆盖范围说明写进文档：装过「关闭自启」的机器点图标启动 WPS 会**立即**拉起守护；**没装守卫壳**的机器只能靠 1 分钟轮询，短会话最坏约 **60 秒**才补清（补清日志 `reason=residual-on-demand`）。UI 关掉后清理仍需等宽限期（默认 1 秒，可设 0）。

### 修复

- 按需模式下不再有「开机常驻进程」；`--auto` 单次生命周期结束即退出，避免用户以为后台一直挂着东西。
- 守卫壳新钩子「失败静默」：拉不起守护只记 `GUARD-START-FAIL`，不阻塞、不报错、不影响 WPS 正常打开。

### 已知限制

1. **未装守卫壳时最坏 ~60 秒**：轮询粒度受 Task Scheduler 限制（最小 1 分钟），短会话（<60s 直接启动又关掉）要等下一轮补清；装了「关闭自启」的机器走启动钩子，基本是「点图标即拉起」。
2. **`keep-cloud` 的代价**：云组件自更新目录（`WPS Cloud Files\update`）不锁，云组件仍可自行升级；`wpscloudsvr` 服务也保持原状（可能随开机启动）。
3. **按需模式监控期间会常驻**：WPS 开着时守护就在跑（这是设计目标），关掉并清完才退出。
4. **`resident` 仍可用但不推荐**：常驻会一直在后台 tick，和「按需」的省资源目标相反。
5. 仍只实测用户级安装 + WPS 12.1.0.29690；`Program Files` 全局安装、Windows 7 未验证。

---

## v2.0.0 — 2026-11-29

两条新能力：**关闭 WPS 后清理后台进程**（可完整恢复原状）与**备份按版本恢复**。

### 新增

- **进程清理守护 `WpsProcessGuard.exe`**（新源文件 `src/WpsProcessGuard.cs`，独立 winexe，只依赖 `System.dll` / `System.Core.dll`）。常驻后台，每 1 秒 tick 一次，靠 `EnumWindows` + `IsWindowVisible` 判定「WPS 还开着吗」，主窗口全消失满宽限期（默认 **1 秒**，可调 0–120，`0` = 立即）后清理残留进程；**20 秒冷却**保证同一次 UI 关闭不会重复触发；**最多 3 轮、每轮间隔 500 ms、每轮重新枚举且只处理没试过的 PID**（只追新冒出来的）；守护刚启动时若 WPS 未开，`max(grace,5)` 后做一次「开机残留清理」。
- **清理顺序**：云服务（`wpscloudsvr` / `wpscloudlaunch`）→ 编辑器 → 周边 → 更新器。先掐云服务，避免它一边被杀一边又把隐藏宿主拉起来。
- **cloud-host（keep-sync 专用）**：按父进程链（Toolhelp32 `ParentProcessId`）判定，链上命中被保留的云服务则整枝放行；`jsapibrowser.dll` / `--from=qing` 只作辅助证据；按 PID 去重、只记首次判定轮次，`kept` 里记为 `wps#5260(cloud-host@p1)`。
- **两种模式**：`all` 全清（编辑器 + 周边 + 更新器 + 云同步）、`keep-sync` 保留同步与云盘（放行 `wpscloudsvr.exe`、`wpscloudlaunch.exe` 及其派生宿主）、`off` 不启用（默认）。
- **目标进程判定按安装路径前缀**：只认可执行文件落在 WPS 安装根之下的进程；路径读不到才退回同名判定并记 `path=unknown`。永远排除守护自己、`explorer`、`conhost`、状态目录与 `%TEMP%`。
- **计划任务 `WpsProcessGuard_<用户名>`**：登录后延迟 15 秒、`InteractiveToken` + `LeastPrivilege`、`ExecutionTimeLimit=PT0S`、`MultipleInstancesPolicy=IgnoreNew`、失败重试 3 次；**只走 XML 注册**（`<LogonTrigger>` 必带 `<UserId>`），`/tr … /sc onlogon` 路径已从代码删除。
- **状态与日志**：`guard.json`（模式/宽限/任务名/安装时间/版本）、`guard-state.json`（心跳 + 上次清理明细，含新增的 `lastGone` / `lastGoneList`，每 5 秒落盘）、`guard.log`（`[CLEAN] pass= killed= gone= …` / `[DONE]` / `[NOT-CLEAN]` / `[SUM]` / `[KEEP]` / `[SKIP]`，>1 MB 轮转为 `guard.log.1`）、`guard-task.xml`（任务 XML 留档），全部在 `%LOCALAPPDATA%\Kingsoft\WpsAutostartKiller`。
- **`--selftest` 的 `[进程清理]` 段**会带上 `guard.log` 末 3 行，排障不用另开窗口。
- **GUI**：状态网格新增第 8 行「进程清理」（未启用 / 全清·守护运行中 / 保留同步云盘·守护运行中 / 已配置·守护未运行，并追加「上次清理 hh:mm:ss」）；新增「进程清理…」对话框（三选一 + 宽限期 0–120 秒（默认 1，0 = 立即）+ 立即清理一次 + 卸载守护 + 查看日志）与「备份管理…」对话框（任意 `backup-*` 恢复、可选同时恢复升级地址）。
- **CLI**：`--guard-status`、`--guard-install all|keep-sync [--grace=N]`、`--guard-uninstall`、`--guard-once all|keep-sync`、`--backup-list`、`--manifest-check <dir|latest|#N>`、`--restore-backup <dir|latest|#N> [--with-upgrade]`。
- **脚本**：`scripts/Wps-ProcessGuard.ps1`（`-Status` / `-Install -Mode` / `-Uninstall` / `-Once`，统一转调 `--guard-*`）；`scripts/WPS-Autostart-Portable.ps1` 新增 `-ProcessMode`、`-RestoreProcessMode`、`-ProcessModeStatus`、`-BackupList`、`-RestoreBackup`、`-WithUpgrade`。
- **文档**：`docs/进程清理模式.md`（独立说明）；手册新增**第 13 章 · 进程清理（手动版）**与**第 14 章 · 从指定备份版本恢复**；README 新增「关闭 WPS 后清理后台进程」「备份与按版本恢复」两章；快速参考卡片新增速查块。
- **备份新增字段**：`manifest.json` 的 `processGuard`（对象数组：`installedAtBackup` / `modeAtBackup` / `taskName` / `taskExistedBefore` / `guardExePath` / `configPath` / `graceSeconds` / `version`），并另写一份人类可读的 `process-guard-before.json`。

### 变更

- 版本号 → **2.0.0**：窗口标题、`--selftest`、CHANGELOG 同步。
- 主窗口按钮由 1 行 7 个改为 **2 行 9 个**（第 2 行新增「进程清理…」「备份管理…」），`SetBusy` 一并禁用新按钮。
- `src/build.cmd` 改为产出 **2 个 exe**（主程序 + 守护），`dist/SHA256SUMS.txt` 记两行哈希。
- `Manifest` 解析扩展：新增 `ProcessGuard` 字典与 `UpgradeValues` 列表；`Restorer` 签名扩展出 `Run(dir, withUpgrade, log)` 与 `ListBackups()`，恢复流程插入「6. 进程清理状态」「7. 升级服务器地址（可选）」两步。
- `UpgradeChannel.Restore` 拆出公共方法 `RestoreValues(list, log)`，供「恢复升级」与「按版本恢复」共用。
- 恢复语义澄清：`--guard-uninstall` **只**移除守护与任务，不动 WPS 文件/注册表——因为进程清理本身不修改 WPS，所以「恢复原状」= 卸载守护，与「恢复原装」是两件事。
- **宽限期默认值 8 秒 → 1 秒**：为了「关掉 WPS 就马上清」，`grace` 默认改为 1 秒，可设 **0（关窗立即清理）**，范围 **0–120**；脚本 `-Grace` 的默认值与校验范围同步改为 0–120。注意「开机残留清理」不受影响，仍固定等 `max(grace,5)` 秒（grace=1 时即 5 秒）。
- **清理结果与退出码口径**：`--guard-once` / `--once` 返回 `0` = 按当前模式已干净（`all` 必须 0 残留；`keep-sync` 允许只剩 cloud-host，输出「清理后残留: 0 个 ✔ 干净（按 keep-sync 保留云服务及其宿主）」）；`1` = 有真残留（`[NOT-CLEAN] … leftover=N`）或有进程杀不掉。
- **`关闭自启` 不会误删守护任务**：任务筛选（`Tasks.Find`）已排除 `WpsProcessGuard_*`，否则守护任务的动作路径里含 `Kingsoft` 会被当成 WPS 自启任务一起删掉。
- **脚本 `-ProcessMode` 改为独立动作**：早期写法是「`-Apply -ProcessMode all` = 封锁 + 装守护」，只想装守护的用户会把「关闭自启」也一起做了（验收反馈的误伤）。现在只要给 `-ProcessMode` 就只做进程清理，忽略 `-Apply` 并打印提示；`-Apply` 单独跑行为不变。脚本用法、`scripts/README.md`、手册 13.8、README 示例、快速参考卡片同步更新。
- **`WPS-Autostart-Portable.ps1 -Restore` 修主入口还原**：`.real` 路径原来用 `$launcher + '.real.exe'` 拼成 `ksolaunch.exe.real.exe`（实际是 `ksolaunch.real.exe`），导致原版启动器从未还原；现按「目录 + 文件名去扩展名 + `.real.exe`」计算，改名/删除前先对目录与两个文件 `icacls /remove:d`，复位后与 `manifest.originalHash`（或 `hash-before.csv`）比对 SHA256 并打印对照。
- **脚本调用外部 exe 全部加 30 秒超时**：`Wps-ProcessGuard.ps1 -Install` 曾卡死 90 s —— `StandardOutput.ReadToEnd()` 在守护继承了输出句柄后永远等不到 EOF。改为 `Start-Process -PassThru` + 重定向到临时文件 + `Wait-Process -Timeout 30`，超时 kill 并报错（退出码 124）；两个脚本的 `Invoke-ProjectExe` 都换了实现。
- **`Manifest.Unescape` 改为单遍扫描（v1.5 遗留缺陷，会吃掉路径）**：旧实现是链式 `Replace`，先把 `\\` 折叠成 `\`，再把 `\t` 当制表符 —— 于是 `...\test\bin\...` 变成「制表符 + `est`」，manifest 里的 `taskXmls` / `files` / `dirs` / `runValues` 路径全部读不出，表现为「恢复时任务重建 0 条」。现改为一次扫描、只解释真正的转义序列；同源修复了 `UpgradeChannel.ParseBackup` 里的内联反转义。
- **`--restore-backup` 退出码改为结构化判定**：按「硬失败 / 权限告警 / 跳过」三级统计，删掉旧版「日志文本里出现 `WARN|失败|异常` 就判 rc=1」的误判（它会把日志里固定出现的「失败重试 3 次」当成失败，导致每次恢复都返回 1）。现在 `0` = 无硬失败（可能含权限告警）、`1` = 有硬失败；所有 `WARN:` 行同时落盘，不再只打控制台。
- **备份的任务 XML 按声明编码落盘**：声明是 UTF-16 就写 UTF-16，否则 UTF-8；读侧自动规范化老备份（UTF-8 BOM + UTF-16 声明 → 先转成临时 UTF-16 再交给 `schtasks`），修掉「XML 明明合法却注册失败」的一类问题。
- **新增 `--manifest-check <dir|latest|#N>`**：解析 manifest 并逐条校验 `taskXmls` / `files` / `dirs` 是否真实存在，路径里混进 TAB / LF / CR 会直接告警。只读，用来在恢复前确认「备份本身是好的」，也是上面 `Unescape` 缺陷的自证手段。
- **`--guard-install` 改为脱离启动守护**：启动守护时不再让它继承调用方的 stdout 句柄（旧版在脚本 / CI 里捕获输出时会被拖到 140 s 以上）；`EnsureGuardExe` 改为「大小 + SHA256」双比，避免拿旧 exe 顶替。
- **恢复计划任务需要管理员（DACL），但不再影响退出码**：`WpsUpdateTask_*` / `WpsUpdateLogonTask_*` 的 DACL 通常只给普通用户读权限，非管理员会话下重建会被拒，日志记 `WARN: 重建 … 被拒绝（DACL 限制，需要管理员）` + `共重建 0 条任务，权限被拒 N 条（需管理员）`，**rc 仍为 0**；管理员窗口重跑同一条命令即可真正建回去。

### 修复

- **旧格式备份兼容**：manifest 里没有 `processGuard` / `upgradeValues` 时不再报错，日志记「该备份未记录进程清理状态（旧版备份），跳过」并继续后续步骤。
- **`--backup-only` 字段检查表**补上 `processGuard`，避免「备份看起来完整、实际缺进程清理状态」。
- **恢复不再只认最新一份**：以前只能按目录名倒序取第一份 `backup-*`，现在 `--backup-list` / 备份管理对话框可指定任意一份（旧实现保留为 `latest` 语义）。
- **脚本双实现风险**：PowerShell 侧不再自行判断「哪些进程算 WPS」或自己杀进程，一律转调 exe；缺主程序时只打印 `schtasks` / `taskkill` 等价命令，从结构上避免两套判定漂移。
- **脚本兜底安装改走 XML**：原先兜底用 `schtasks /create … /tr … /sc onlogon`，实测在普通权限（Medium 完整性级别）下会被拒（`Access is denied`）——因为这种写法生成的是「任意用户登录」触发器。现改为生成带 `<UserId>` 的 `guard-task.xml` 再 `/xml` 注册，普通权限即可，与主程序行为一致。

### 已知限制

1. **`/tr … /sc onlogon` 写法会被拒，装守护本身不需要管理员**：带 `<UserId>` 的 XML 方式（程序与脚本采用）在普通权限下注册/删除均成功；`Program Files` 全局安装、或组策略禁止当前用户建任务时才需要管理员。
2. **`keep-sync` 保的是进程不是服务**：不改 `wpscloudsvr` 服务的启动类型；服务若被设为 `Disabled`，同步本身仍不可用。
3. **提权进程不受约束**：守护以当前用户身份运行，结束不了管理员/SYSTEM 上下文里的 WPS 进程。
4. **卸载不会顺手清残留进程**：需要时先 `--guard-once all` 再卸载。
5. **仍只实测用户级安装 + WPS 12.1.0.29690**：其他版本、`Program Files` 全局安装、Windows 7 未验证。

---

## v1.5 — 2026-11-27

### 修复：计划任务名解析错了（严重，闸1 实际从未生效）

`schtasks /query /fo CSV /v /nh` 输出的**第一列是 HostName，第二列才是 TaskName**。早期版本用正则取第一个带引号的字段，于是把**计算机名**当成了任务名。

真实事故日志：

```
[20:09:41] 导出失败：LAPTOP-TSBFIP3G
[20:09:41] 任务数：1
```

任务确实找到了（1 条），但名字是主机名，于是：

- `schtasks /query /xml ONE /tn "\<主机名>"` 失败 → 任务 XML 导不出来
- `schtasks /change /tn "\<主机名>" /disable` 失败 → **闸1（禁用/删除计划任务）等于空转**
- 在任务已被删干净的机器上永远不暴露，只有「真正存在 WPS 任务的新机器」才会踩到

修复：改用 RFC4180 规则切分 CSV（处理引号与双写转义），任务名取第 1 列，`Task To Run` 取第 8 列（回退到原正则）。

实测列序验证（本机真实输出）：

```
第0列(旧代码取的) : DESKTOP-ASACLVM          ← 主机名
第1列(新代码取的) : \Microsoft\Windows\.NET Framework\.NET Framework NGEN v4.0.30319
第8列(Task To Run): COM handler
```

### 修复：「备份」按钮只做了部分备份

按钮原先只导出计划任务 XML，其余内容（manifest / 哈希 / 注册表 / 服务 / 升级配置）要等点「关闭自启」才生成，日志还提示"完整备份会在点关闭自启时生成"——与按钮语义不符。

现在按钮直接走完整备份流程，产物与「关闭自启」时自动做的那份**完全一致**，并且不再杀进程、改 ACL 或动服务。

### 修复：仓库版 build.cmd 路径错位

源码树分层后（`src/` + `assets/` + `dist/`），原 `build.cmd` 仍按扁平目录找 `assets\WpsLaunchGuard.cs`，直接报 `missing`。已重写为按仓库布局编译：源在 `src\`，图标在 `..\assets\wps.ico`，产物输出到 `..\dist\`。

### 文档

- `docs/自动版使用说明.md`：修正「备份」按钮的行为描述，补上完整备份的 6 个文件清单

---

## v1.4 — 2026-11-27

### 新增：禁用 WPS 升级通道

- 手动版新增第 12 章「闸5 升级通道」，含原理、备份、实施、可选加固、验证四步、恢复、注意事项
- 手动版新增 3.9「备份六：升级服务器地址」，备份总表从 6 项扩到 7 项
- 自动版新增「禁用升级」「恢复升级」两个按钮，状态网格新增「升级通道」三态行
- 自动版新增命令行 `--upgrade-state` / `--upgrade-disable` / `--upgrade-restore` / `--upgrade-test`
- 实现方式：把 `UpdateSvr` / `UpdateSecSvr` / `NotifySvr` 三个注册表值指向 `127.0.0.1:9`（discard 端口，连接立即 RST，不产生外网流量，也不会因超时导致 WPS 启动卡顿）

### 修复：备份防污染（重要）

原先在「已禁用」状态下再点一次「禁用升级」，会把当前的黑洞值当作"原值"写进备份，覆盖掉真正的原始地址；之后再恢复只会把黑洞地址写回去，界面还显示成功。修复后有三道保护：

1. `Disable()` 幂等 —— 已处于禁用状态直接跳过，不写注册表也不动备份
2. `WriteBackup()` 不覆盖干净备份 —— 已有干净原值备份时另存为 `upgrade-before-<时间戳>.json`
3. 恢复端双重校验 —— 跳过 `originalValue` 含 `127.0.0.1` 的备份文件；写回前断言拒绝写入黑洞值

### 修复：污染判定误报

`WriteBackup` 原先扫描**整个文件文本**判断备份是否被污染，而备份里的 `newValue` 字段本身就写着 `127.0.0.1`，导致干净备份被误判成污染并被覆盖。改为只检查 `originalValue` 字段。

### 修复：其他一致性

- `--upgrade-test` 与 `Disable()` 现在都在**任何注册表写入之前**先落备份，写失败即中止
- selftest 里两个同名 `ksolaunch.exe` 分别标注 `(WPS Office)` 与 `(office6)`，不再无法区分
- 备份按钮也会在 `backup-<时间戳>\` 里单独生成 `upgrade-before.json`，与「禁用升级」的产物对称

---

## v1.3 — 2026-11-27

### 修复：任务栏图标失灵

拦截词 `from=task` 是 `from=taskbar` 的子串，导致点任务栏固定图标被当成更新任务吞掉。

修复方式：**参数判定改为 token 精确匹配** —— 按空白切分、去掉前导 `-` 或 `/`、逐 token 全等比对。这是同一类问题的第三次翻车（前两次是 `/prometheus`、`autostart_after_install`），改完之后从结构上杜绝。

### 新增：守卫壳运行日志

`%LOCALAPPDATA%\Kingsoft\wps-guard.log`，每次调用都留痕（`LAUNCH` / `BLOCKED` / `NO-TARGET` / `FAIL`），是排查"点不开"的第一入口。

### 修复：图标变成默认程序图标

守卫壳是重新编译的 exe，没有图标资源，而快捷方式的 `IconLocation` 指向 `ksolaunch.exe,0`。修复：从原版 exe 用 `PrivateExtractIcons` 提取 16/32/48/256 四尺寸、手工拼成多尺寸 ICO，编译时 `/win32icon:` 编进去。

---

## v1.2 — 2026-11-27

### 修复：`/prometheus` 被误拦

`/prometheus` 是 WPS 的**正常启动**标志（快捷方式与文件关联都在用），被列进拦截词后导致点图标毫无反应。

### 修复：`autostart_after_install` 漏拦

安装器装完的自我拉起是 `/prometheus /from=autostart_after_install`。因为 `/prometheus` 必须放行，这条被当成正常启动放过了。补上 `autostart` 拦截。

---

## v1.1 — 2026-11-27

### 修复：`icacls` 权限位用错

原先用简写 `W`（泛型写权限），实测会连带拒绝 `READ_CONTROL`，导致文件连读都读不了、WPS 起不来。

修复：改用精确权限位 `(X,WD,AD,WEA,WA,DE)`（文件）与 `(WD,AD)`（目录）。

---

## v1.0 — 2026-11-27

### 初始版本

- 手动版：逐条命令的操作手册，含四道闸、完整源码、备份清单、五步回滚
- 自动版：WinForms GUI，检测 / 备份 / 关闭自启 / 恢复原装
- 守卫壳：替换 `ksolaunch.exe`，拦截更新与自启调用，转发正常启动
- 命令行通用版：`WPS-Autostart-Portable.ps1`，自动探测安装布局与任务名
- 验收工具：`RebootProof.ps1`、`Verify-WpsAutostartLockdown.ps1`

### 根因结论

WPS 自启不在 `Run` 注册表，而是两条计划任务调用 `ksolaunch.exe /wpsupdate`，且 `wtoolex\wpsupdate.exe` 会用 `-createtask` / `-repairtask` 把删掉的任务重建回来。证据见 `%APPDATA%\kingsoft\office6\log\update\wpsupdate_<日期>.log`。
