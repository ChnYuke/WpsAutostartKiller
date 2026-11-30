#requires -Version 5.1
<#
    WPS-Autostart-Portable.ps1
    =====================================================================
    通用版：不写死任何路径 / 任务名 / 哈希，可在任意电脑上直接跑。
    版本：v2.0.1（按需守护 + 关闭自启两模式；v2.0 的「进程清理守护」「按版本恢复备份」仍互通）

    能自动适应的情况：
      * 用户级安装   %LOCALAPPDATA%\Kingsoft\WPS Office\<版本>\
      * 全局安装     C:\Program Files\Kingsoft\WPS Office\<版本>\
                     C:\Program Files (x86)\Kingsoft\WPS Office\<版本>\
      * 非默认路径   以注册表 InstallRoot / App Paths 为准
      * 任意用户名   任务名形如 WpsUpdateTask_<用户名>，改为按动作扫描，不依赖名字
      * 任意 WPS 版本  原版哈希在首次运行时现场记录成基线，不依赖已知值
      * 组件缺失     wtoolex 不存在、ksolaunch 不存在，都不报错，按实际能锁的都锁

    用法（原有功能）：
        .\WPS-Autostart-Portable.ps1              # 默认：只检测并报告，不改动任何东西
        .\WPS-Autostart-Portable.ps1 -Apply       # 执行封锁（关闭自启）
        .\WPS-Autostart-Portable.ps1 -Apply -DryRun   # 演练，只打印将要做什么
        .\WPS-Autostart-Portable.ps1 -Restore     # 恢复原装

    用法（v2.0 新增：进程清理 / 备份版本恢复，独立于上面的封锁流程）：
        .\WPS-Autostart-Portable.ps1 -ProcessModeStatus                 # 打印守护状态
        .\WPS-Autostart-Portable.ps1 -ProcessMode all                   # 只装/切守护：全清
        .\WPS-Autostart-Portable.ps1 -ProcessMode keep-sync             # 只装/切守护：保留同步云盘
        .\WPS-Autostart-Portable.ps1 -ProcessMode off                   # 只卸守护（= 恢复原状）
        .\WPS-Autostart-Portable.ps1 -RestoreProcessMode                # 卸载守护（同上，等价写法）
        .\WPS-Autostart-Portable.ps1 -BackupList                        # 列出 backup-* / upgrade-backup-*
        .\WPS-Autostart-Portable.ps1 -RestoreBackup latest              # 从最新备份恢复
        .\WPS-Autostart-Portable.ps1 -RestoreBackup '#2' -WithUpgrade    # 从第 2 份恢复并还原升级地址
        .\WPS-Autostart-Portable.ps1 -RestoreBackup 'C:\path\backup-2026...'

    ⚠ v2.0 起 -ProcessMode 是**独立动作**：只要给了 -ProcessMode，本次只做进程清理，
      并忽略 -Apply（会打印一行提示）。想「封锁 + 装守护」请分两步跑：先 -Apply，再 -ProcessMode all。
      这样设计是为了避免「只想装个守护，结果把自启封锁也做了」的误伤。

    用法（v2.0.1 新增：关闭自启两模式 / 状态）：
        .\WPS-Autostart-Portable.ps1 -AutostartStatus                     # 只读：看任务/服务/守卫壳/云标记项
        .\WPS-Autostart-Portable.ps1 -Apply -AutostartMode all            # 关闭全部 WPS 自启（默认）
        .\WPS-Autostart-Portable.ps1 -Apply -AutostartMode keep-cloud     # 保留云同步/云盘自启，其余照关

    ⚠ 进程清理守护 v2.0.1 起默认「按需」：WPS 启动时由守卫壳拉起、清理完自动退出；
      未装守卫壳的机器只能靠计划任务每分钟轮询，短会话最坏约 60 秒才补清。
      用 .\Wps-ProcessGuard.ps1 -Trigger resident 可以装回常驻（不推荐）。

    注意：-RestoreBackup 的序号写法 '#2' 必须加引号 —— PowerShell 里 # 是注释符，
          不加引号会被当成注释吞掉（直接写 2 也可以，脚本会自动补成 #2）。

    实现约定（v2.0）：本脚本**不做**窗口检测、不自己判断该杀哪些进程。所有动作都转调
      WpsAutostartKiller.exe --guard-status / --guard-install / --guard-uninstall
                            --backup-list / --restore-backup
      找不到主程序时才用 schtasks / taskkill 等价命令，并把每条命令原样打印出来。
      调用外部程序一律「重定向到临时文件 + 30 秒超时」：被调命令若拉起常驻子进程（守护）
      会一直占着输出句柄，用 ReadToEnd() 等 EOF 会把脚本挂死。

    权限：
        安装目录在 %LOCALAPPDATA% 时用户级即可；
        在 Program Files 下时必须管理员（脚本会检测并提示）。
#>
[CmdletBinding()]
param(
    [switch]$Apply,
    [switch]$Restore,
    [switch]$DryRun,
    [switch]$SkipKill,
    [string]$BackupDir,

    # ── v2.0 进程清理（Process Guard） ──
    # 独立动作：给了它就只做进程清理（忽略 -Apply）。off = 卸载守护（等价于 -RestoreProcessMode）。
    [ValidateSet('off', 'all', 'keep-sync')]
    [string]$ProcessMode,
    # 卸载守护（= 恢复原状；该功能不改 WPS 文件，所以「恢复原状」就是卸载守护）
    [switch]$RestoreProcessMode,
    # 打印守护状态（模式 / 任务 / 守护进程数 / 心跳 / 上次清理）
    [switch]$ProcessModeStatus,

    # ── v2.0.1 关闭自启两模式 ──
    # all（默认）= 关掉全部 WPS 自启；keep-cloud = 保留云同步与云盘的自启，其余照关。
    # 给 -Apply 配上它时优先转调主程序 --kill-autostart（同一套实现）；主程序缺失才回退到脚本内置流程 + 云标记过滤。
    [string]$AutostartMode = 'all',
    # 只读：打印当前自启相关的模式状态（任务数 / 服务启动类型 / 守卫壳 / 云标记项）
    [switch]$AutostartStatus,

    # ── v2.0 备份版本恢复 ──
    # 列出所有备份（序号 / 时间 / 目录 / 类型 / 模式 / 升级 / 文件数）
    [switch]$BackupList,
    # 从指定备份恢复：目录路径 / latest / #N（序号来自 -BackupList）
    [string]$RestoreBackup,
    # 与 -RestoreBackup 配合：同时恢复升级服务器地址
    [switch]$WithUpgrade
)

$ErrorActionPreference = 'Continue'
$Base  = Split-Path -Parent $MyInvocation.MyCommand.Path
$Stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$Log   = Join-Path $Base ("portable-" + $Stamp + ".log")
$Me    = "$env:USERDOMAIN\$env:USERNAME"
$Fail  = 0
# 调用外部 exe 的超时（秒）。超过就 kill 并报错，绝不无限等。
$script:ProcTimeoutSeconds = 30

# v2.0.1：云同步/云盘相关的「云标记」。keep-cloud 模式下，命中任一标记的任务 / Run 值 / 进程一律保留。
# 匹配对象：任务名 + 任务动作、Run/RunOnce 的值名 + 值内容、进程名（大小写不敏感）。
$script:CloudRegex = 'wpscloud|wpscloudsvr|wpscloudlaunch|wps cloud|cloudfiles|qing|kdocs|金山文档|云盘|云同步'

function Test-CloudMarked {
    param([string]$Text)
    if (-not $Text) { return $false }
    return ($Text -match $script:CloudRegex)
}

function Say {
    param([string]$M, [string]$L = 'INFO')
    $c = @{ OK = 'Green'; WARN = 'Yellow'; ERR = 'Red'; STEP = 'Cyan'; INFO = 'Gray' }[$L]
    if (-not $c) { $c = 'Gray' }
    $line = "[{0}] [{1}] {2}" -f (Get-Date -Format 'HH:mm:ss'), $L, $M
    Write-Host $line -ForegroundColor $c
    Add-Content $Log $line -Encoding UTF8
}
function Step($t) { Write-Host ""; Say ("=" * 6 + " " + $t) 'STEP' }

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator)

# ══════════════════════════════════════════════════════════════
# 0. v2.0 进程清理 / 备份版本恢复（独立入口）
#    铁律：脚本自己不做窗口检测、不判断「哪些进程算 WPS」—— 一律转调主程序的
#    --guard-* / --backup-list / --restore-backup；找不到主程序才用
#    schtasks / taskkill 等价命令，并把每条命令打印出来（可直接复制手敲）。
# ══════════════════════════════════════════════════════════════
$RepoRoot      = Split-Path $Base -Parent
$StateDir      = Join-Path $env:LOCALAPPDATA 'Kingsoft\WpsAutostartKiller'
$GuardBinExe   = Join-Path $StateDir 'bin\WpsProcessGuard.exe'
$GuardConfig   = Join-Path $StateDir 'guard.json'
$GuardState    = Join-Path $StateDir 'guard-state.json'
$GuardLog      = Join-Path $StateDir 'guard.log'
$GuardTaskName = 'WpsProcessGuard_' + $env:USERNAME

function Show-Cmd {
    param([string]$Command)
    Write-Host ('  > ' + $Command) -ForegroundColor DarkCyan
    Add-Content $Log ('  > ' + $Command) -Encoding UTF8
}

function Find-ProjectExe {
    param([string]$Leaf)
    $cands = @(
        (Join-Path $Base $Leaf),
        (Join-Path $RepoRoot ('dist\' + $Leaf)),
        (Join-Path $RepoRoot $Leaf),
        (Join-Path $StateDir ('bin\' + $Leaf))
    )
    foreach ($c in $cands) {
        if ($c -and (Test-Path -LiteralPath $c)) { return (Resolve-Path -LiteralPath $c).Path }
    }
    return $null
}

# 定位 WpsProcessGuard.exe：dist → 状态目录 bin → 用 src\WpsProcessGuard.cs 现场编译
function Get-GuardExe {
    $hit = Find-ProjectExe 'WpsProcessGuard.exe'
    if ($hit) { return $hit }

    $cs = @(
        (Join-Path $RepoRoot 'src\WpsProcessGuard.cs'),
        (Join-Path $RepoRoot 'assets\WpsProcessGuard.cs')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $cs) { return $null }

    $csc = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $csc) { Say '未找到 csc.exe，无法现场编译 WpsProcessGuard.exe' 'ERR'; return $null }

    New-Item -ItemType Directory -Path (Split-Path $GuardBinExe -Parent) -Force | Out-Null
    $cargs = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001', ('/out:' + $GuardBinExe), $cs)
    Say ('编译守护程序: ' + $csc + ' ' + ($cargs -join ' ')) 'STEP'
    & $csc @cargs 2>&1 | ForEach-Object { Say ('  ' + $_) 'INFO' }
    if (Test-Path -LiteralPath $GuardBinExe) { return $GuardBinExe }
    Say '编译失败（见上面的 csc 输出）。也可以先跑 src\build.cmd 生成 dist\WpsProcessGuard.exe。' 'ERR'
    return $null
}

# 读一个可能仍被别的进程打开的文件（FileShare.ReadWrite），失败返回空串
function Read-SharedText {
    param([string]$Path)
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return '' }
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
        $txt = $sr.ReadToEnd()
        $sr.Dispose(); $fs.Dispose()
        return $txt
    } catch {
        return ''
    }
}

# 调用项目自带 exe 并回显它的中文输出。
# 关键：不能用 StandardOutput.ReadToEnd() 等 EOF —— `--guard-install` 会拉起常驻守护，
# 守护继承并一直持有输出句柄，ReadToEnd 永远等不到 EOF，整个脚本挂死（QA S1，90s 无返回）。
# 这里改成 Start-Process -PassThru + 重定向到临时文件 + Wait-Process 超时，超时 kill。
function Invoke-ProjectExe {
    param([string]$Exe, [string[]]$Arguments = @(), [int]$TimeoutSeconds = 0)
    if ($TimeoutSeconds -le 0) { $TimeoutSeconds = $script:ProcTimeoutSeconds }

    $q = @()
    foreach ($a in $Arguments) { if ($a -match '\s') { $q += ('"' + $a + '"') } else { $q += $a } }
    Say ('执行: ' + $Exe + ' ' + ($q -join ' ')) 'STEP'

    # 三层保险：
    #   ① 输出不经过管道 —— 用 .cmd 包装器把 stdout/stderr 重定向到临时文件，
    #      这样即使守护继承了句柄也不会卡住读取（S1 的根因）；
    #   ② 用 cmd.exe 起包装器并 -PassThru，拿真实退出码（PS 5.1 的 Start-Process
    #      一旦加 -RedirectStandard* 就取不到 ExitCode，这是它的已知行为）；
    #   ③ Wait-Process -Timeout，超时 kill（退出码 124），绝不无限等。
    $tag     = [guid]::NewGuid().ToString('N')
    $tempDir = [System.IO.Path]::GetTempPath()
    $outFile = Join-Path $tempDir ('pag-' + $tag + '.out.txt')
    $errFile = Join-Path $tempDir ('pag-' + $tag + '.err.txt')
    $wrapper = Join-Path $tempDir ('pag-' + $tag + '.cmd')

    $cmdLine = '"' + $Exe + '"'
    if ($q.Count -gt 0) { $cmdLine += ' ' + ($q -join ' ') }
    $cmdLine += ' > "' + $outFile + '" 2>&1'
    $lines = @('@echo off', 'chcp 65001 >nul', $cmdLine, 'exit /b %ERRORLEVEL%')
    try {
        Set-Content -LiteralPath $wrapper -Value $lines -Encoding Oem -ErrorAction Stop
    } catch {
        Say ('生成包装脚本失败: ' + $_.Exception.Message) 'ERR'
        return 1
    }

    $p = $null
    try {
        $p = Start-Process -FilePath $env:ComSpec -ArgumentList @('/c', ('"' + $wrapper + '"')) `
                           -PassThru -WindowStyle Hidden -ErrorAction Stop
    } catch {
        Say ('启动失败: ' + $_.Exception.Message) 'ERR'
        Remove-Item -LiteralPath $outFile, $errFile, $wrapper -Force -ErrorAction SilentlyContinue
        return 1
    }

    if ($p) { Wait-Process -Id $p.Id -Timeout $TimeoutSeconds -ErrorAction SilentlyContinue }

    $rc = 1
    if ($p) {
        $p.Refresh()
        if (-not $p.HasExited) {
            Say ('超时 ' + $TimeoutSeconds + ' 秒仍未返回（pid=' + $p.Id + '），已强制结束。' +
                 '常见原因：被调命令拉起了常驻子进程并占着输出句柄。') 'ERR'
            try { Stop-Process -Id $p.Id -Force -ErrorAction Stop } catch { }
            $rc = 124
        } else {
            $code = $null
            try { $code = $p.ExitCode } catch { $code = $null }
            if ($null -eq $code) { $code = 1 }
            $rc = [int]$code
        }
    }

    foreach ($f in @($outFile, $errFile)) {
        foreach ($line in ((Read-SharedText -Path $f) -split "`r?`n")) {
            if ($line.Trim().Length -eq 0) { continue }
            Write-Host ('  ' + $line)
            Add-Content $Log ('  ' + $line) -Encoding UTF8
        }
    }
    Remove-Item -LiteralPath $outFile, $errFile, $wrapper -Force -ErrorAction SilentlyContinue

    if ($rc -eq 124) { return 124 }
    Say ('退出码: ' + $rc) $(if ($rc -eq 0) { 'OK' } else { 'WARN' })
    return $rc
}
# 原版启动器存档路径：<目录>\<主入口文件名去掉扩展名>.real.exe
# 例：…\WPS Office\ksolaunch.exe  →  …\WPS Office\ksolaunch.real.exe
# 绝不能写成 $launcher + '.real.exe'（会拼成 ksolaunch.exe.real.exe，QA S2）。
function Get-RealLauncherPath {
    param([string]$Launcher)
    if (-not $Launcher) { return $null }
    $dir  = [System.IO.Path]::GetDirectoryName($Launcher)
    $leaf = [System.IO.Path]::GetFileNameWithoutExtension($Launcher) + '.real.exe'
    return [System.IO.Path]::Combine($dir, $leaf)
}

# 原版主入口的基线 SHA256：优先 manifest.originalHash，其次 hash-before.csv 里同名行
function Get-BaselineLauncherHash {
    param([string]$BackupDir, [string]$Launcher, $Manifest)
    if ($Manifest -and $Manifest.OriginalHash) { return [string]$Manifest.OriginalHash }
    $csv = Join-Path $BackupDir 'hash-before.csv'
    if (-not (Test-Path -LiteralPath $csv)) { return $null }
    $leaf = [System.IO.Path]::GetFileName($Launcher)
    try {
        foreach ($row in (Import-Csv -LiteralPath $csv -Encoding UTF8)) {
            if ($row.Path -and ([System.IO.Path]::GetFileName($row.Path) -ieq $leaf)) { return [string]$row.SHA256 }
        }
    } catch { }
    return $null
}

# 进程清理状态：优先 --guard-status，缺失主程序时用 schtasks / tasklist + 状态文件判读
function Show-ProcessGuardStatus {
    Step 'v2.0 进程清理状态'
    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) { return (Invoke-ProjectExe $killer @('--guard-status')) }

    Say '未找到 WpsAutostartKiller.exe，改用等价命令逐条检查：' 'WARN'
    Say ('  任务名: ' + $GuardTaskName + '    状态目录: ' + $StateDir) 'INFO'
    Show-Cmd ('schtasks /query /tn "' + $GuardTaskName + '" /fo LIST')
    & cmd.exe /c ('schtasks /query /tn "' + $GuardTaskName + '" /fo LIST') 2>&1 | ForEach-Object { Write-Host ('  ' + $_) }
    Show-Cmd 'tasklist /fi "imagename eq WpsProcessGuard.exe"'
    & cmd.exe /c 'tasklist /fi "imagename eq WpsProcessGuard.exe"' 2>&1 | ForEach-Object { Write-Host ('  ' + $_) }
    foreach ($f in @($GuardConfig, $GuardState)) {
        Show-Cmd ('type "' + $f + '"')
        if (Test-Path -LiteralPath $f) {
            Get-Content -LiteralPath $f -Encoding UTF8 | ForEach-Object { Write-Host ('  ' + $_) }
        } else {
            Say ('  ' + $f + ' 不存在（未安装或已卸载）') 'INFO'
        }
    }
    Show-Cmd ('Get-Content "' + $GuardLog + '" -Tail 10')
    if (Test-Path -LiteralPath $GuardLog) {
        Get-Content -LiteralPath $GuardLog -Encoding UTF8 -Tail 10 | ForEach-Object { Write-Host ('  ' + $_) }
    } else {
        Say ('  ' + $GuardLog + ' 不存在（守护还没跑过）') 'INFO'
    }
    return 0
}

# 生成守护任务 XML（UTF-16）。两个关键点：
#   ① LogonTrigger 必须带 <UserId>当前用户</UserId>，缺了它等于「任意用户登录」触发器，
#      非提权注册会被拒（Access is denied，2026-11-29 本机实测）；
#   ② v2.0.1 起默认「按需」：动作是 `--auto`，触发器 = 登录（延迟 15s）+ 每分钟轮询（PT1M）。
#      Task Scheduler 的重复间隔最小 1 分钟，所以只能是 PT1M。
function New-GuardTaskXml {
    param([string]$Exe, [string]$Mode, [int]$Grace, [string]$OutFile, [string]$Trigger = 'ondemand')
    $u = "$env:USERDOMAIN\$env:USERNAME"
    $startBoundary = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
    if ($Trigger -eq 'resident') {
        $triggers = @"
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>$u</UserId>
      <Delay>PT15S</Delay>
    </LogonTrigger>
  </Triggers>
"@
        $argLine = "--daemon --mode=$Mode --grace=$Grace"
    } else {
        $triggers = @"
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>$u</UserId>
      <Delay>PT15S</Delay>
    </LogonTrigger>
    <TimeTrigger>
      <Enabled>true</Enabled>
      <StartBoundary>$startBoundary</StartBoundary>
      <Repetition>
        <Interval>PT1M</Interval>
        <Duration>P3650D</Duration>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>
  </Triggers>
"@
        $argLine = "--auto --mode=$Mode --grace=$Grace"
    }
    $xml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>WpsAutostartKiller</Author>
    <Description>WPS Autostart Killer v2.0.1 — WPS 残留进程清理守护（$Trigger）</Description>
    <URI>\$GuardTaskName</URI>
  </RegistrationInfo>
$triggers  <Principals>
    <Principal id="Author">
      <UserId>$u</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>3</Count>
    </RestartOnFailure>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>$Exe</Command>
      <Arguments>$argLine</Arguments>
    </Exec>
  </Actions>
</Task>
"@
    Set-Content -LiteralPath $OutFile -Value $xml -Encoding Unicode
    return $OutFile
}
# 安装/切换守护：优先 --guard-install；否则生成 XML + schtasks /create + 启动守护进程
function Install-ProcessGuard {
    param([string]$Mode, [switch]$WhatIfOnly)
    if ($Mode -eq 'off') { return (Uninstall-ProcessGuard -WhatIfOnly:$WhatIfOnly) }

    Step ('v2.0.1 安装/切换进程清理守护（模式: ' + $Mode + '，宽限 1 秒（可调 0-120），触发: 按需 ondemand）')
    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        $kArgs = @('--guard-install', $Mode, '--grace=1', '--trigger=ondemand')
        if ($WhatIfOnly) { Show-Cmd ($killer + ' ' + ($kArgs -join ' ')); return 0 }
        return (Invoke-ProjectExe $killer $kArgs)
    }

    Say '未找到 WpsAutostartKiller.exe，改用 schtasks 等价命令（XML 方式，与程序一致）：' 'WARN'
    $guard = Get-GuardExe
    if (-not $guard) {
        Say '缺少 WpsProcessGuard.exe 且无法现场编译，安装中止（任务 XML 模板见手册 13.3.3）。' 'ERR'
        return 1
    }
    $xmlFile = Join-Path $StateDir 'guard-task.xml'
    Show-Cmd ('# 1) 生成 UTF-16 任务 XML（登录 + 每分钟轮询，动作 --auto）→ ' + $xmlFile)
    Show-Cmd ('schtasks /create /tn "' + $GuardTaskName + '" /xml "' + $xmlFile + '" /f')
    Show-Cmd '（按需模式不常驻：无需手工启动；WPS 启动时由守卫壳拉起，平时由计划任务每分钟唤醒）'
    Say '别用 schtasks /tr … /sc onlogon 形式：那种写法是「任意用户登录」触发器，非提权会被拒（Access is denied）。' 'INFO'
    if ($WhatIfOnly) { return 0 }

    New-Item -ItemType Directory -Path $StateDir -Force | Out-Null
    [pscustomobject]@{
        mode         = $Mode
        graceSeconds = 1
        trigger      = 'ondemand'
        taskName     = $GuardTaskName
        installedAt  = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        guardExe     = $guard
        version      = '2.0.1'
    } | ConvertTo-Json | Set-Content -LiteralPath $GuardConfig -Encoding UTF8

    New-GuardTaskXml -Exe $guard -Mode $Mode -Grace 1 -OutFile $xmlFile -Trigger 'ondemand' | Out-Null
    Say ('已生成任务 XML: ' + $xmlFile) 'OK'
    & cmd.exe /c ('schtasks /create /tn "' + $GuardTaskName + '" /xml "' + $xmlFile + '" /f') 2>&1 | ForEach-Object { Write-Host ('  ' + $_); Add-Content $Log ('  ' + $_) -Encoding UTF8 }
    Say '按需模式已就绪：WPS 未运行时常驻进程数应为 0；WPS 启动时由守卫壳立即拉起，清理完自动退出。' 'OK'
    Say '没装守卫壳的机器只能等下一分钟轮询，短会话最坏约 60 秒才补清。' 'INFO'
    return 0
}
function Uninstall-ProcessGuard {
    param([switch]$WhatIfOnly)
    Step 'v2.0 卸载进程清理守护（= 恢复原状）'
    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        if ($WhatIfOnly) { Show-Cmd ($killer + ' --guard-uninstall'); return 0 }
        $rc = Invoke-ProjectExe $killer @('--guard-uninstall')
        Say '说明：该操作只删除守护任务与配置，不写 WPS 目录、不改注册表，所以「恢复原状」到此结束。' 'INFO'
        return $rc
    }

    Say '未找到 WpsAutostartKiller.exe，改用等价命令：' 'WARN'
    foreach ($c in @(
        ('schtasks /end /tn "' + $GuardTaskName + '"'),
        ('schtasks /delete /tn "' + $GuardTaskName + '" /f'),
        'taskkill /f /im WpsProcessGuard.exe'
    )) {
        Show-Cmd $c
        if ($WhatIfOnly) { continue }
        & cmd.exe /c $c 2>&1 | ForEach-Object { Write-Host ('  ' + $_); Add-Content $Log ('  ' + $_) -Encoding UTF8 }
    }
    if ($WhatIfOnly) { return 0 }
    foreach ($f in @($GuardConfig, $GuardState)) {
        if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue; Say ('已删除 ' + $f) 'OK' }
    }
    Say ('保留 ' + $GuardLog + '（审计）与 ' + $GuardBinExe + '（下次安装免复制）') 'INFO'
    return 0
}

# 备份清单：优先 --backup-list，缺失主程序时现场枚举（口径与 BackupInfo 一致）
function Show-BackupList {
    Step 'v2.0 备份清单'
    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) { return (Invoke-ProjectExe $killer @('--backup-list')) }

    Say '未找到 WpsAutostartKiller.exe，用等价命令枚举（序号口径与 CLI 一致，1 起）：' 'WARN'
    Show-Cmd 'Get-ChildItem <exe 所在目录> -Directory | Where-Object { $_.Name -like "backup-*" -or $_.Name -like "upgrade-backup-*" } | Sort-Object Name -Descending'
    $dirs = @()
    foreach ($root in @((Join-Path $RepoRoot 'dist'), $RepoRoot, $Base)) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        $dirs += Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue |
                 Where-Object { $_.Name -like 'backup-*' -or $_.Name -like 'upgrade-backup-*' }
    }
    $dirs = $dirs | Sort-Object Name -Descending
    if (-not $dirs) { Say '没有找到 backup-* / upgrade-backup-* 目录（可能还没备份过）' 'WARN'; return 1 }

    $i = 0
    foreach ($d in $dirs) {
        $i++
        $kind = 'full'
        if ($d.Name -like 'upgrade-backup-*') { $kind = 'upgrade' }
        $mode = '-'
        $created = $d.Name
        $man = Join-Path $d.FullName 'manifest.json'
        if (Test-Path -LiteralPath $man) {
            $txt = Get-Content -LiteralPath $man -Raw -Encoding UTF8
            $m1 = [regex]::Match($txt, '"modeAtBackup"\s*:\s*"([^"]*)"')
            if ($m1.Success) { $mode = $m1.Groups[1].Value }
            $m2 = [regex]::Match($txt, '"createdAt"\s*:\s*"([^"]*)"')
            if ($m2.Success) { $created = $m2.Groups[1].Value }
        }
        $files = @(Get-ChildItem -LiteralPath $d.FullName -File -Recurse -ErrorAction SilentlyContinue)
        $sum = ($files | Measure-Object -Property Length -Sum).Sum
        if ($null -eq $sum) { $sum = 0 }
        $line = '  #{0}  {1}  [{2}]  进程清理={3}  文件 {4} 个 / {5:N1} MB  {6}' -f $i, $created, $kind, $mode, $files.Count, ($sum / 1MB), $d.FullName
        Write-Host $line
        Add-Content $Log $line -Encoding UTF8
    }
    Show-Cmd 'WpsAutostartKiller.exe --backup-list    # 主程序放在 exe 同目录时改用这条'
    return 0
}

# 从指定备份恢复：优先 --restore-backup；缺失主程序时只打印手工命令（不自己实现恢复逻辑）
function Restore-BackupVersion {
    param([string]$Spec, [switch]$WhatIfOnly)
    if ($Spec -match '^\d+$') { $Spec = '#' + $Spec }
    Step ('v2.0 从备份恢复（目标: ' + $Spec + '）')

    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        $a = @('--restore-backup', $Spec)
        if ($WithUpgrade) { $a += '--with-upgrade' }
        if ($WhatIfOnly) {
            # 打印成可直接粘进 PowerShell 的形态：#N 必须带引号，否则 # 会被当成注释
            $shown = ($a | ForEach-Object { if ($_ -match '[\s#]') { "'" + $_ + "'" } else { $_ } }) -join ' '
            $exeShown = $killer
            if ($exeShown -match '\s') { $exeShown = '"' + $exeShown + '"' }
            Show-Cmd ($exeShown + ' ' + $shown)
            return 0
        }
        return (Invoke-ProjectExe $killer $a)
    }

    Say '未找到 WpsAutostartKiller.exe：恢复流程涉及 ACL / 替身文件 / 计划任务 / 服务 / 注册表，' 'WARN'
    Say '脚本不自己实现这些步骤（避免与主程序双实现漂移）。请按 docs\手动操作手册.md 手工执行：' 'WARN'
    Show-Cmd 'Get-ChildItem ..\dist -Directory | Where-Object { $_.Name -like "backup-*" } | Sort-Object Name -Descending'
    Show-Cmd 'Get-Content "<备份目录>\manifest.json" -Raw'
    Show-Cmd '# 第 9 章 9.1 解 DENY → 9.2 还原 ksolaunch.exe → 9.3 重建任务 → 9.4 恢复服务 → 9.5 复核'
    Show-Cmd '# 进程清理部分见第 14 章：按 manifest 的 processGuard[0].modeAtBackup 重装或卸载守护'
    if ($WithUpgrade) { Show-Cmd '# 升级地址见第 12 章 12.6（--with-upgrade 等价于「恢复升级」）' }
    Say '缺少主程序，恢复未执行。' 'ERR'
    return 2
}

# ══════════════════════════════════════════════════════════════
# 1. 自动探测安装布局
# ══════════════════════════════════════════════════════════════
function Get-WpsLayout {
    $roots = New-Object System.Collections.Generic.List[string]

    # 来源 A：注册表 InstallRoot（最准，能覆盖非默认路径）
    foreach ($k in @(
        'HKLM:\SOFTWARE\Kingsoft\Office\6.0\common',
        'HKLM:\SOFTWARE\WOW6432Node\Kingsoft\Office\6.0\common',
        'HKCU:\SOFTWARE\Kingsoft\Office\6.0\Common',
        'HKCU:\SOFTWARE\Kingsoft\Office\6.0\common'
    )) {
        $ir = (Get-ItemProperty $k -Name InstallRoot -ErrorAction SilentlyContinue).InstallRoot
        if ($ir -and (Test-Path $ir)) { $roots.Add($ir) }
    }

    # 来源 B：App Paths\wps.exe → office6 的父目录
    foreach ($k in @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\wps.exe',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\wps.exe',
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\wps.exe'
    )) {
        $exe = (Get-ItemProperty $k -ErrorAction SilentlyContinue).'(default)'
        if ($exe -and (Test-Path $exe)) {
            $d = Split-Path $exe -Parent          # …\office6
            if ((Split-Path $d -Leaf) -ieq 'office6') { $roots.Add((Split-Path $d -Parent)) }
        }
    }

    # 来源 C：常见根目录下扫 office6\wpsoffice.exe
    $seeds = @(
        (Join-Path $env:LOCALAPPDATA 'Kingsoft'),
        (Join-Path $env:ProgramFiles 'Kingsoft'),
        (Join-Path ${env:ProgramFiles(x86)} 'Kingsoft')
    ) | Where-Object { $_ -and (Test-Path $_) }
    foreach ($s in $seeds) {
        Get-ChildItem $s -Directory -ErrorAction SilentlyContinue | ForEach-Object {
            Get-ChildItem $_.FullName -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                if (Test-Path (Join-Path $_.FullName 'office6\wpsoffice.exe')) { $roots.Add($_.FullName) }
            }
        }
    }

    $seen = @{}
    $out = @()
    foreach ($r in $roots) {
        $r = (Resolve-Path $r -ErrorAction SilentlyContinue).Path
        if (-not $r -or $seen.ContainsKey($r)) { continue }
        $seen[$r] = 1

        $office6 = Join-Path $r 'office6'
        if (-not (Test-Path $office6)) { continue }

        $rootDir = Split-Path $r -Parent
        $out += [pscustomobject]@{
            VersionDir   = $r
            RootDir      = $rootDir
            Office6      = $office6
            Wtoolex      = (Join-Path $r 'wtoolex')
            LauncherRoot = (Join-Path $rootDir 'ksolaunch.exe')
            LauncherO6   = (Join-Path $office6 'ksolaunch.exe')
            Portal       = (Join-Path $office6 'wpsoffice.exe')
            WpsExe       = (Join-Path $office6 'wps.exe')
            MachineWide  = ($rootDir -match '^[A-Z]:\\Program Files')
        }
    }
    return $out
}

# ══════════════════════════════════════════════════════════════
# 2. 自动探测计划任务 / 服务
# ══════════════════════════════════════════════════════════════
function Get-WpsTasks {
    Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object {
        $b = ($_.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -join ' '
        $b -match 'ksolaunch|wpsupdate|kingsoft\\.*wps|WPS Office'
    }
}

function Get-WpsServices {
    Get-CimInstance Win32_Service -ErrorAction SilentlyContinue |
        Where-Object { $_.PathName -match 'Kingsoft|\\WPS' }
}

# ══════════════════════════════════════════════════════════════
# 3. 守卫壳（与原机同款：token 精确匹配 + 图标 + 日志）
# ══════════════════════════════════════════════════════════════
$ShimSource = @'
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

internal static class WpsLaunchGuard
{
    // token 精确匹配：绝不使用子串包含（历史事故：/prometheus、from=taskbar 被误伤）
    private static readonly string[] BlockedCores =
    {
        "wpsupdate", "createtask", "repairtask", "from=task", "source=task"
    };

    private static string LogPath
    {
        get
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Kingsoft\wps-guard.log");
        }
    }

    private static void Log(string msg)
    {
        try
        {
            string p = LogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            var fi = new FileInfo(p);
            if (fi.Exists && fi.Length > 262144) fi.Delete();
            File.AppendAllText(p,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + msg + Environment.NewLine,
                Encoding.UTF8);
        }
        catch { }
    }

    private static bool IsBlocked(string argsJoined)
    {
        if (string.IsNullOrEmpty(argsJoined)) return false;
        foreach (var raw in argsJoined.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string core = raw.TrimStart('-', '/').ToLowerInvariant();
            foreach (var b in BlockedCores) if (core == b) return true;
            if (core.Contains("autostart")) return true;
        }
        return false;
    }

    private static int Main(string[] args)
    {
        var sb = new StringBuilder();
        foreach (var a in args) sb.Append(a).Append(' ');
        string joined = sb.ToString().Trim();

        if (IsBlocked(joined))
        {
            Log("BLOCKED  args=[" + joined + "]");
            return 0;
        }

        string dir = null;
        try { dir = Path.GetDirectoryName(typeof(WpsLaunchGuard).Assembly.Location); } catch { }

        string target = ResolvePortal(dir);
        if (target == null) { Log("NO-TARGET args=[" + joined + "] dir=[" + dir + "]"); return 0; }

        try
        {
            var psi = new ProcessStartInfo(target)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(target),
                Arguments = joined
            };
            Process.Start(psi);
            Log("LAUNCH   args=[" + joined + "] -> " + target);
        }
        catch (Exception ex)
        {
            Log("FAIL     args=[" + joined + "] target=[" + target + "] err=" + ex.Message);
        }
        return 0;
    }

    private static string ResolvePortal(string root)
    {
        if (string.IsNullOrEmpty(root)) return null;
        try
        {
            string best = null; Version bestVer = null;
            foreach (var d in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(d);
                if (!Regex.IsMatch(name, @"^\d+(\.\d+)+$")) continue;
                Version v; if (!Version.TryParse(name, out v)) continue;
                foreach (var c in new[] { Path.Combine(d, "office6", "wpsoffice.exe"), Path.Combine(d, "office6", "wps.exe") })
                {
                    if (!File.Exists(c)) continue;
                    if (bestVer == null || v > bestVer) { bestVer = v; best = c; }
                    break;
                }
            }
            if (best != null) return best;
            var real = Path.Combine(root, "ksolaunch.real.exe");
            if (File.Exists(real)) return real;
        }
        catch { }
        return null;
    }
}
'@

function New-GuardShim {
    param([string]$SourceExe, [string]$WorkDir)
    $csc = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $csc) { Say '未找到 csc.exe，无法编译守卫壳' 'ERR'; return $null }

    $cs  = Join-Path $WorkDir 'WpsLaunchGuard.cs'
    $ico = Join-Path $WorkDir 'wps.ico'
    $out = Join-Path $WorkDir 'ksolaunch.guard.exe'
    Set-Content $cs -Value $ShimSource -Encoding UTF8

    # 从原版 exe 提图标（失败就不带图标，不影响功能）
    if (-not (Test-Path $ico)) { try { New-IcoFromExe -Exe $SourceExe -Out $ico | Out-Null } catch { } }

    $args = @('/nologo', '/target:winexe', '/optimize+', '/platform:anycpu', "/out:$out")
    if (Test-Path $ico) { $args += "/win32icon:$ico" }
    $args += $cs
    & $csc @args 2>&1 | Out-Null
    if (Test-Path $out) { return $out }
    return $null
}

function New-IcoFromExe {
    param([string]$Exe, [string]$Out)
    Add-Type -AssemblyName System.Drawing
    if (-not ('IconGrab' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class IconGrab
{
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern uint PrivateExtractIcons(string f, int i, int cx, int cy, IntPtr[] h, uint[] id, uint n, uint fl);
    [DllImport("user32.dll", SetLastError=true)]
    public static extern bool DestroyIcon(IntPtr h);
}
'@
    }
    $entries = @()
    foreach ($s in 16, 32, 48, 256) {
        $h = New-Object IntPtr[] 1; $ids = New-Object uint32[] 1
        $n = [IconGrab]::PrivateExtractIcons($Exe, 0, $s, $s, $h, $ids, 1, 0)
        if ($n -lt 1 -or $h[0] -eq [IntPtr]::Zero) { continue }
        try {
            $bmp = [System.Drawing.Icon]::FromHandle($h[0]).ToBitmap()
            $rs = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $g = [System.Drawing.Graphics]::FromImage($rs)
            $g.InterpolationMode = 'HighQualityBicubic'; $g.DrawImage($bmp, 0, 0, $s, $s); $g.Dispose()
            $ms = New-Object System.IO.MemoryStream; $bw = New-Object System.IO.BinaryWriter($ms)
            $xor = $s * $s * 4
            $andRow = [int][Math]::Ceiling($s / 8.0); $andRow += (4 - ($andRow % 4)) % 4
            $and = $andRow * $s
            $bw.Write([uint32]40); $bw.Write([int32]$s); $bw.Write([int32]($s * 2))
            $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]0)
            $bw.Write([uint32]($xor + $and)); $bw.Write([int32]0); $bw.Write([int32]0)
            $bw.Write([uint32]0); $bw.Write([uint32]0)
            for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $c = $rs.GetPixel($x, $y); $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A) } }
            $bw.Write((New-Object byte[] $and)); $bw.Flush()
            $entries += [pscustomobject]@{ Size = $s; Bytes = $ms.ToArray() }
            $bw.Dispose(); $ms.Dispose(); $rs.Dispose(); $bmp.Dispose()
        } finally { [void][IconGrab]::DestroyIcon($h[0]) }
    }
    if (-not $entries) { throw "该 exe 没有可提取的图标" }
    $fs = [System.IO.File]::Create($Out); $w = New-Object System.IO.BinaryWriter($fs)
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$entries.Count)
    $off = 6 + 16 * $entries.Count
    foreach ($e in $entries) {
        $d = if ($e.Size -ge 256) { 0 } else { $e.Size }
        $w.Write([byte]$d); $w.Write([byte]$d); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$e.Bytes.Length); $w.Write([uint32]$off)
        $off += $e.Bytes.Length
    }
    foreach ($e in $entries) { $w.Write($e.Bytes) }
    $w.Flush(); $w.Dispose(); $fs.Dispose()
    return $Out
}

# ══════════════════════════════════════════════════════════════
# 4. 主流程
# ══════════════════════════════════════════════════════════════
$modeText = '仅检测'
if ($Restore) { $modeText = '恢复原装' }
elseif ($Apply) { $modeText = '执行封锁' }
if ($ProcessModeStatus) { $modeText = '进程清理状态' }
if ($BackupList) { $modeText = '备份清单' }
if ($RestoreBackup) { $modeText = '从备份恢复' }
if ($RestoreProcessMode -and -not $Restore -and -not $ProcessModeStatus) { $modeText = '卸载进程清理守护' }
if ($ProcessMode) { $modeText = '进程清理（' + $ProcessMode + '）' }
Say ("模式: " + $modeText + $(if ($DryRun) { ' (演练)' } else { '' }))
Say ("用户: $Me    管理员: $isAdmin")

# ── v2.0 参数校验 ──
if ($AutostartMode -ne 'all' -and $AutostartMode -ne 'keep-cloud') {
    Say ('「-AutostartMode」只接受 all 或 keep-cloud，收到: ' + $AutostartMode) 'ERR'
    exit 2
}
if ($WithUpgrade -and -not $RestoreBackup) {
    Say '「-WithUpgrade」只能与「-RestoreBackup」一起使用' 'ERR'
    exit 2
}

# ── v2.0 独立动作：这些动作不需要探测 WPS 布局，先处理完直接退出 ──
if ($ProcessModeStatus) {
    $rc = Show-ProcessGuardStatus
    Say ("日志: " + $Log)
    exit $rc
}
if ($BackupList) {
    $rc = Show-BackupList
    Say ("日志: " + $Log)
    exit $rc
}
if ($RestoreBackup) {
    if ($DryRun) { $rc = Restore-BackupVersion -Spec $RestoreBackup -WhatIfOnly }
    else { $rc = Restore-BackupVersion -Spec $RestoreBackup }
    Say ("日志: " + $Log)
    exit $rc
}
# -ProcessMode 是独立动作（v2.0 冻结语义）：只做进程清理，忽略 -Apply。
# 以前写成「必须与 -Apply 一起用」，结果只想装守护的人把「关闭自启」也一起做了（QA S3）。
if ($ProcessMode) {
    if ($Apply) {
        Say '检测到 -ProcessMode：本次只处理进程清理，已忽略 -Apply，不会执行「关闭自启」。' 'WARN'
        Say '  想同时封锁请分两步：先 .\WPS-Autostart-Portable.ps1 -Apply，再 .\WPS-Autostart-Portable.ps1 -ProcessMode all' 'WARN'
    }
    if ($DryRun) { $rc = Install-ProcessGuard -Mode $ProcessMode -WhatIfOnly }
    else { $rc = Install-ProcessGuard -Mode $ProcessMode }
    Say ("日志: " + $Log)
    exit $rc
}
if ($RestoreProcessMode -and -not $Restore) {
    if ($DryRun) { $rc = Uninstall-ProcessGuard -WhatIfOnly }
    else { $rc = Uninstall-ProcessGuard }
    Say ("日志: " + $Log)
    exit $rc
}

Step "探测 WPS 安装布局"
$layouts = @(Get-WpsLayout)
if (-not $layouts) { Say '没有找到任何 WPS 安装，退出' 'ERR'; exit 1 }
foreach ($l in $layouts) {
    Say ("版本目录 : " + $l.VersionDir) 'OK'
    Say ("  安装根   : " + $l.RootDir + $(if ($l.MachineWide) { '   [全局安装]' } else { '   [用户级安装]' }))
    Say ("  office6  : " + (Test-Path $l.Office6))
    Say ("  wtoolex  : " + (Test-Path $l.Wtoolex))
    Say ("  根启动器 : " + (Test-Path $l.LauncherRoot))
    Say ("  门户     : " + (Test-Path $l.Portal))
    if ($l.MachineWide -and -not $isAdmin) {
        Say "该安装位于 Program Files，必须管理员运行本脚本" 'ERR'
        $Fail++
    }
}

Step "探测计划任务"
$tasks = @(Get-WpsTasks)
if ($tasks) { $tasks | ForEach-Object { Say ("  " + $_.TaskPath + $_.TaskName + "  [" + $_.State + "]  " + (($_.Actions | ForEach-Object { $_.Execute }) -join '|')) 'WARN' } }
else { Say "  无 WPS 计划任务" 'OK' }

Step "探测服务"
$svcs = @(Get-WpsServices)
if ($svcs) { $svcs | ForEach-Object { Say ("  " + $_.Name + "  " + $_.State + " / " + $_.StartMode + "  " + $_.PathName) 'WARN' } }
else { Say "  无 WPS 服务" 'OK' }

# ── v2.0.1：只读状态（任务 / 服务 / 守卫壳 / 云标记项）──
if ($AutostartStatus) {
    Step 'v2.0.1 关闭自启状态（只读）'
    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        $rc = Invoke-ProjectExe $killer @('--autostart-status')
        Say ("日志: " + $Log)
        exit $rc
    }
    Say '未找到 WpsAutostartKiller.exe，用等价命令现场统计：' 'WARN'
    $cloudTasks = @($tasks | Where-Object { (Test-CloudMarked ($_.TaskName + ' ' + (($_.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -join ' '))) })
    Say ('  WPS 计划任务 : ' + @($tasks).Count + ' 条（其中云标记 ' + $cloudTasks.Count + ' 条）') 'INFO'
    foreach ($t in $tasks) { Say ('    - ' + $t.TaskName + $(if (Test-CloudMarked $t.TaskName) { '   [云]' } else { '' })) 'INFO' }
    if ($svcs) {
        foreach ($s in $svcs) { Say ('  WPS 服务     : ' + $s.Name + '  ' + $s.State + ' / ' + $s.StartMode) 'INFO' }
    } else { Say '  WPS 服务     : 无' 'INFO' }
    $rootLauncher = $null
    if ($layouts) { $rootLauncher = $layouts[0].LauncherRoot }
    if ($rootLauncher) {
        $realPath = Get-RealLauncherPath -Launcher $rootLauncher
        $isShim = Test-Path -LiteralPath $realPath
        Say ('  主入口       : ' + $rootLauncher + $(if ($isShim) { '   守卫壳已在位（原版存档存在）' } else { '   原版（未封锁）' })) 'INFO'
    }
    $cloudRun = 0; $cloudRunNames = @()
    foreach ($k in @(
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run',
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run'
    )) {
        if (-not (Test-Path $k)) { continue }
        (Get-ItemProperty $k).PSObject.Properties |
            Where-Object { $_.Name -notmatch '^PS' -and "$($_.Value)" -match 'wps|kingsoft|ksolaunch' } |
            ForEach-Object {
                if (Test-CloudMarked ($_.Name + ' ' + "$($_.Value)")) { $cloudRun++; $cloudRunNames += $_.Name }
            }
    }
    Say ('  Run/RunOnce  : 命中 WPS 相关 ' + $cloudRun + ' 条云标记项' + $(if ($cloudRunNames) { '（' + ($cloudRunNames -join ', ') + '）' } else { '' })) 'INFO'
    Say ('  云标记正则   : ' + $script:CloudRegex) 'INFO'
    Say '  提示：-Apply 默认 all（全关）；-Apply -AutostartMode keep-cloud 保留云同步/云盘自启。' 'INFO'
    Say ("日志: " + $Log)
    exit 0
}
# ── 恢复模式 ──
if ($Restore) {
    Step "恢复原装"
    if (-not $BackupDir) {
        $BackupDir = Get-ChildItem $Base -Directory -Filter 'portable-backup-*' | Sort-Object Name -Descending |
                     Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $BackupDir -or -not (Test-Path $BackupDir)) { Say "找不到备份目录" 'ERR'; exit 1 }
    Say ("使用备份: " + $BackupDir)
    $man = Get-Content (Join-Path $BackupDir 'manifest.json') -Raw | ConvertFrom-Json

    foreach ($f in $man.Files) {
        if (-not $DryRun) {
            icacls $f /remove:d "$Me" 2>&1 | Out-Null
            icacls $f /remove:d "$env:USERNAME" 2>&1 | Out-Null
        }
        Say ("解除锁定: " + $f) 'OK'
    }
    # ── 还原主入口：ksolaunch.exe ← ksolaunch.real.exe ──
    # v2.0 修（QA S2）：① 路径必须用「目录 + 文件名去扩展名 + .real.exe」拼，不能 $launcher + '.real.exe'；
    #                  ② .real 上常残留 DENY(W,D)，改名/删除前先对 目录 + 两个文件 解 DENY；
    #                  ③ 复位后比对 SHA256（manifest.originalHash / hash-before.csv）。
    $launcher = $man.Launcher
    if (-not $launcher -and $layouts) { $launcher = $layouts[0].LauncherRoot }
    if ($launcher) {
        $real = Get-RealLauncherPath -Launcher $launcher
        $dir  = [System.IO.Path]::GetDirectoryName($launcher)
        Say ("主入口      : " + $launcher) 'INFO'
        Say ("原版存档    : " + $real + "   存在=" + (Test-Path -LiteralPath $real)) 'INFO'

        if ($DryRun) {
            Say ("[演练] 解 DENY: " + $dir + " / " + $launcher + " / " + $real) 'WARN'
            Say ("[演练] 删守卫壳 + 改名: " + $real + " → " + $launcher) 'WARN'
        } elseif (Test-Path -LiteralPath $real) {
            foreach ($p in @($dir, $launcher, $real)) {
                if (-not $p) { continue }
                if (-not (Test-Path -LiteralPath $p)) { continue }
                icacls "$p" /remove:d "$Me" 2>&1 | Out-Null
                icacls "$p" /remove:d "$env:USERNAME" 2>&1 | Out-Null
            }
            Say "已移除 DENY（目录 + 主入口 + 原版存档）" 'OK'

            try { Remove-Item -LiteralPath $launcher -Force -ErrorAction Stop }
            catch { Say ("删除守卫壳失败: " + $_.Exception.Message) 'WARN' }
            try {
                Move-Item -LiteralPath $real -Destination $launcher -Force -ErrorAction Stop
                Say ("原版启动器已复位: " + $real + " → " + $launcher) 'OK'
            } catch {
                Say ("改名失败（多半是 DENY 没解干净或文件被占用）: " + $_.Exception.Message) 'ERR'
                $Fail++
            }
        } else {
            Say "原版存档不存在 —— 可能已经是原版，或这份备份里没有它（跳过改名）" 'WARN'
        }

        if (-not $DryRun -and (Test-Path -LiteralPath $launcher)) {
            $base = Get-BaselineLauncherHash -BackupDir $BackupDir -Launcher $launcher -Manifest $man
            $now  = (Get-FileHash -LiteralPath $launcher -Algorithm SHA256).Hash
            Say ("当前 SHA256 : " + $now) 'INFO'
            if ($base) {
                Say ("基线 SHA256 : " + $base) 'INFO'
                if ($now -ieq $base) { Say "SHA256 一致 ✔ 主入口已还原为原版" 'OK' }
                else {
                    Say "SHA256 不一致 ✘ 主入口可能仍是守卫壳，或被 WPS 升级替换过" 'ERR'
                    $Fail++
                }
            } else {
                Say "备份里没有 originalHash / hash-before.csv 基线，无法比对（老备份属正常）" 'WARN'
            }
        }
    } else {
        Say "manifest 里没有 launcherRoot，现场也没探测到主入口 —— 跳过主入口还原" 'WARN'
    }
    foreach ($x in Get-ChildItem $BackupDir -Filter '*.xml' -ErrorAction SilentlyContinue) {
        if ($DryRun) { Say ("[演练] 重建任务 " + $x.BaseName) 'WARN'; continue }
        try { Register-ScheduledTask -Xml (Get-Content $x.FullName -Raw) -TaskName $x.BaseName -Force -ErrorAction Stop | Out-Null; Say ("重建任务: " + $x.BaseName) 'OK' }
        catch { Say ("重建任务 " + $x.BaseName + " 失败: " + $_.Exception.Message) 'WARN' }
    }
    foreach ($s in $man.Services) {
        if ($DryRun) { continue }
        sc.exe config $s.Name start= $s.OriginalStartMode 2>&1 | Out-Null
        Say ("服务 " + $s.Name + " 恢复为 " + $s.OriginalStartMode) 'OK'
    }
    # v2.0：-Restore 同时带 -RestoreProcessMode 时，顺带卸载守护（该功能不改 WPS 文件，卸载即原状）
    if ($RestoreProcessMode) {
        if ($DryRun) { Uninstall-ProcessGuard -WhatIfOnly | Out-Null }
        else { Uninstall-ProcessGuard | Out-Null }
    }
    Write-Host ""
    if ($Fail -eq 0) {
        Say "恢复完成。建议重启一次。" 'OK'
        exit 0
    }
    Say ("恢复完成，但有 $Fail 个失败项（见上面的 ERR），请按提示处理后重跑。") 'WARN'
    exit 1
}

# ── 仅检测 ──
if (-not $Apply) {
    Step "检测结论"
    Say "以上是探测结果。要执行封锁，加 -Apply 参数；要演练，加 -Apply -DryRun。" 'OK'
    Say ("完整日志: " + $Log)
    exit 0
}

# ── v2.0.1：-Apply 配 -AutostartMode 时，优先转调主程序 --kill-autostart（同一套两模式实现）──
# 只有显式给了 -AutostartMode 才走这条；只写 -Apply 时行为与 v2.0.0 完全一致（内置流程）。
if ($Apply -and $PSBoundParameters.ContainsKey('AutostartMode')) {
    Step ('v2.0.1 关闭自启（模式: ' + $AutostartMode + '）')
    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        if ($DryRun) { Show-Cmd ($killer + ' --kill-autostart ' + $AutostartMode); exit 0 }
        Say ('转调主程序：--kill-autostart ' + $AutostartMode + '（备份、日志、复核都由主程序完成）') 'INFO'
        $rc = Invoke-ProjectExe $killer @('--kill-autostart', $AutostartMode)
        exit $rc
    }
    Say '未找到 WpsAutostartKiller.exe，回退到脚本内置封锁流程（按模式过滤云相关项）。' 'WARN'
    if ($AutostartMode -eq 'keep-cloud') {
        Say '  keep-cloud：保留 wpscloudsvr 服务与云标记任务/Run 项，跳过「WPS Cloud Files\update」目录锁。' 'INFO'
    }
}
# ── 执行封锁 ──
$WorkDir = Join-Path $Base '.work'
New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
$BackupDir = Join-Path $Base ("portable-backup-" + $Stamp)
New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null

Step "0. 备份现场"
$manifest = [pscustomobject]@{
    CreatedAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    User      = $Me
    Files     = @()
    Launcher  = $null
    OriginalHash = $null
    Tasks     = @()
    Services  = @()
}
foreach ($l in $layouts) {
    $cands = @(
        $l.LauncherRoot, ($l.LauncherRoot -replace '\.exe$', '.real.exe'),
        $l.LauncherO6,
        (Join-Path $l.Wtoolex 'wpsupdate.exe'),
        (Join-Path $l.Wtoolex 'updateself.exe'),
        (Join-Path $l.Wtoolex 'updatepolicy.exe'),
        $l.RootDir
    ) | Where-Object { $_ -and (Test-Path $_) }
    $manifest.Files = @($manifest.Files) + $cands
    # 首次运行才记录"原版"哈希；real 已存在说明之前锁过，直接用 real 的值
    if (Test-Path $l.LauncherRoot) {
        if (Test-Path ($l.LauncherRoot -replace '\.exe$', '.real.exe')) {
            $manifest.OriginalHash = (Get-FileHash ($l.LauncherRoot -replace '\.exe$', '.real.exe') -Algorithm SHA256).Hash
            $manifest.Launcher = $null    # 已是锁定状态，无需再换
        } else {
            $manifest.OriginalHash = (Get-FileHash $l.LauncherRoot -Algorithm SHA256).Hash
            $manifest.Launcher = $l.LauncherRoot
        }
    }
}
$manifest.Files | ForEach-Object { Say ("  备份关注: " + $_) 'INFO' }
icacls ($manifest.Files) 2>&1 | Out-File (Join-Path $BackupDir 'acl-before.txt') -Encoding UTF8
if ($manifest.OriginalHash) { Say ("  原版哈希基线: " + $manifest.OriginalHash) 'OK' }

$taskXmls = @()
foreach ($t in $tasks) {
    try {
        $xml = Export-ScheduledTask -TaskName $t.TaskName -TaskPath $t.TaskPath -ErrorAction Stop
        if ($xml) { Set-Content (Join-Path $BackupDir ($t.TaskName + '.xml')) $xml -Encoding UTF8; $taskXmls += $t.TaskName; Say ("  备份任务: " + $t.TaskName) 'OK' }
    } catch { Say ("  备份任务 " + $t.TaskName + " 失败（可能是权限限制）: " + $_.Exception.Message) 'WARN' }
}
$manifest.Services = @($svcs | ForEach-Object { [pscustomobject]@{ Name = $_.Name; OriginalStartMode = $(switch ($_.StartMode) { 'Auto' { 'auto' } 'Manual' { 'demand' } 'Disabled' { 'disabled' } default { 'demand' } }) } })
$manifest | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $BackupDir 'manifest.json') -Encoding UTF8

if ($DryRun) {
    Step "演练结束"
    Say "以上为将要执行的动作。去掉 -DryRun 即真正执行。" 'OK'
    exit 0
}

Step "1. 结束 WPS 进程"
if ($SkipKill) { Say "已跳过" 'WARN' }
else {
    $names = @('wps','wpsoffice','wpscloudsvr','wpscloudlaunch','wpscenter','wpslingxi','ksolaunch','wpsupdate','updateself','promecefpluginhost')
    if ($AutostartMode -eq 'keep-cloud') {
        $names = $names | Where-Object { -not (Test-CloudMarked $_) }
        Say '  keep-cloud：保留 wpscloudsvr / wpscloudlaunch 进程' 'INFO'
    }
    $n = 0
    Get-Process -Name $names -ErrorAction SilentlyContinue | ForEach-Object { try { Stop-Process -Id $_.Id -Force -ErrorAction Stop; $n++ } catch {} }
    Say ("  已结束 $n 个进程") 'OK'
}

Step "2. 禁用并删除 WPS 计划任务"
foreach ($t in $tasks) {
    $blob = $t.TaskName + ' ' + (($t.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -join ' ')
    if ($AutostartMode -eq 'keep-cloud' -and (Test-CloudMarked $blob)) {
        Say ("  保留（云标记）: " + $t.TaskName) 'INFO'
        continue
    }
    try { Disable-ScheduledTask -TaskName $t.TaskName -TaskPath $t.TaskPath -ErrorAction Stop | Out-Null; Say ("  已禁用: " + $t.TaskName) 'OK' } catch { Say ("  禁用 " + $t.TaskName + " 失败: " + $_.Exception.Message) 'WARN' }
    try { Unregister-ScheduledTask -TaskName $t.TaskName -TaskPath $t.TaskPath -Confirm:$false -ErrorAction Stop; Say ("  已删除: " + $t.TaskName) 'OK' } catch { Say ("  删除 " + $t.TaskName + " 需管理员或 DACL 受限，已保留禁用状态") 'WARN' }
}

Step "3. 清扫 Run / RunOnce / 启动文件夹"
foreach ($k in @(
    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run',
    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce',
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run',
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run'
)) {
    if (-not (Test-Path $k)) { continue }
    (Get-ItemProperty $k).PSObject.Properties |
        Where-Object { $_.Name -notmatch '^PS' -and "$($_.Value)" -match 'wps|kingsoft|ksolaunch' } |
        ForEach-Object {
            if ($AutostartMode -eq 'keep-cloud' -and (Test-CloudMarked ($_.Name + ' ' + "$($_.Value)"))) {
                Say ("  保留（云标记）: " + $_.Name) 'INFO'
                return
            }
            try { Remove-ItemProperty $k -Name $_.Name -Force -ErrorAction Stop; Say ("  已删 " + $k + " :: " + $_.Name) 'OK' } catch { Say ("  删除 " + $_.Name + " 失败") 'WARN' }
        }
}
Say "  完成" 'OK'

Step "4. 换守卫壳（仅当存在根启动器）"
foreach ($l in $layouts) {
    if ($manifest.Launcher -ne $l.LauncherRoot) { Say ("  " + $l.LauncherRoot + " 已是锁定状态或不存在，跳过") 'INFO'; continue }
    $shim = New-GuardShim -SourceExe $l.LauncherRoot -WorkDir $WorkDir
    if (-not $shim) { Say "  守卫壳编译失败，跳过" 'ERR'; $Fail++; continue }
    icacls $l.RootDir /remove:d "$Me" 2>&1 | Out-Null
    icacls $l.LauncherRoot /remove:d "$Me" 2>&1 | Out-Null
    $real = $l.LauncherRoot -replace '\.exe$', '.real.exe'
    Move-Item $l.LauncherRoot $real -Force -ErrorAction SilentlyContinue
    Copy-Item $shim $l.LauncherRoot -Force -ErrorAction SilentlyContinue
    Say ("  守卫壳已落位: " + $l.LauncherRoot) 'OK'
}

Step "5. 文件级 DENY (X,WD,AD,WEA,WA,DE)"
$lockExec = @()
foreach ($l in $layouts) {
    $lockExec += $l.LauncherO6
    $lockExec += @('wpsupdate.exe','updateself.exe','updatepolicy.exe') | ForEach-Object { Join-Path $l.Wtoolex $_ }
}
$lockExec = $lockExec | Where-Object { $_ -and (Test-Path $_) }
foreach ($f in $lockExec) {
    icacls $f /deny "${Me}:(X,WD,AD,WEA,WA,DE)" 2>&1 | Out-Null
    $okay = (icacls $f 2>&1 | Out-String) -match 'DENY'
    Say ("  " + (Split-Path $f -Leaf) + " @ " + (Split-Path (Split-Path $f -Parent) -Leaf)) $(if ($okay) { 'OK' } else { 'ERR' })
    if (-not $okay) { $Fail++ }
}
foreach ($l in $layouts) {
    foreach ($f in @($l.LauncherRoot, ($l.LauncherRoot -replace '\.exe$', '.real.exe'))) {
        if (-not (Test-Path $f)) { continue }
        icacls $f /deny "${Me}:(WD,AD,WEA,WA,DE)" 2>&1 | Out-Null
        Say ("  " + (Split-Path $f -Leaf) + " 可执行但禁改禁删") 'OK'
    }
}

Step "6. 目录级 DENY (WD,AD)"
foreach ($l in $layouts) {
    foreach ($d in @($l.RootDir, (Join-Path $env:LOCALAPPDATA 'Kingsoft\WPS Cloud Files\update')) | Where-Object { $_ -and (Test-Path $_) }) {
        if ($AutostartMode -eq 'keep-cloud' -and (Test-CloudMarked $d)) {
            Say ("  保留（云目录，不锁）: " + $d) 'INFO'
            continue
        }
        icacls $d /deny "${Me}:(WD,AD)" 2>&1 | Out-Null
        Say ("  " + $d) 'OK'
    }
}

Step "7. 服务启动类型改为 Disabled"
if ($AutostartMode -eq 'keep-cloud') {
    Say '  keep-cloud：保留云服务，未改动（启动类型与运行状态一律不动）' 'INFO'
}
foreach ($s in $svcs) {
    if ($AutostartMode -eq 'keep-cloud' -and (Test-CloudMarked $s.Name)) { continue }
    if ($isAdmin) {
        sc.exe config $s.Name start= disabled 2>&1 | Out-Null
        sc.exe stop $s.Name 2>&1 | Out-Null
        Say ("  " + $s.Name + " -> Disabled") 'OK'
    } else {
        Say ("  " + $s.Name + " 需要管理员，跳过（手动: sc.exe config " + $s.Name + " start= disabled）") 'WARN'
    }
}

Step "8. 复核"
$leftTasks = @(Get-WpsTasks)
Say ("  剩余 WPS 任务: " + $leftTasks.Count) $(if ($leftTasks.Count -eq 0) { 'OK' } else { 'WARN' })
$leftDeny = 0
foreach ($f in $lockExec) { if ((icacls $f 2>&1 | Out-String) -match 'DENY') { $leftDeny++ } }
Say ("  载荷锁: $leftDeny / " + $lockExec.Count) $(if ($leftDeny -eq $lockExec.Count) { 'OK' } else { 'ERR' })

Write-Host ""
if ($Fail -eq 0) { Say "完成，0 失败项。" 'OK' } else { Say ("完成，$Fail 个失败项，见日志。") 'WARN' }
Say ("备份: " + $BackupDir)
Say ("日志: " + $Log)
Say "回滚: .\WPS-Autostart-Portable.ps1 -Restore"
Say "进程清理（独立动作）: .\WPS-Autostart-Portable.ps1 -ProcessMode all|keep-sync|off"
Say "查看守护状态:         .\WPS-Autostart-Portable.ps1 -ProcessModeStatus"
