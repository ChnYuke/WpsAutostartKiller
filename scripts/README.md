# 03 · 参考脚本（命令行版）

这些是主方案验证过程中实际使用并跑通的原始脚本，供审阅、二次开发、或批量部署使用。

它们和 `01-手动配置版`、`02-自动版` 做的是同一件事，只是形式不同：纯命令行、无界面、可无人值守。

---

## 文件说明

| 脚本 | 作用 | 什么时候用 |
|---|---|---|
| `WPS-Autostart-Portable.ps1` | 通用版：自动探测安装路径与任务名，支持封锁 / 恢复 / 演练；v2.0 起还带进程清理与按版本恢复 | 批量部署、或想在别的电脑上用一条命令搞定 |
| `Wps-ProcessGuard.ps1` | v2.0 新增：进程清理守护的命令行包装（`-Status` / `-Install` / `-Uninstall` / `-Once`） | 只想管「关掉 WPS 后清后台进程」，不碰自启/升级 |
| `RebootProof.ps1` | 重启后判定"本次开机以来 WPS 到底有没有启动过" | 做完处置后验收 |
| `Verify-WpsAutostartLockdown.ps1` | 全量自启面扫描 + 双向行为测试 | 体检、排查"怎么又有 WPS 了" |
| `Revert-WpsAutostartLockdown.ps1` | 针对**本机原始部署**（非通用版）的还原脚本 | 只在用本机那套 `Apply-*.ps1` 部署过的情况下用 |

> 注意：`WPS-Autostart-Portable.ps1` 是自包含的（守卫壳源码、图标提取、备份还原全在文件里），**只拷这一个文件就能用**。
> `Wps-ProcessGuard.ps1` 不自己实现窗口检测/杀进程判定 —— 它只定位/编译 `WpsProcessGuard.exe` 然后转调，判定逻辑只有一份。
> v2.0.1 起守护默认**按需**（`-Trigger ondemand`）：WPS 启动时由守卫壳拉起、清理完退出；`-Trigger resident` 才是旧的常驻。
> 进程清理的原理与排障（判定规则 / 两种模式 / cloud-host / 日志字段 / FAQ）见 [`../docs/进程清理模式.md`](../docs/进程清理模式.md)。
> 另外三个是辅助工具。
> 两个 v2.0 脚本都要求 **Windows PowerShell 5.1**（`.ps1` 存为 UTF-8 **带 BOM**，否则中文会乱码）。

---

## 快速用法

```powershell
# 1. 只检测，不改任何东西
.\WPS-Autostart-Portable.ps1

# 2. 演练：打印将要做什么
.\WPS-Autostart-Portable.ps1 -Apply -DryRun

# 3. 真正执行
.\WPS-Autostart-Portable.ps1 -Apply

# 4. 恢复原装
.\WPS-Autostart-Portable.ps1 -Restore

# 5. 重启后验收
.\RebootProof.ps1

# 6. 体检
.\Verify-WpsAutostartLockdown.ps1

# ── v2.0 新增 ──
# 7. 进程清理（关掉 WPS 后清后台进程）
.\Wps-ProcessGuard.ps1 -Status
.\Wps-ProcessGuard.ps1 -Install -Mode all            # 全清（默认按需触发）
.\Wps-ProcessGuard.ps1 -Install -Mode keep-sync      # 保留 wpscloudsvr / wpscloudlaunch
.\Wps-ProcessGuard.ps1 -Install -Mode all -Trigger resident   # 装回常驻（不推荐）
.\Wps-ProcessGuard.ps1 -Once -Mode all               # 立即清一次
.\Wps-ProcessGuard.ps1 -Uninstall                    # 卸载 = 恢复原状

# 8. 只装/切进程清理守护（独立动作，不做封锁；要封锁先跑第 3 条）
.\WPS-Autostart-Portable.ps1 -ProcessMode all

# 9. 备份清单 / 按版本恢复
.\WPS-Autostart-Portable.ps1 -BackupList
.\WPS-Autostart-Portable.ps1 -RestoreBackup latest
.\WPS-Autostart-Portable.ps1 -RestoreBackup '#2' -WithUpgrade

# 10. 关闭自启两模式（v2.0.1）
.\WPS-Autostart-Portable.ps1 -AutostartStatus
.\WPS-Autostart-Portable.ps1 -Apply -AutostartMode keep-cloud
```

执行策略受限时：

```powershell
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -Apply
```

---

## `RebootProof.ps1` 的两个参数

| 参数 | 含义 |
|---|---|
| 无参数 | 以**开机时间**为判定锚点 |
| `-Since "2026-11-27 18:06:00"` | 以指定时刻为锚点。适合"我中途自己点过 WPS，想跳过那段"的情况 |
| `-Save` | 额外存一份快照备查（可选，不影响判定） |

---

## 判读速查

| 守卫壳日志内容 | 含义 |
|---|---|
| `BLOCKED args=[/wpsupdate -from=task -source=task]` | 计划任务来敲过门，被拦下 —— 说明拦截在工作 |
| `BLOCKED args=[/prometheus /from=autostart_after_install]` | 安装器想自我拉起，被拦下 |
| `LAUNCH args=[/prometheus /fromksolaunch /from=startmenu]` | 有人点了开始菜单/桌面图标，正常转发 |
| `LAUNCH args=[/prometheus /fromksolaunch /from=taskbar]` | 有人点了任务栏固定图标，正常转发 |
| `NO-TARGET` | 找不到 WPS 主程序，重新执行一次封锁 |
| `FAIL ... err=` | 转发抛异常，把整行留作排查依据 |

日志位置：`%LOCALAPPDATA%\Kingsoft\wps-guard.log`

---

## `WPS-Autostart-Portable.ps1` 的参数

### 原有参数（v1.x 行为不变）

| 参数 | 含义 |
|---|---|
| 无参数 | 只检测并报告，**不改任何东西** |
| `-Apply` | 执行封锁（结束进程 → 删任务 → 清 Run → 换守卫壳 → 上锁 → 关服务 → 复核） |
| `-Apply -DryRun` | 演练：只打印将要做什么，不落任何改动 |
| `-Restore` | 恢复原装（按 `portable-backup-*` 的 manifest 逆序回退）。v2.0 起：先对目录与两个 `ksolaunch*` 解 DENY → 按 `ksolaunch.real.exe` 正确路径复位 → 与 `originalHash`/`hash-before.csv` 比对 SHA256；有失败项时退出码 **1** |
| `-BackupDir <路径>` | 指定要用哪份备份恢复（默认取最新 `portable-backup-*`） |
| `-SkipKill` | 封锁时跳过「结束 WPS 进程」这一步 |

### v2.0 新增参数

| 参数 | 取值 | 含义 |
|---|---|---|
| `-ProcessMode <off\|all\|keep-sync>` | 三档 | **独立动作**：只安装/切换守护，`off` = 卸载守护。**不需要 `-Apply`**；同时给了 `-Apply` 会被忽略并打印提示（避免误把「关闭自启」一起做了） |
| `-RestoreProcessMode` | 开关 | 卸载守护（= 恢复原状）。单独用时只做这一件事；与 `-Restore` 同用则在恢复最后顺带卸载 |
| `-ProcessModeStatus` | 开关 | 打印守护状态（模式 / 任务 / 守护进程数 / 心跳 / 上次清理） |
| `-BackupList` | 开关 | 列出 `backup-*` 与 `upgrade-backup-*`（序号 / 时间 / 类型 / 进程模式 / 有无升级备份 / 文件数 / 大小 / 目录；按目录名倒序） |
| `-RestoreBackup <path\|latest\|#N>` | 路径 / `latest` / `#N` | 从指定备份恢复。`#N` 是 `-BackupList` 的序号（1 起） |
| `-WithUpgrade` | 开关 | 只能与 `-RestoreBackup` 同用：顺带恢复升级服务器地址 |
| `-AutostartMode <all\|keep-cloud>` | 两档 | 配合 `-Apply`：`all`（默认）全关；`keep-cloud` 保留云同步与云盘自启。**显式给出时会转调主程序 `--kill-autostart`**，主程序缺失才回退到脚本内置流程并按云标记过滤 |
| `-AutostartStatus` | 开关 | 只读：任务数 / 服务 / 守卫壳 / 云标记项（等价 `--autostart-status`） |

调用规则（避免互相干扰）：

- `-ProcessModeStatus` / `-BackupList` / `-RestoreBackup` / `-ProcessMode` 都是**独立动作**，会先处理并退出，不进入封锁/恢复流程（也就不需要先探测 WPS 布局）；
- `-ProcessMode` 与 `-Apply` 互斥：同时出现时只做进程清理，并打印「已忽略 -Apply」的提示；`-Apply` 单独跑的行为与 v1.x 完全一致；
- `-RestoreBackup` 的 `#N` 在 PowerShell 里要加引号（`'#2'`），因为 `#` 是注释符；写裸数字 `2` 也认；
- `-WithUpgrade` 单独出现、`-ProcessMode` 不带 `-Apply`，都会给中文提示并以 **2** 退出。

### 实现方式（重要）

脚本**不做**窗口检测、**不自己判断该杀哪些进程**。所有动作都转调主程序：

```
WpsAutostartKiller.exe --guard-status / --guard-install <mode> --grace=1
                      --guard-uninstall / --guard-once <mode>
WpsAutostartKiller.exe --backup-list / --restore-backup '<dir|latest|#N>' [--with-upgrade]
```

主程序不存在时（比如只拷了脚本），才用 `schtasks` / `taskkill` 等价命令，并且**把每一行命令打印出来**供手工复制。
注意装守护用的是 **XML 方式**（触发器带 `<UserId>`，普通权限即可），不是 `/tr … /sc onlogon`（那种写法非提权必被拒）：

```text
  > # 1) 生成 UTF-16 任务 XML → %LOCALAPPDATA%\Kingsoft\WpsAutostartKiller\guard-task.xml
  > schtasks /create /tn "WpsProcessGuard_YEHY" /xml "...\guard-task.xml" /f
  > Start-Process "..." -ArgumentList "--daemon","--mode=all","--grace=1" -WindowStyle Hidden
```

`-RestoreBackup` 在主程序缺失时**只打印手工步骤并退出码 2**（恢复涉及 ACL / 替身文件 / 任务 / 服务 / 注册表，不在这里另写一套实现）。

---

## `Wps-ProcessGuard.ps1` 的参数

| 参数 | 含义 |
|---|---|
| `-Status` | 打印守护状态。优先 `WpsAutostartKiller.exe --guard-status`；没有主程序就直接问 `WpsProcessGuard.exe --status`；都没有则读任务/进程/状态文件 |
| `-Install` | 安装/切换守护（必须配 `-Mode`），转调 `--guard-install` |
| `-Mode <all\|keep-sync>` | 清理模式：`all` 全清；`keep-sync` 保留 `wpscloudsvr.exe` / `wpscloudlaunch.exe` |
| `-Grace <0-120>` | 宽限期秒数，默认 **1**；`0` = 关窗立即清理（WPS 窗口全消失后等这么久再动手；开机残留清理固定等 `max(grace,5)` 秒，不受影响） |
| `-Trigger <ondemand\|resident>` | 触发方式：`ondemand`（默认，按需：WPS 启动时拉起、清理完退出）；`resident` = 旧常驻。仅 `-Install` 有效 |
| `-Uninstall` | 卸载守护（= 恢复原状），转调 `--guard-uninstall` |
| `-Once` | 立即清一次（必须配 `-Mode`），转调 `WpsProcessGuard.exe --once` 或 `--guard-once` |
| `-DryRun` | 只打印将要执行的命令，不执行 |

- 四个动作**必须选且只能选一个**；`-Install` / `-Once` 缺 `-Mode` 或 `-Mode` 非法、`-Grace` 越界，都会给中文提示并以 **2** 退出。
- 退出码：`0` 成功 / `1` 运行失败 / `2` 参数或环境错误。
- `-Once` 的 `0` / `1` 是**原样透传守护的清理结论**：`0` = 按当前模式已干净（`all` 必须 0 残留；`keep-sync` 允许只剩 cloud-host，输出「清理后残留: 0 个 ✔ 干净（按 keep-sync 保留云服务及其宿主）」），`1` = 有真残留（`[NOT-CLEAN] … leftover=N`）或有进程杀不掉。
- 定位顺序：`dist\WpsProcessGuard.exe` → `%LOCALAPPDATA%\Kingsoft\WpsAutostartKiller\bin\WpsProcessGuard.exe` → 用 `..\src\WpsProcessGuard.cs` 现场 csc 编译（`/target:winexe /platform:anycpu /optimize+ /codepage:65001`）。
- 注册/删除**当前用户自己的**任务**不需要管理员**：`schtasks /create /xml`、`schtasks /delete`、`--guard-install` 在普通权限（Medium 完整性级别）下实测成功。会被拒的只有 `schtasks /create … /tr … /sc onlogon` 这种命令行写法（它生成的是「任意用户登录」触发器），以及手写 XML 时 `<LogonTrigger>` 里漏了 `<UserId>`；脚本生成的就是带 `<UserId>` 的 XML。只有 `Program Files` 全局安装、或组策略禁止当前用户建任务时才需要管理员。

---

## 批量部署思路

```powershell
$machines = @('PC-01','PC-02')
foreach ($m in $machines) {
    Copy-Item .\WPS-Autostart-Portable.ps1 "\\$m\C$\Temp\" -Force
    Invoke-Command -ComputerName $m -ScriptBlock {
        powershell -ExecutionPolicy Bypass -File C:\Temp\WPS-Autostart-Portable.ps1 -Apply
    }
}
```

前提：目标机已开启 PowerShell 远程、你有管理员凭据、WPS 装在能被当前账户改权限的位置（用户级安装最省事）。
