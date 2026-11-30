# WPS Autostart Killer

> 彻底关闭 WPS Office 的开机自启，同时封死升级通道，关掉 WPS 后顺手清掉后台残留进程，并且随时可以完整恢复原装。
> 适用于被「WPS 开机自己弹出来」困扰、在任务管理器启动项 / 安全软件 / 任务计划程序里删了又回来的人。

![platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6)
![runtime](https://img.shields.io/badge/.NET%20Framework-4.0%2B-512BD4)
![lang](https://img.shields.io/badge/C%23%20%2B%20PowerShell-239120)
![license](https://img.shields.io/badge/license-MIT-green)
![version](https://img.shields.io/badge/version-2.0.1-blue)
![ai-generated](https://img.shields.io/badge/AI--generated-yes-orange)

**当前版本：v2.0.1（2026-11-30）。** v2.0.0 带来了**「关闭 WPS 后清理后台进程」**（`all` / `keep-sync` 两档）与**「备份按版本恢复」**；v2.0.1 又做了两项优化：**进程清理守护改为「按需」**（WPS 启动时才拉起、清理完自动退出，不再开机常驻）与**「关闭自启两模式」**（`all` 全关 / `keep-cloud` 保留云同步与云盘自启）。详见 [关闭 WPS 后清理后台进程](#关闭-wps-后清理后台进程)、[关闭自启：all 与 keep-cloud](#关闭自启all-与-keep-cloud) 与 [备份与按版本恢复](#备份与按版本恢复)。


---

## ⚠️ AI 生成声明（请先读这一段）

**本项目由 AI 生成。** 这一点必须说清楚，因为它直接决定你该怎么用它。

| 项目 | 说明 |
|---|---|
| 代码来源 | `src/`、`scripts/` 下的全部代码由 AI 编写（Claude / DeepSeek 系列模型，通过多智能体协作：文档、GUI、独立验收三个角色分工）。 |
| 文档来源 | `docs/` 下的三份文档由 AI 撰写，其中的命令经过语法解析与实机执行验证。 |
| 人工介入 | 需求定义、验收判定、最终取舍由人类负责；AI 负责实现与自测。 |
| 测试环境 | 在一台真实 Windows 10（19041）和windows1122H2家庭中文版（22631.5335）机器上对 **WPS Office 12.1.0.29690（用户级安装）** 做过完整实测，含多次重启验收。 |
| 已验证项 | 见下方 [实测记录](#实测记录)。**未列出的组合不代表可用。** |
| 未验证项 | 其他 WPS 版本、WPS 2019 / 专业版 / 政企版、`Program Files` 全局安装场景、Windows 7 环境。 |

**使用前请你自行审阅代码。** 这个工具会修改文件 ACL、替换可执行文件、改写注册表值——都是侵入性操作。AI 生成的代码可能在你环境里出现作者没预料到的行为，请先看 [从源码构建](#从源码构建) 自己编一份，或者先跑 [命令行探测模式](#先探测再动手) 确认它认得你的安装布局。

**没有担保。** 见 [LICENSE](LICENSE)，MIT 协议，按原样提供。

---

## 目录

- [它解决什么问题](#它解决什么问题)
- [为什么常规办法无效](#为什么常规办法无效)
- [核心思路：五道闸](#核心思路五道闸)
- [两种形态，挑一个](#两种形态挑一个)
- [快速开始](#快速开始)
- [界面说明](#界面说明)
- [关闭自启：all 与 keep-cloud](#关闭自启all-与-keep-cloud)
- [禁用 WPS 升级](#禁用-wps-升级)
- [关闭 WPS 后清理后台进程](#关闭-wps-后清理后台进程)
- [完整可回滚](#完整可回滚)
- [备份与按版本恢复](#备份与按版本恢复)
- [从源码构建](#从源码构建)
- [项目结构](#项目结构)
- [实测记录](#实测记录)
- [已知限制](#已知限制)
- [FAQ](#faq)
- [English Summary](#english-summary)

---

## 它解决什么问题

WPS Office 会在开机后自己启动。你在「任务管理器 → 启动」里找不到它，用火绒/360 的启动项清理也清不掉，在「任务计划程序」里删掉它的任务，过几天又回来了。

本项目解决四件事：

1. **开机不启动 WPS** —— 但桌面 / 开始菜单 / 任务栏固定图标照常能打开，图标也是原来的 WPS 图标
2. **封死升级通道** —— 让它检测不到新版本，不会偷偷升级（可选，手动版与自动版都支持）
3. **关掉 WPS 后不留后台进程** —— 主窗口关掉后 `wps.exe` / `promecefpluginhost.exe` / `wpscloudsvr.exe` 还挂在那里；可选装一个**按需守护**，按 `all`（全清）或 `keep-sync`（保留同步云盘）两档模式清掉（v2.0 起）
4. **随时完整恢复原装** —— 一条命令回到动手前的状态，文件哈希逐字一致；进程清理也可以单独卸载回原状

---

## 为什么常规办法无效

因为 **WPS 的自启根本不在 `Run` 注册表里**。它有三层机制：

### 第 1 层：两条以你自己身份注册的计划任务

```
\WpsUpdateTask_<用户名>        每小时重复
\WpsUpdateLogonTask_<用户名>   登录后延迟 29 分钟
    动作：…\WPS Office\ksolaunch.exe /wpsupdate -from=task -source=task
```

### 第 2 层：更新器会重建任务（决定性证据）

`%APPDATA%\kingsoft\office6\log\update\wpsupdate_<日期>.log` 里的真实记录：

```
13:10:51  kupdate::Execute cmd=[-createtask]        ← 创建计划任务
13:11:31  kupdate::Execute cmd=[-repairtask]        ← "修复"计划任务
13:11:31  I  run repair schd exec success
```

**删多少次，它就用 `-createtask` / `-repairtask` 重建多少次。** 这是它的自愈设计，不是操作失误——所以任何「删条目」的思路在原理上必然失败。

### 第 3 层：安装完自己拉起

```
wps.exe /prometheus /from=autostart_after_install
```

所以「开机后 WPS 自己蹦出来」里，有一半是更新器装完自己打开的，而不是传统意义的启动项。

---

## 核心思路：五道闸

既然删条目无效，那就**在文件系统层面拿走载荷的执行权**，同时用一个「守卫壳」保住图标的可用性。

| 闸 | 目标 | 手段 | 权限 |
|---|---|---|---|
| 闸1 | 两条计划任务 | `schtasks /change /disable` + `/delete` | 管理员（DACL 受限时必需） |
| 闸2 | `wpscloudsvr` 服务 | `sc config ... start= disabled` | 管理员（**`keep-cloud` 模式跳过此闸**） |
| 闸3 | 4 个更新/自启载荷 | `icacls /deny` 精确权限位 | 本人账户即可（用户级安装） |
| 闸4 | 根目录 `ksolaunch.exe` 这个共用入口 | 换成自编译守卫壳 | 本人账户即可 |
| 闸5 | 升级检测的三处服务器地址 | 注册表改指向 `127.0.0.1:9` | 本人账户即可 |

### 闸4：守卫壳是什么

WPS 主图标和计划任务**共用同一个** `%LOCALAPPDATA%\Kingsoft\WPS Office\ksolaunch.exe`。直接禁执行会把图标一起废掉，所以把它换成一个自编译的小程序：

- 参数经过 **token 精确匹配**，命中 `wpsupdate` / `createtask` / `repairtask` / `from=task` / `source=task`，或任意 token 含 `autostart` → **静默退出**
- 其余参数（包括点图标的 `/prometheus /fromksolaunch /from=startmenu`）→ **转发给 `office6\wpsoffice.exe`**，正常打开
- 每次调用写日志到 `%LOCALAPPDATA%\Kingsoft\wps-guard.log`

### 四个踩过的坑（也是本项目的判定依据）

| # | 坑 | 正确做法 |
|---|---|---|
| 1 | `icacls` 简写 `W` 是泛型写权限，会连带拒绝 `READ_CONTROL`，导致文件读不了、WPS 起不来 | 只用精确权限位 `(X,WD,AD,WEA,WA,DE)` |
| 2 | 用「子串包含」判断命令行参数会误伤：`/prometheus` 是正常启动标志；`from=task` 是 `from=taskbar` 的子串 | 切分参数、去掉前导 `-`/`/`、逐 token 精确比对 |
| 3 | 换掉入口 exe 后图标变成默认程序图标（快捷方式图标取自目标 exe 资源） | 编译时加 `/win32icon:`，图标从原版 exe 提取 |
| 4 | 替换前不解除 DENY，重命名直接 `Access is denied` | 先 `icacls /remove:d`，改完再重新上锁 |

---

## 两种形态，挑一个

| 形态 | 目录 | 适合谁 |
|---|---|---|
| **手动配置版** | [`docs/手动操作手册.md`](docs/手动操作手册.md) | 想完全掌控每一步、需要留审计记录、要给别的机器照着做、或想搞懂原理 |
| **自动版 GUI** | [`dist/WpsAutostartKiller.exe`](dist/WpsAutostartKiller.exe) | 只想点几下完事 |
| **命令行脚本版** | [`scripts/`](scripts/) | 批量部署、无人值守、或想一条命令装/卸「进程清理守护」 |

三者做的是同一件事、用同一套判定口径（同样的 ACL 权限位、同样的参数拦截集合、同样的升级地址改写）。可以先用自动版跑通，再拿手册核对它到底改了什么。

v2.0 起**两种形态都能用进程清理**：GUI 点「进程清理…」，脚本用 `WPS-Autostart-Portable.ps1 -ProcessMode all` 或 `Wps-ProcessGuard.ps1 -Install -Mode all`（`-ProcessMode` 是独立动作，**不需要也不接受**与 `-Apply` 组合；给了 `-Apply` 会被忽略并提示）。它们装的是**同一个** `WpsProcessGuard.exe`、**同一条**计划任务 `WpsProcessGuard_<用户名>`、**同一个**状态目录 `%LOCALAPPDATA%\Kingsoft\WpsAutostartKiller` —— 也就是说，GUI 装的守护脚本能查、脚本装的 GUI 能改，两边完全互通。

---

## 快速开始

### 自动版

```
双击 dist\WpsAutostartKiller.exe
   → 点「检测」      确认它认出了你的 WPS 版本目录
   → 点「备份」      生成 backup-<时间戳> 目录（务必保留）
   → 想关开机自启：点「关闭自启」→ 选 `关闭全部` 或 `保留云同步与云盘`（v2.0.1）
   → 想封升级通道：点「禁用升级」
   → 想关掉 WPS 后不留后台进程：点「进程清理…」→ 选一档 → 应用（v2.0 起；默认按需触发）
   → 两个都想做：各点一次，互相独立，顺序随意
   → 重启电脑，观察开机后 WPS 有没有自己出来
```

程序启动时会自动检测，**不会**在你点按钮之前做任何修改。危险操作都有二次确认。

### 手动版

打开 [`docs/手动操作手册.md`](docs/手动操作手册.md)，从「第 0 章 · 5 分钟速查表」开始照着敲。每一步都写了：做什么 / 预期输出 / 失败怎么办 / 怎么回退。进程清理与按版本恢复在**第 13、14 章**。

只想用命令行管进程清理（不碰自启/升级）：

```powershell
cd scripts
powershell -ExecutionPolicy Bypass -File .\Wps-ProcessGuard.ps1 -Status
powershell -ExecutionPolicy Bypass -File .\Wps-ProcessGuard.ps1 -Install -Mode all        # 全清
powershell -ExecutionPolicy Bypass -File .\Wps-ProcessGuard.ps1 -Install -Mode keep-sync  # 保留同步云盘
powershell -ExecutionPolicy Bypass -File .\Wps-ProcessGuard.ps1 -Once -Mode all           # 立即清一次
powershell -ExecutionPolicy Bypass -File .\Wps-ProcessGuard.ps1 -Uninstall                # 恢复原状
```

### 先探测，再动手

不想装任何东西、只想看看它是否认得你的环境：

```powershell
cd scripts
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1
```

只读探测，输出：版本目录 / 安装根 / 用户级还是全局 / `wtoolex` 在不在 / 发现哪几条计划任务 / 哪个服务。**不改任何东西。**

确认无误后再执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -Apply -DryRun   # 演练
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -Apply           # 真执行
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -Restore         # 回滚

powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -ProcessMode all       # 只装/切守护（不做封锁）
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -RestoreProcessMode    # 只卸守护
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -BackupList            # 列备份
powershell -ExecutionPolicy Bypass -File .\WPS-Autostart-Portable.ps1 -RestoreBackup latest   # 按版本恢复
```

> `-ProcessMode` 与 `-Apply` 是两件事：想「封锁 + 装守护」请分两步跑（先 `-Apply`，再 `-ProcessMode all`）。同时给两个参数时脚本只做进程清理，并打印一行提示。

---

## 界面说明

![界面截图](assets/screenshot.png)

- **顶部**：探测结果（版本目录、安装根、安装类型、管理员状态）
- **状态区**：8 行状态灯 —— 计划任务数 / `wpscloudsvr` / 文件锁 / 目录锁 / 主入口 / WPS 进程数 / 升级通道 / **进程清理**
- **按钮**：9 个，分两行 —— 第 1 行 检测 · 备份 · 关闭自启 · 恢复原装；第 2 行 禁用升级 · 恢复升级 · **进程清理…** · **备份管理…** · 打开日志目录
- **底部**：带时间戳的实时日志

「进程清理」行只在装了守护时才有内容。v2.0.1 起按**触发方式**显示不同文案：

| 显示 | 含义 |
|---|---|
| `未启用`（灰） | 没装守护，或 `mode=off` |
| `按需守护 · 待 WPS 启动`（绿） | `trigger=ondemand`，当前没有守护实例在跑（WPS 没开，正常） |
| `按需守护 · 正在监控 WPS`（绿） | `trigger=ondemand` 且有新鲜心跳（WPS 开着，守护在监控） |
| `常驻守护 · 运行中`（绿） | `trigger=resident`（旧行为）且进程在 |
| `已配置 · 守护未运行`（红） | 配置在，但按需/常驻都没跑起来 |

有过清理记录时后面还会追加 `上次清理 hh:mm:ss`。

非管理员时顶部会显示黄条并提供「以管理员重启」。用户级安装（`%LOCALAPPDATA%`）普通权限即可完成绝大部分操作；`Program Files` 全局安装必须管理员。

---

## 关闭自启：all 与 keep-cloud

> v2.0.1 起，「关闭自启」不再是单一动作，而是两种模式。两种模式都能用「恢复原装」完整回退，恢复逻辑完全一样。

| | `all`（关闭全部，默认） | `keep-cloud`（保留云同步与云盘） |
|---|---|---|
| WPS 计划任务（更新 / 登录自启） | 禁用 + 删除 | 禁用 + 删除（云标记任务保留） |
| `Run` / `RunOnce` 里的 WPS 项 | 全部清理 | 只清非云项；名称或命令含云标记的保留 |
| 主入口 `ksolaunch.exe` | 换成守卫壳（图标照用） | 同左 |
| 更新器 / 载荷 ACL | 锁死 | 同左 |
| `wpscloudsvr` 服务 | 设 `Disabled` 并停止 | **完全不动**（启动类型与运行状态保持原样） |
| `%LOCALAPPDATA%\Kingsoft\WPS Cloud Files\update` 目录锁 | 加锁（挡住云组件自更新） | **不加锁** |
| 应用时结束的进程 | 含 `wpscloudsvr.exe` / `wpscloudlaunch.exe` | **保留**这两个进程 |

**云标记**（大小写不敏感，任务是「名称 + 动作路径」、Run 项是「值名 + 值内容」、进程看名字，命中任一即算云相关）：

```
wpscloud, wpscloudsvr, wpscloudlaunch, wps cloud, cloudfiles,
qing, kdocs, 金山文档, 云盘, 云同步
```

**怎么选**：

- 只用本地 Office、想让 WPS 彻底安静 → `all`（默认）。
- 还在用**云文档 / 云盘**，不希望关自启把同步也弄失效 → `keep-cloud`。代价是：云组件仍可自行升级（`WPS Cloud Files\update` 没锁），`wpscloudsvr` 服务也可能随开机启动。

**怎么执行**：

```powershell
dist\WpsAutostartKiller.exe --autostart-status                  # 只读：看当前任务/服务/守卫壳/云标记项
dist\WpsAutostartKiller.exe --kill-autostart all                # 关闭全部（= GUI 默认）
dist\WpsAutostartKiller.exe --kill-autostart keep-cloud         # 保留云同步与云盘

cd scripts
.\WPS-Autostart-Portable.ps1 -AutostartStatus                    # 只读状态
.\WPS-Autostart-Portable.ps1 -Apply -AutostartMode all           # 显式指定模式（转调 --kill-autostart）
.\WPS-Autostart-Portable.ps1 -Apply -AutostartMode keep-cloud
```

> GUI 里点「关闭自启」会先弹一个对话框让你二选一；日志开头会打印 `自启模式：all|keep-cloud`。
> 备份 manifest 新增 `autostartMode` 字段记录这次用的是哪一档；恢复时日志会回显它（不影响恢复动作）。

---
## 禁用 WPS 升级

WPS 的升级检测是三步链路：

```
更新器读 HKCU\SOFTWARE\Kingsoft\Office\6.0\Common\UpdateSvr
      → POST 一个 XML（带当前 version / productid / buildid）
      → 服务器回版本清单，比较后提示"发现新版本"
```

**把第 1 步的服务器地址改成本机黑洞，第 2 步就永远失败。**

```
原值：
  UpdateSvr    = http://update.wps.cn/updateserver/update;http://update2.wps.cn/updateserver/update
  UpdateSecSvr = https://update.wps.cn/updateserver/update;https://update2.wps.cn/updateserver/update
  NotifySvr    = http://notify.wps.cn/notifyserver/notify

改为：
  UpdateSvr    = http://127.0.0.1:9/updateserver/update
  UpdateSecSvr = https://127.0.0.1:9/updateserver/update
  NotifySvr    = http://127.0.0.1:9/notifyserver/notify
```

**为什么是 `127.0.0.1:9`**：9 是 discard 端口，本机没有程序监听，连接会被**立即 RST 重置**。换成不存在的域名会等 DNS 超时，WPS 每次启动卡十几秒；换成黑洞 IP 会等 TCP 超时，卡更久。回环地址不产生任何外网流量。

### 升级状态的三态判定

| 状态 | 条件 | 含义 |
|---|---|---|
| **已禁用** | 三个值全部指向 `127.0.0.1:9` | 闸5 生效 |
| **正常** | 三个值全是 `wps.cn` 原值 | 没做，或已还原 |
| **未知** | 只有一部分被改 / 值缺失 | 改到一半或被部分重置，需补齐 |

> **判定陷阱**：`updateinfo\cacheStatusInfo\wpsUpdateStatus = UpdateError` 在闸3 在位时**恒为 `UpdateError`**（更新器根本跑不起来），它证明的是闸3 生效，**不足以证明闸5 生效**。要验闸5，看更新日志最后写入时间是否停止前进，或按手册 12.5 判定 B 做一次解耦验证。

---

## 关闭 WPS 后清理后台进程

> v2.0 新增，**独立可选功能**。它不改任何 WPS 文件、不改注册表、不动服务，装的是一个本机定时守护，卸载即恢复原状。
> 完整原理与排障见 [`docs/进程清理模式.md`](docs/进程清理模式.md)；逐条命令见手册**第 13 章**。

### 现象

WPS 主窗口关掉（托盘也退出了）之后，任务管理器里还留着：

```
wps.exe × 2
promecefpluginhost.exe × 2
wpscloudsvr.exe × 1        ← 属主是当前用户，普通权限就能结束
```

它们不占界面，但吃内存、占文件锁，有的还会在后台联网。注意这些都是**用户态进程**，不是服务：实测机上 `wpscloudsvr` **服务**一直是 `Manual/Stopped`，本方案完全不碰服务启动类型。

### 两种模式

| 模式 | 行为 | 会结束 | 会保留 |
|---|---|---|---|
| `off`（默认） | 不启用 | — | 全部 |
| `all` 全清 | 关掉 WPS 后结束**全部** WPS 相关进程 | 编辑器 + 周边 + 更新器 + 云同步 | 无 |
| `keep-sync` 保留同步与云盘 | 只结束编辑器与周边进程 | 编辑器 + 周边 + 更新器 | `wpscloudsvr.exe`、`wpscloudlaunch.exe`，以及它们**拉起/派生**的宿主进程 |

> `keep-sync` 下如果还剩着 `wps.exe` / `promecefpluginhost.exe`，先别急着当成「漏杀」：守护会顺着**父进程链**（Toolhelp32 的 ParentProcessId）往上查，只要链上命中被保留的云服务，整枝都按 **cloud-host** 放行，并在日志里写
> `[KEEP] wps#5260 的祖先链上有保留的云服务，判定为 cloud-host，不再追杀`，`kept` 里记成 `wps#5260(cloud-host@p1)`。
> 这就是「同步/云盘服务的一部分」，不是残留。`all` 模式没有这个概念，云服务先被杀，宿主也就不成立了。

进程名单（先按**安装路径前缀**认领，读不到路径才退回按名字）：

| 类别 | 进程名（不含 `.exe`） |
|---|---|
| 编辑器 | `wps` `et` `wpp` `wpspdf` `wpsoffice` `wpscenter` `wpslingxi` |
| 周边 | `promecefpluginhost` `ksomisc` `pintaskbar` `photolaunch` `wpscli` `kwpsconvert` `transerr` `kcrashdumper` `ksystemsharehost` `wpsaidraftcli` `kvpet` `kvpins` `wpsnotify` `kwinappinstaller` `updatepolicy` |
| 更新器 | `ksolaunch` `wpsupdate` `updateself` |
| 云同步 | `wpscloudsvr` `wpscloudlaunch` |

**为什么按路径判定**：同名进程可能来自别的软件，甚至来自另一份 WPS。守护只认「可执行文件路径落在 WPS 安装根之下」的进程；路径读不到（权限不足、进程刚退出）才退回同名判定，并在日志里记 `path=unknown`。同时**永远排除**守护自己、`explorer`、`conhost`、`WpsProcessGuard`、`WpsAutostartKiller`，以及状态目录 `%LOCALAPPDATA%\Kingsoft\WpsAutostartKiller` 与 `%TEMP%` 下的任何东西。

### 「WPS 是否开着」怎么判

不看你是不是点了关闭按钮，看**窗口还活着没有**：

- 枚举顶层窗口，只认 `IsWindowVisible = true` 的；
- 归属进程必须是 WPS 进程（同上判定）；
- 排除输入法 / 托盘 / 系统壳等噪声窗口类（`IME`、`#32768`、`Shell_TrayWnd`、`Progman` 等）；
- 窗口面积 ≥ 200×120，或类名是 **`OpusApp`**（WPS 主窗口类名，无条件算）。

推论：**最小化算「开着」**（`IsWindowVisible` 仍为 true）；点了托盘「退出」、窗口全没了才算「关了」——后者正是要清的场景。

### 1 秒宽限期与多轮补杀

窗口全部消失后不立刻动手，先等 `grace`（默认 **1 秒**，可调 **0–120 秒**；**`0` = 关窗立即清理**）：

- 这 1 秒是给「关闭 → 保存 → 退出」留的最后一点缓冲，避免你关一个窗口又马上开另一个时被误杀；想要更快就设 `0`，想更稳就调到 5–8 秒；
- 真清理之后有 **20 秒冷却** —— 同一次 UI 关闭不会被重复触发清理；
- 一轮杀不完就接着追：**最多 3 轮，每轮间隔 500 ms，每轮重新枚举且只处理「没试过的 PID」**（也就是只追新冒出来的，不重复折腾同一个）；
- 守护**刚启动**时如果 WPS 本来就没开，会在 `max(grace,5)`（grace 默认 1 时即 **5 秒**）后做一次「开机残留清理」，把上次关机前留下的进程带走 —— **这条和关窗清理不是一回事**，别指望把宽限设成 0 就能让它立刻清开机残留。

**清理顺序**：**云服务（`wpscloudsvr` / `wpscloudlaunch`）→ 编辑器 → 周边 → 更新器**（`updatepolicy` 属**周边**组，随周边一起清，顺序差别不影响结果）。先动云服务是因为它会自己拉起隐藏宿主，顺序反了就会出现「刚杀完编辑器，云服务又把 `wps.exe` 拉回来」的拉锯。

### 守护什么时候在跑（v2.0.1：按需）

v2.0.1 起默认**按需**（`trigger=ondemand`），不再开机常驻：

| 时刻 | 守护状态 |
|---|---|
| WPS 没开、也没到轮询点 | **没有常驻进程**（任务里可能偶见 <1s 的实例，正常） |
| 你点图标启动 WPS（装过「关闭自启」，`ksolaunch.exe` 是守卫壳） | 守卫壳在转发前**立即**拉起 `WpsProcessGuard.exe --auto`（通常 1–3 秒内可见） |
| 到轮询点（计划任务，**最小 1 分钟**一次） | 任务拉起 `--auto`：WPS 没开 → 毫秒级退出；开着 → 进入监控 |
| WPS 开着 | 守护常驻监控（1 秒 tick），这就是要它干活的时候 |
| 关掉 WPS 且过了宽限期 | 清理（最多 3 轮 / 500 ms）→ 写 `phase=exited` → **自动退出** |

**两条通道的取舍（别当成「绝对即时」）**：

- 装了「关闭自启」→ `ksolaunch.exe` 是守卫壳 → 点图标启动会**立即**拉起守护；
- **没装守卫壳**（或直接用 `wps.exe` / 文件关联启动）→ 只能靠**每分钟**轮询：短会话（启动不到 1 分钟就关掉）最坏要等约 **60 秒**才补清，日志里是 `reason=residual-on-demand`。

> `--trigger=resident` 可装回 v2.0.0 的常驻行为（`--daemon`，一直 tick）—— 兼容用，不推荐。
> 单实例互斥体 `Local\WpsAutostartKiller.Guard`：已有实例在管时，新的 `--auto` 直接退出 0。

### 装 / 查 / 卸

**GUI**：点「进程清理…」→ 三选一（不启用 / 全清 / 保留同步与云盘）→ 设宽限期 → 「应用」。v2.0.1 起对话框里还有一行**高级选项**「常驻模式（旧行为，不推荐）」，勾上等于 --trigger=resident；默认不勾 = 按需。对话框另有「立即清理一次」「卸载守护」「查看日志」。

**命令行**：

```powershell
dist\WpsAutostartKiller.exe --guard-status                        # 看状态
dist\WpsAutostartKiller.exe --guard-install all --grace=1          # 装 / 切成全清
dist\WpsAutostartKiller.exe --guard-install keep-sync --grace=1    # 装 / 切成保留同步
dist\WpsAutostartKiller.exe --guard-install all --grace=1 --trigger=resident   # 装回常驻（不推荐）
dist\WpsAutostartKiller.exe --guard-once all                       # 立即清一次（不装守护）
dist\WpsAutostartKiller.exe --guard-uninstall                      # 卸载（= 恢复原状）
```

**脚本**（与 GUI 同一套任务名 / 状态目录，互通）：

```powershell
cd scripts
.\Wps-ProcessGuard.ps1 -Status
.\Wps-ProcessGuard.ps1 -Install -Mode all
.\Wps-ProcessGuard.ps1 -Install -Mode keep-sync -Grace 12
.\Wps-ProcessGuard.ps1 -Once -Mode all
.\Wps-ProcessGuard.ps1 -Uninstall

# -ProcessMode 是独立动作：只做进程清理，不碰「关闭自启」
.\WPS-Autostart-Portable.ps1 -ProcessMode all
.\WPS-Autostart-Portable.ps1 -RestoreProcessMode        # 只卸守护（= 恢复原状）
```

> 想「封锁 + 装守护」分两步：`-Apply` 跑完再 `-ProcessMode all`。同时给 `-ProcessMode` 和 `-Apply` 时，脚本只做进程清理并打印提示（v2.0 收尾时按 QA 反馈改的语义，避免只想装守护却把自启也封了）。

> 主程序装守护时会先用 `dist\WpsProcessGuard.exe`（必须与主程序同目录）；没有则尝试用 `..\src\WpsProcessGuard.cs` 现场编译；两样都没有会给出明确指引（跑 `src\build.cmd`）。脚本同样先找 dist、再找 `%LOCALAPPDATA%\Kingsoft\WpsAutostartKiller\bin`、最后才编译。

### 计划任务、路径与日志

| 项 | 值 |
|---|---|
| 计划任务名 | `WpsProcessGuard_<用户名>`（不加前导 `\`，如 `WpsProcessGuard_YEHY`） |
| 触发方式 | `ondemand`（默认，按需）/ `resident`（常驻，旧行为）；见下面「守护什么时候在跑」 |
| 触发器 | `ondemand`：登录后延迟 15 秒 **+ 每 1 分钟**；`resident`：只有登录触发 |
| 任务动作 | `ondemand`：`WpsProcessGuard.exe --auto`；`resident`：`--daemon` |
| 任务设置 | `ExecutionTimeLimit=PT0S`（不限时长）、`MultipleInstancesPolicy=IgnoreNew`、失败重试 3 次 |
| 状态目录 | `%LOCALAPPDATA%\Kingsoft\WpsAutostartKiller\` |
| 守护程序 | `…\WpsAutostartKiller\bin\WpsProcessGuard.exe` |
| 安装配置 | `…\guard.json`（`mode` / `graceSeconds` / `trigger` / `taskName` / `installedAt` / `guardExe` / `version`） |
| 心跳状态 | `…\guard-state.json`（pid、uiAlive、`phase`=monitoring/cleaning/exited、上次清理时间/原因/数量/名单、`lastExitAt` / `lastExitReason`） |
| 运行日志 | `…\guard.log`（超过 1 MB 轮转为 `guard.log.1`） |
| 任务 XML 留档 | `…\guard-task.xml` |

`guard.log` 一行一轮，字段固定，方便 grep（下面这段是真实输出格式，PID 每台机器不同）：

```
2026-11-29 19:30:44 [CLEAN] mode=all reason=once pass=1 killed=3 gone=2 [wpscloudsvr#8208;wps#5260;wps#9104] kept=[] gone=[promecefpluginhost#4744;promecefpluginhost#6924] failed=[]
2026-11-29 19:30:45 [DONE] reason=once clean
2026-11-29 19:30:45 [SUM] mode=all reason=once passes=3 killed=3 gone=2 kept=0 failed=0
```

- `reason` 只有三个值：`ui-closed`（窗口关掉后触发）、`startup-residual`（守护刚起来清开机残留）、`once`（手工「立即清理一次」/`--guard-once`）；
- `pass=` 第几轮（最多 3 轮，每轮 500 ms，只追新出现的 PID）；
- `killed=` 本轮结束成功数，`gone=` 本轮枚举到但**已自行退出**（不用动手）的数量，`failed=` 杀不掉的；
- `[DONE] reason=… clean` 干净收工；`[DONE] reason=… clean（cloud-host 保留项除外）` 是 keep-sync 下只剩云服务宿主；`[NOT-CLEAN] reason=… leftover=N` 表示还有真残留；
- `[SUM] … passes= killed= gone= kept= failed=` 一次清理的总账；
- `[KEEP] wps#5260 的祖先链上有保留的云服务，判定为 cloud-host，不再追杀` —— keep-sync 下被放行的宿主进程；
- `[SKIP] reason=… no target` 当前没有目标，正常现象。

**keep-sync 的「干净」口径**：只剩 cloud-host 时输出 `清理后残留: 0 个   ✔ 干净（按 keep-sync 保留云服务及其宿主）`，**退出码 0**；`all` 模式必须真的 0 残留才算干净。`--guard-once` / `--once` 只在**真残留或真失败**时返回 1。

### 怎么恢复原状

**判定标准三条**：计划任务不存在 + 守护进程数 0 + `guard.json` 不存在（手册 13.7 有逐条命令）。

```powershell
dist\WpsAutostartKiller.exe --guard-uninstall
# 或
scripts\Wps-ProcessGuard.ps1 -Uninstall
```

卸载做四件事：结束守护进程 → `schtasks /end` + `/delete` 删任务 → 删除 `guard.json`、`guard-state.json` → **保留** `guard.log`（审计）与 `bin\WpsProcessGuard.exe`（下次装免复制）。

> 这个功能从一开始就没碰 WPS 的任何文件与注册表，所以**「恢复原状」= 卸载守护**，不需要跑「恢复原装」。反过来，跑「恢复原装」也不会顺手把守护卸掉——两件事分开管。

### 已知限制

1. **`/tr … /sc onlogon` 这种写法会被拒，但装守护本身不需要管理员。** 普通权限（Medium 完整性级别）下 `schtasks /create /xml`（登录触发器里带 `<UserId>` 当前用户）与 `schtasks /delete` 都实测成功；被拒的是 `schtasks /create … /tr … /sc onlogon` —— 它生成的是「任意用户登录」触发器。程序与脚本一律走 XML 方式，所以用户级安装直接装即可；只有 `Program Files` 全局安装、或组策略禁止当前用户建任务时才需要管理员。
2. **`keep-sync` 保的是进程，不是服务。** 本方案不改 `wpscloudsvr` 服务的启动类型；如果你之前为了关自启把服务设成了 `Disabled`，同步功能本身仍然不可用。
3. **以管理员身份运行的 WPS 不受约束。** 守护以当前用户身份运行，结束不了提权进程。
4. **卸载不会自动清残留进程。** 需要的话先 `--guard-once all` 再卸载。
5. **`keep-sync` 下还留着 `wps.exe` 不代表漏杀。** 那是云服务拉起的宿主，按父进程链整枝保留（日志里是 `[KEEP] … cloud-host`，`kept` 记成 `wps#5260(cloud-host@p1)`）；要一个不留就用 `all`。
6. **未装守卫壳时最坏 ~60 秒才补清（v2.0.1）。** 轮询粒度受 Task Scheduler 限制（最小 1 分钟）：没装「关闭自启」/ 直接用 `wps.exe` 启动的机器，短会话要等下一轮；装了守卫壳的点图标启动是立即拉起。UI 关掉后还要等宽限期（默认 1 秒，可设 0）。
7. **按需 ≠ 永不在后台。** WPS 开着时守护就在跑（这是它的工作状态），关掉并清完才退出。

---

## 完整可回滚

两个功能**分开回滚**，互不影响：

| 想撤销 | 自动版 | 手动版 |
|---|---|---|
| 只恢复升级 | 点「恢复升级」 | 手册第 12 章 · 12.6 |
| 只恢复自启 | 点「恢复原装」 | 手册第 9 章 · 五步 |
| 两个都恢复 | 先「恢复升级」再「恢复原装」 | 两章分别执行 |

回滚后的复核判据：

- `ksolaunch.exe` 的 SHA256 与备份里的原始值**逐字一致**
- 两个计划任务重新注册成功且状态为 `Ready`
- `wpscloudsvr` 服务恢复 `Manual`
- 三个升级地址回到 `wps.cn` 多地址原串

### 备份与防污染

备份目录 `backup-<时间戳>\` **累加不覆盖**，每次点击生成独立目录。内容包括：

```
acl-before.txt             每个对象的 ACL 现状
hash-before.csv            5 个载荷文件的 SHA256
HKCU-Kingsoft.reg          注册表整键导出（约 11.5 MB）
service-before.txt         服务原启动状态
manifest.json              总账本（含 upgradeValues / fileRecords / runValues / processGuard）
upgrade-before.json        三个升级服务器原值（含分号多地址原串）
process-guard-before.json  进程清理状态快照（v2.0 新增，未装守护时也写一份 off）
```

**防止「备份被写坏」的三道保护**：

1. 重复点「禁用升级」是**幂等**的 —— 已处于禁用状态时直接跳过，不写注册表也不动备份
2. 已有**干净**备份时**不覆盖**，新快照另存为 `upgrade-before-<时间戳>.json`
3. 恢复时**跳过**任何 `originalValue` 含 `127.0.0.1` 的备份文件，自动往下一级找；写回前还有一道断言拒绝把黑洞值写进注册表

---

## 备份与按版本恢复

> v2.0 新增。以前「恢复原装」只认**最新**那份备份；现在可以挑**任意一份** `backup-*` 回滚，方便「我昨天改了升级、今天想回到前三天的状态」这种操作。

### 备份目录里多了什么

`backup-<时间戳>\manifest.json` 新增一个对象数组字段 `processGuard`，记录备份那一刻的进程清理状态：

```json
"processGuard": [
  {"installedAtBackup":"false","modeAtBackup":"off","taskName":"WpsProcessGuard_YEHY",
   "taskExistedBefore":"false","guardExePath":"…","configPath":"…","graceSeconds":"8","version":"2.0.0"}
]
```

同时目录里多一份人类可读的 `process-guard-before.json`（内容同上）。`modeAtBackup` 缺省是 `off`，`graceSeconds` 缺省 `8`。

`--backup-only` 的字段检查表也把 `processGuard` 加进去了，所以：

```powershell
dist\WpsAutostartKiller.exe --backup-only
```

会明确告诉你这份备份有没有记到进程清理状态。

### GUI：备份管理

点「备份管理…」打开一个列表：**序号 / 时间 / 类型 / 进程模式 / 升级备份 / 文件数 / 目录**。

- 类型 `full` = 完整备份（`backup-*`），`upgrade` = 只备了升级地址的轻量备份（`upgrade-backup-*`）；
- 「从此备份恢复」= 以该份 manifest 为准完整回滚（等价于「恢复原装」但用的是你选的那份，不是最新那份）；
- 下面有个复选框「同时恢复升级服务器地址」，**默认不勾**——勾上才顺带回写 `upgradeValues` 里的三个地址；
- 恢复前会二次确认；恢复过程实时打到主窗口日志；完成后列表自动刷新。

恢复流程在原有 1～5 步之后多两步：

```
6. 进程清理状态 —— 备份时是 off 就卸载守护回到未启用；备份时是 all/keep-sync 就按记录的模式与宽限期重新装
7. 升级服务器地址 —— 只有勾了「同时恢复」才写，否则日志写明「未勾选，跳过」
```

旧格式备份（manifest 里没有 `processGuard` / `upgradeValues`）**不会报错**：日志写「该备份未记录进程清理状态（旧版备份），跳过」，其余步骤照常。

### CLI：列备份 / 按版本恢复

```powershell
dist\WpsAutostartKiller.exe --backup-list
dist\WpsAutostartKiller.exe --manifest-check latest          # 先体检这份备份的路径是否完好
dist\WpsAutostartKiller.exe --restore-backup latest
dist\WpsAutostartKiller.exe --restore-backup '#2' --with-upgrade
dist\WpsAutostartKiller.exe --restore-backup "C:\path\to\backup-20261127-183000"
```

`--backup-list` 实际输出形如（本机实测格式）：

```text
=== WpsAutostartKiller --backup-list ===
时间   : 2026-11-29 19:23:09
目录   : C:\...\dist

共 2 份（新 → 旧）

  序号  时间                   类型      进程模式        升级       文件数  大小         目录
   1  2026-11-27 19:05:39  upgrade  -           有          1  133 B      C:\...\upgrade-backup-20261127-190539
   2  2026-11-29 19:00:00  full     all         有          2  566 B      C:\...\backup-20261129-190000

恢复命令：WpsAutostartKiller.exe --restore-backup #序号 [--with-upgrade]
输出已落盘: C:\...\dist\backup-list-20261129-192309.log
```

> 排序口径是**目录名倒序**，所以 `upgrade-backup-*` 会排在 `backup-*` 前面，看起来不完全是时间顺序 —— 序号以这张表为准，不要自己按时间猜。

| 参数 | 行为 | 退出码 |
|---|---|---|
| `--backup-list` | 列出 `backup-*` 与 `upgrade-backup-*`：序号 / 时间 / 类型 / 进程模式 / 有无升级备份 / 文件数 / 大小 / 目录 | 0 |
| `--manifest-check <dir\|latest\|#N>` | 解析 manifest 并检查 `taskXmls` / `files` / `dirs` 是否真实存在；路径里混进 TAB/LF/CR 会直接告警。**只读**，恢复前先跑它 | 0 / 1 |
| `--restore-backup <dir\|latest\|#N>` | 从指定备份恢复。`#N` = `--backup-list` 里的序号（1 起）；`latest` = 最新 `backup-*`；其余按路径 | 0 / 1 |

**恢复的退出码语义（v2.0 收尾时改为结构化判定）**：

| 退出码 | 含义 |
|---|---|
| `0` | **无硬失败**。允许带**权限告警**：比如两条 WPS 任务的 DACL 只给普通用户读权限，重建会被拒并记 `WARN: 重建 … 被拒绝（DACL 限制，需要管理员）`，此时 `共重建 0 条任务，权限被拒 N 条（需管理员）`，但 **rc 仍为 0**（结论行写「恢复完成，有 N 项告警（权限现实，不影响退出码）」） |
| `1` | **有硬失败**：文件没还原、哈希不一致、manifest 读不出、备份目录不存在等 |

> 判「干净」不能只看 `共重建 0 条任务` 这一行 —— 后面必须跟「权限被拒 N 条（需管理员）」才是权限问题；没有这句又确实是 0 条，才说明备份里的任务 XML 有问题（先用 `--manifest-check` 查 `taskXmls` 的 `exists`）。
> 想在非管理员会话下真正把两条任务建回去，用管理员窗口重跑同一条命令即可。

> `#N` 在 PowerShell 里**必须加引号**（`'#2'`），因为 `#` 是注释符。写成裸数字 `2` 也算序号。

脚本侧同一套语义（内部就是转调上面两条命令）：

```powershell
cd scripts
.\WPS-Autostart-Portable.ps1 -BackupList
.\WPS-Autostart-Portable.ps1 -RestoreBackup latest
.\WPS-Autostart-Portable.ps1 -RestoreBackup '#2' -WithUpgrade
```

`--backup-list` / `--restore-backup` 的输出同时落盘到 exe 同目录的 `<参数名>-<时间戳>.log`，便于事后核对。

---

## 从源码构建

只依赖 Windows 自带的 .NET Framework 编译器，**不需要 Visual Studio、NuGet、Node**。

```cmd
cd src
build.cmd
```

`build.cmd` 会产出**两个** exe 并刷新校验值：

```
dist\WpsAutostartKiller.exe    主程序（WpsAutostartKiller.cs + ProcessGuard.cs + UiExtras.cs）
dist\WpsProcessGuard.exe       进程清理守护（WpsProcessGuard.cs，独立 winexe，只依赖 System/System.Core）
dist\SHA256SUMS.txt            两个 exe 的 SHA256
```

手动编译（v2.0 是两条命令）：

```cmd
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe ^
  /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll /r:System.ServiceProcess.dll ^
  /win32icon:..\assets\wps.ico ^
  /out:..\dist\WpsAutostartKiller.exe WpsAutostartKiller.cs ProcessGuard.cs UiExtras.cs

%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe ^
  /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /r:System.dll /r:System.Core.dll ^
  /out:..\dist\WpsProcessGuard.exe WpsProcessGuard.cs
```

自检（无窗口，只读）：

```cmd
dist\WpsAutostartKiller.exe --selftest
```

命令行参数（v1.5 原有 + v2.0 新增 6 个）：

| 参数 | 作用 | 退出码 |
|---|---|---|
| `--selftest` | 探测 + 状态，只读，打印后退出 | 0 |
| `--backup-only` | 只跑备份流程，不杀进程、不改 ACL、不动服务 | 0 |
| `--upgrade-state` | 只看升级通道三态 | 0 |
| `--upgrade-disable` / `--upgrade-restore` | 禁用 / 恢复升级（幂等） | 0 / 1 |
| `--upgrade-test` | 改 → 读回 → 立刻还原 → 再读回，全程断言 | 0 / 1 |
| `--guard-status` | 打印进程清理状态（模式 / 任务 / 守护进程数 / 心跳 / 上次清理 / **触发方式** / **当前阶段**） | 0 |
| `--guard-install all\|keep-sync [--grace=N] [--trigger=ondemand\|resident]` | 安装进程清理守护。`N` 默认 **1**（0–120，`0` = 立即）；`--trigger` 默认 `ondemand`（按需：WPS 启动时拉起、清理完退出），`resident` = 旧常驻行为 | 0 / 1 |
| `--guard-uninstall` | 卸载守护并删除计划任务（= 恢复原状） | 0 / 1 |
| `--guard-once all\|keep-sync` | 立即按模式清理一次（转调守护 `--once`）。退出码：`0` 干净（`all` 必须 0 残留；`keep-sync` 允许只剩 cloud-host），`1` 有真残留或杀不掉 | 0 / 1 |
| `--kill-autostart all\|keep-cloud` | 关闭自启（GUI 按钮的等价命令）：`all` 全关；`keep-cloud` 保留云同步与云盘的自启 | 0 / 1 |
| `--autostart-status` | 只读：打印任务数 / 服务启动类型 / 守卫壳 / 云标记项，便于确认当前是哪一档 | 0 |
| `--backup-list` | 列出所有备份：序号 / 时间 / 类型 / 进程模式 / 升级 / 文件数 / 大小 / 目录 | 0 |
| `--manifest-check <dir\|latest\|#N>` | 备份体检：解析 manifest、核对 `taskXmls` / `files` / `dirs` 是否存在、路径是否被转义吃掉（TAB/LF/CR）。只读 | 0 / 1 |
| `--restore-backup <dir\|latest\|#N> [--with-upgrade]` | 从指定备份恢复；`--with-upgrade` 顺带回写升级地址。`0` = 无硬失败（可能含权限告警，如任务重建被 DACL 拒绝）；`1` = 有硬失败 | 0 / 1 |

> 所有 CLI 输出同时落盘到 exe 同目录的 `<参数名>-<时间戳>.log`，方便 QA 断言。

---

## 项目结构

```
wps-autostart-killer/
├─ src/
│  ├─ WpsAutostartKiller.cs      主程序（WinForms，约 3300 行）
│  ├─ ProcessGuard.cs            进程清理管理器：安装/卸载/状态/备份快照（v2.0 新增）
│  ├─ UiExtras.cs                两个对话框：ProcessGuardForm / BackupForm（v2.0 新增）
│  ├─ WpsProcessGuard.cs         守护进程源码，独立编译成 WpsProcessGuard.exe（v2.0 新增）
│  ├─ WpsLaunchGuard.cs          守卫壳源码（编译后替换 ksolaunch.exe）
│  └─ build.cmd                  一键编译（两个 exe + SHA256SUMS）
├─ dist/
│  ├─ WpsAutostartKiller.exe     预编译产物（可用 src/build.cmd 复现）
│  ├─ WpsProcessGuard.exe        进程清理守护（v2.0 新增产物）
│  └─ SHA256SUMS.txt             产物校验值（两个 exe）
├─ docs/
│  ├─ 手动操作手册.md             全手动操作指南，第 0～14 章 + 附录
│  ├─ 快速参考卡片.md             打印版速查
│  ├─ 自动版使用说明.md            GUI 使用说明
│  ├─ 进程清理模式.md             进程清理（v2.0）独立说明：原理 / 模式 / 日志 / FAQ
│  └─ README.md                  文档索引
├─ assets/
│  ├─ wps.ico                   从原版 exe 提取的多尺寸图标
│  └─ screenshot.png            界面截图
└─ scripts/
   ├─ WPS-Autostart-Portable.ps1  命令行通用版（-Apply / -Restore / -DryRun + v2.0 进程清理、按版本恢复）
   ├─ Wps-ProcessGuard.ps1        进程清理命令行包装（-Status / -Install / -Uninstall / -Once）
   ├─ RebootProof.ps1             重启后判定「本次开机 WPS 到底有没有启动过」
   ├─ Verify-WpsAutostartLockdown.ps1  全量自启面扫描 + 双向行为测试
   └─ Revert-WpsAutostartLockdown.ps1  针对本机原始部署的还原脚本
```

---

## 实测记录

以下是本机（Windows 10 19041 / WPS 12.1.0.29690 / 用户级安装）的真实结果，不是设计目标。

### 自启拦截

```
/wpsupdate -from=task -source=task        退出码 0   拉起进程 0
/prometheus /from=autostart_after_install 退出码 0   拉起进程 0
-createtask                               退出码 0   拉起进程 0
-repairtask                               退出码 0   拉起进程 0

wtoolex\wpsupdate.exe   拒绝访问
wtoolex\updateself.exe  拒绝访问
office6\ksolaunch.exe   拒绝访问
```

### 正常入口（双向验证）

```
桌面 / 开始菜单  /prometheus /fromksolaunch /from=startmenu  → 8 个进程 + 窗口 "WPS Office"
任务栏          /prometheus /fromksolaunch /from=taskbar    → 8 个进程
```

### 重启验收

不看任务管理器，读 WPS 自己写的痕迹：

| 证据 | 含义 |
|---|---|
| `HKCU\…\6.0\{wpsoffice,qing}\Application Settings\coldStartup` | 每次系统启动后的**首次** WPS 启动写一次 |
| `%APPDATA%\kingsoft\office6\log\` 最新写入时间 | 任何一次启动都会写新的 `*_wps_<pid>.klog` |
| `%LOCALAPPDATA%\Kingsoft\wps-guard.log` | 每次入口调用都留痕：`BLOCKED` = 被拦下，`LAUNCH` = 正常打开 |

重启后 `coldStartup` 未变、日志 0 新增、守卫壳 0 次调用 → 判定干净。

### 升级通道

```
往返自测：写入断言 3/3 通过，还原断言 3/3 通过，REG_SZ→REG_SZ 类型保持
幂等测试：第二次禁用 → 「已处于禁用状态，跳过」，备份文件 mtime 未变
污染防护：把备份改成含 127.0.0.1 的假文件 → 恢复时跳过该文件、改用下一级备份 → 恢复成功
```

---

## 已知限制

1. **WPS 重装或大版本升级后会复位。** 安装程序会重铺文件、重建注册表值，文件 ACL 与升级地址都回到默认。装完重跑一次即可。
2. **只实测了用户级安装 + 12.1.0.29690。** 其他版本可能没有 `wtoolex` 目录、或没有根级 `ksolaunch.exe`，此时闸4/闸3 会部分跳过。脚本会检测并提示，不会硬报错。
3. **`Program Files` 全局安装需要管理员。** 而且全局安装的更新由 SYSTEM 执行，SYSTEM 不受用户级 DENY 约束，闸3 效果会明显弱于用户级——那种场景下闸4（换壳）+ 闸1（删任务）是主力。
4. **升级被禁用后无法自动更新。** 这是功能不是 bug。要更新先「恢复升级」，装完再禁用。
5. **不处理 `ksolaunch.real.exe` 的删除。** 那是原版入口的存档，回滚全靠它，请勿手动删除。
6. **进程清理只清理用户态进程。** 以管理员身份启动的 WPS、或 SYSTEM 上下文里的进程，守护结束不了。
7. **装守护不需要管理员（用户级安装），只有个别写法需要。** 实测：带 `<UserId>` 的 `schtasks /create /xml` 与 `schtasks /delete` 在普通权限下直接成功；会被拒的是 `/tr … /sc onlogon` 命令行写法（生成「任意用户登录」触发器）。程序与脚本一律走 XML；`Program Files` 全局安装或组策略限制当前用户建任务时才是管理员场景。
8. **`keep-sync` 保住的是进程，不是服务。** 它只保留 `wpscloudsvr.exe` / `wpscloudlaunch.exe`，不改 `wpscloudsvr` 服务的启动类型。
9. **进程清理与「关闭自启」互不替代。** 前者管「关了以后别赖着」，后者管「开机别自己起来」；卸载守护也不会把自启封锁解开，反之亦然。

---

## FAQ

**Q：为什么任务管理器里看不到 WPS 的启动项？**
A：因为它不在 `Run` 注册表里，走的是计划任务。见 [为什么常规办法无效](#为什么常规办法无效)。

**Q：点了图标没反应怎么办？**
A：先看 `%LOCALAPPDATA%\Kingsoft\wps-guard.log` 最后一行。`BLOCKED args=[…]` 说明参数被判定成更新请求（把那一行发 issue）；`NO-TARGET` 说明找不到主程序，重跑一次闸4；`FAIL … err=` 说明转发异常。

**Q：图标变成默认程序图标了？**
A：守卫壳编译时没带 `/win32icon`。重编并加该参数，然后 `ie4uinit.exe -show` 刷新图标缓存。

**Q：任务栏图标点不动，开始菜单正常？**
A：这是早期版本的 bug —— 拦截词 `from=task` 是 `from=taskbar` 的子串。现代码已改为 token 精确匹配。

**Q：改完需要重启吗？**
A：注册表层面的改动不需要；文件 ACL 立即生效。但要验证「开机是否自启」当然得重启一次。

**Q：会不会影响 WPS 正常使用？**
A：不影响编辑、保存、打开文件、云文档。被禁的只有「更新器」和「自启入口」。

**Q：日志里出现 `导出失败：<计算机名>` 是什么意思？**
A：v1.5 之前的 bug。`schtasks /query /fo CSV /v` 第一列是主机名、第二列才是任务名，旧代码取错了列，于是拿计算机名去查任务，必然失败——这意味着**闸1 在那种机器上从未真正生效过**。v1.5 已修（改为按 RFC4180 切分 CSV 取第 2 列）。看到这行请升级到最新版。

**Q：WPS 装在非默认盘（比如 `D:\AppData\Local\Kingsoft\...`）能用吗？**
A：能。程序不靠固定路径猜测，而是读注册表 `InstallRoot`（HKLM/HKCU 四处都查），再退回 `App Paths\wps.exe`，最后才扫常见目录。实测过一台装在 `D:\AppData\Local\Kingsoft\WPS Office\12.1.0.26895\office6\WPS Office\12.1.0.28043\` 这种深层自定义路径的机器，探测正常。**判断依据是日志里的「探测来源」那一行**：显示 `registry:...` 说明走的是注册表，最可靠。

**Q：怎么确认它认得我的安装布局？**
A：先点「检测」，看输出里的 `版本目录` / `安装根` / `office6` / `wtoolex` / `根启动器` / `门户` 六项。理想情况全是 `存在`。若 `根启动器` 是"不存在"，说明该版本没有根级 `ksolaunch.exe`，闸4 会被跳过，只做闸1/2/3。

**Q：WPS 明明关了，任务管理器里还有 `wps.exe` / `promecefpluginhost.exe` / `wpscloudsvr.exe`？**
A：这不是自启，是「窗口关了进程没退」。v2.0 的「进程清理…」就是干这个的：装守护后，主窗口消失 **1 秒**（默认宽限，可调 0–120；`0` = 立即）就按模式清掉。想保留云同步就选 `keep-sync`（保留 `wpscloudsvr.exe` / `wpscloudlaunch.exe`）。

**Q：装了按需守护，为什么 WPS 没开时看不到 WpsProcessGuard 进程？**
A：这正是 v2.0.1 的设计：`trigger=ondemand` 不常驻。WPS 启动时由守卫壳立即拉起、清理完写 `phase=exited` 后退出；WPS 没开时只有计划任务每分钟唤醒一次（WPS 没开就毫秒级退出）。任务管理器里偶尔闪一下 <1s 的实例是正常的。

**Q：关了 WPS 之后到底多久会清？**
A：分两段。① 触发：装了「关闭自启」→ 点图标启动 WPS 会立即拉起守护；**没装守卫壳**只能等每分钟轮询，短会话最坏约 **60 秒**。② 清理：守护在跑的话，主窗口全消失后再等宽限期（默认 **1 秒**，可设 0 = 立即）。所以「关掉即清」在装过守卫壳的机器上基本成立，在没装的机器上最坏约 60 秒。

**Q：装了进程清理，以后怎么彻底去掉？**
A：点「进程清理…」→「卸载守护」，或跑 `WpsAutostartKiller.exe --guard-uninstall`。判定干净看三条：计划任务 `WpsProcessGuard_<用户名>` 不存在、守护进程数 0、`guard.json` 不存在。这个功能本来就没改 WPS 文件，所以卸载即原状。

**Q：选了 `keep-sync`，关了 WPS 之后 `wps.exe` 还在，是没清干净吗？**
A：多半是 **cloud-host**：`wpscloudsvr` / `wpscloudlaunch` 自己拉起的隐藏宿主（父进程链命中保留的云服务），守护按设计整枝保留，日志会写 `[KEEP] … cloud-host`、`kept` 里记 `wps#5260(cloud-host@p1)`，并且 `[DONE] reason=… clean（cloud-host 保留项除外）`、退出码 0。要一个不留就切 `all` 模式。

**Q：点「关闭自启」会不会顺手把进程清理的守护任务删掉？**
A：不会。任务筛选已经排除 `WpsProcessGuard_*` —— 不排除的话，守护任务的动作路径里带 `Kingsoft`，会被当成 WPS 自启任务一起删。所以两个功能可以放心共存、分别开关。

**Q：`--guard-once` 的退出码怎么算？**
A：`0` = 干净：`all` 模式必须 0 残留，`keep-sync` 允许只剩 cloud-host（输出「清理后残留: 0 个 ✔ 干净（按 keep-sync 保留云服务及其宿主）」）；`1` = 还有真残留（`[NOT-CLEAN] … leftover=N`）或真有进程杀不掉（`failed=[…]`）。

---

## English Summary

An AI-generated toolset that permanently disables WPS Office autostart on Windows and optionally blocks its update channel.

**Why the usual fixes fail:** WPS autostart is not in the `Run` registry key. It lives in two scheduled tasks calling `ksolaunch.exe /wpsupdate`, and the updater (`wtoolex\wpsupdate.exe`) re-creates those tasks via `-createtask` / `-repairtask` every time you delete them — so any "delete the entry" approach is self-defeating by design.

**Approach:** take away the *executable right* of the payloads at the filesystem level, then keep the app icon working with a small compiled "guard shim" that replaces `ksolaunch.exe`, silently dropping update/autostart invocations while forwarding normal launches to `office6\wpsoffice.exe`. Upgrade blocking redirects three registry URLs (`UpdateSvr` / `UpdateSecSvr` / `NotifySvr`) to `127.0.0.1:9`, a discard port that fails instantly instead of timing out.

**v2.0 adds two optional features.** (1) *Process Guard*: a small resident helper (`WpsProcessGuard.exe`, started by the scheduled task `WpsProcessGuard_<user>` and kept in `%LOCALAPPDATA%\Kingsoft\WpsAutostartKiller`) watches WPS main windows; once they are gone for 8 seconds it ends the leftover WPS processes in up to 3 passes (500 ms apart, only newly seen PIDs), cloud services first. Mode `all` kills everything; mode `keep-sync` keeps `wpscloudsvr.exe` / `wpscloudlaunch.exe` and any host process descended from them (logged as *cloud-host*). It touches no WPS file, so "restore to original" is simply uninstalling the guard. (2) *Versioned backup restore*: `--backup-list` / `--restore-backup <dir|latest|#N> [--with-upgrade]`, also available from the GUI, replays any `backup-*` snapshot instead of only the newest one, and the manifest now records `processGuard` state at backup time.

**AI-generated.** Code and docs were produced by AI models under human supervision. Verified on Windows 10 19041 with WPS Office 12.1.0.29690 (per-user install). Other versions and machine-wide installs are untested — review the code before use. Provided as-is under MIT.

---

## License

[MIT](LICENSE) —— 按原样提供，无担保。这是 AI 生成的工具，请自行审阅后使用。
