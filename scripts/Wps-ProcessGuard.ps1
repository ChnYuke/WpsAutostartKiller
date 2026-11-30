#requires -Version 5.1
<#
    Wps-ProcessGuard.ps1
    =====================================================================
    v2.0 进程清理守护（Process Guard）的命令行包装。

    它只做三件事：
      1. 校验参数（动作互斥、模式合法、宽限期范围）
      2. 定位/编译 WpsProcessGuard.exe
         dist\WpsProcessGuard.exe  →  %LOCALAPPDATA%\Kingsoft\WpsAutostartKiller\bin\
         →  ..\src\WpsProcessGuard.cs（用系统自带 csc.exe 现场编译）
      3. 转调统一实现：
         安装/卸载/状态 → WpsAutostartKiller.exe --guard-install / --guard-uninstall / --guard-status
         立即清理一次   → WpsProcessGuard.exe --once --mode=… --grace=…
         主程序缺失时    用 schtasks / taskkill 等价命令，并把每一行命令打印出来

    **本脚本不实现窗口检测、不实现"哪些进程算 WPS"的判定** —— 那套逻辑只有一份，
    在 WpsProcessGuard.exe 里，避免双实现漂移。

    用法：
        .\Wps-ProcessGuard.ps1 -Status                      # 看状态（模式/任务/守护/心跳/上次清理）
        .\Wps-ProcessGuard.ps1 -Install -Mode all           # 装守护：关掉 WPS 后清掉全部相关进程
        .\Wps-ProcessGuard.ps1 -Install -Mode keep-sync     # 装守护：保留 wpscloudsvr 同步与云盘
        .\Wps-ProcessGuard.ps1 -Install -Mode all -Grace 5  # 宽限期改成 5 秒（默认 1，范围 0-120；0 = 关窗立即清理）
        .\Wps-ProcessGuard.ps1 -Install -Mode all -Trigger resident   # 改回常驻（v2.0.0 旧行为，不推荐）
        .\Wps-ProcessGuard.ps1 -Once -Mode all              # 不装守护，立即按模式清理一次
        .\Wps-ProcessGuard.ps1 -Uninstall                   # 卸载守护（= 恢复原状）
        任意动作加 -DryRun                                  # 只打印将要执行的命令，不执行

    触发方式（v2.0.1 起默认「按需」）：
        ondemand  WPS 启动时由守卫壳立即拉起，清理完自动退出；平时靠计划任务「登录 + 每分钟」唤醒。
                  WPS 未运行时通常看不到 WpsProcessGuard 进程（任务实例存在 <1s 属正常）。
        resident  旧的常驻行为：装了就一直挂在后台。只有你确实需要「随时盯着」时才用。

    退出码：0 = 成功；1 = 运行失败；2 = 参数/环境错误。

    与 GUI / WPS-Autostart-Portable.ps1 完全互通：同一套任务名 WpsProcessGuard_<用户名>、
    同一个状态目录 %LOCALAPPDATA%\Kingsoft\WpsAutostartKiller、同一份 guard.json。
#>
[CmdletBinding()]
param(
    # 动作（四选一）
    [switch]$Status,
    [switch]$Install,
    [switch]$Uninstall,
    [switch]$Once,

    # 清理模式：all = 全清；keep-sync = 保留 wpscloudsvr / wpscloudlaunch
    [string]$Mode,

    # 宽限期（秒）：WPS 窗口全部关闭后等这么久再动手。默认 1；0 = 关窗立即清理。
    # 注意：与「启动残留清理」无关，那条固定等 max(grace,5) 秒。
    [int]$Grace = 1,

    # 触发方式（v2.0.1）：ondemand = 按需（默认，WPS 启动时拉起、清理完退出；任务每分钟唤醒一次）
    #                 resident = 常驻（v2.0.0 旧行为，一直挂在后台）
    [string]$Trigger = 'ondemand',

    # 演练：只打印命令与目标路径，不执行任何动作
    [switch]$DryRun
)

$ErrorActionPreference = 'Continue'
$Base  = Split-Path -Parent $MyInvocation.MyCommand.Path
$Stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$Log   = Join-Path $Base ('guard-script-' + $Stamp + '.log')

$RepoRoot      = Split-Path $Base -Parent
$StateDir      = Join-Path $env:LOCALAPPDATA 'Kingsoft\WpsAutostartKiller'
$GuardBinDir   = Join-Path $StateDir 'bin'
$GuardBinExe   = Join-Path $GuardBinDir 'WpsProcessGuard.exe'
$GuardConfig   = Join-Path $StateDir 'guard.json'
$GuardState    = Join-Path $StateDir 'guard-state.json'
$GuardLog      = Join-Path $StateDir 'guard.log'
$GuardTaskName = 'WpsProcessGuard_' + $env:USERNAME

$ModeAll = 'all'
$ModeKeepSync = 'keep-sync'
$ValidModes = @($ModeAll, $ModeKeepSync)

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator)

# 调用外部 exe 的超时（秒）。超过就 kill 并报错，绝不无限等。
$script:ProcTimeoutSeconds = 30

function Say {
    param([string]$M, [string]$L = 'INFO')
    $c = @{ OK = 'Green'; WARN = 'Yellow'; ERR = 'Red'; STEP = 'Cyan'; INFO = 'Gray' }[$L]
    if (-not $c) { $c = 'Gray' }
    $line = "[{0}] [{1}] {2}" -f (Get-Date -Format 'HH:mm:ss'), $L, $M
    Write-Host $line -ForegroundColor $c
    Add-Content $Log $line -Encoding UTF8
}
function Step($t) { Write-Host ""; Say ("=" * 6 + " " + $t) 'STEP' }
function Show-Cmd {
    param([string]$Command)
    Write-Host ('  > ' + $Command) -ForegroundColor DarkCyan
    Add-Content $Log ('  > ' + $Command) -Encoding UTF8
}

function Show-Usage {
    Write-Host ''
    Write-Host 'Wps-ProcessGuard.ps1 —— WPS 进程清理守护命令行包装（v2.0.1）' -ForegroundColor Cyan
    Write-Host ''
    Write-Host '用法（四个动作必须选且只能选一个）：'
    Write-Host '  .\Wps-ProcessGuard.ps1 -Status'
    Write-Host '  .\Wps-ProcessGuard.ps1 -Install -Mode all|keep-sync [-Grace 1] [-Trigger ondemand|resident]'
    Write-Host '  .\Wps-ProcessGuard.ps1 -Uninstall'
    Write-Host '  .\Wps-ProcessGuard.ps1 -Once -Mode all|keep-sync [-Grace 1]'
    Write-Host ''
    Write-Host '宽限期：默认 1 秒，可调 0-120；0 = 关掉 WPS 立即清理。'
    Write-Host '        （与「开机残留清理」无关：那条固定等 max(grace,5) 秒。）'
    Write-Host '触发方式（默认 ondemand）：'
    Write-Host '  ondemand  按需：WPS 启动时由守卫壳拉起，清理完自动退出；平时靠任务「登录 + 每分钟」唤醒'
    Write-Host '  resident  常驻：装了就一直挂着（v2.0.0 旧行为，不推荐）'
    Write-Host ''
    Write-Host '模式说明：'
    Write-Host '  all        关闭 WPS 窗口后结束全部 WPS 相关进程（含 wpscloudsvr / wpscloudlaunch）'
    Write-Host '  keep-sync  只结束编辑器与周边进程，保留 wpscloudsvr / wpscloudlaunch（同步与云盘）'
    Write-Host ''
    Write-Host '可选：任意动作加 -DryRun 只打印命令不执行。'
    Write-Host '退出码：0 成功 / 1 运行失败 / 2 参数或环境错误。'
    Write-Host ''
}

function Find-ProjectExe {
    param([string]$Leaf)
    $cands = @(
        (Join-Path $Base $Leaf),
        (Join-Path $RepoRoot ('dist\' + $Leaf)),
        (Join-Path $RepoRoot $Leaf),
        (Join-Path $GuardBinDir $Leaf)
    )
    foreach ($c in $cands) {
        if ($c -and (Test-Path -LiteralPath $c)) { return (Resolve-Path -LiteralPath $c).Path }
    }
    return $null
}

# dist\WpsProcessGuard.exe → 状态目录 bin\ → 用 src\WpsProcessGuard.cs 现场编译
function Get-GuardExe {
    $hit = Find-ProjectExe 'WpsProcessGuard.exe'
    if ($hit) { return $hit }

    $cs = @(
        (Join-Path $RepoRoot 'src\WpsProcessGuard.cs'),
        (Join-Path $RepoRoot 'assets\WpsProcessGuard.cs')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $cs) {
        Say '找不到 WpsProcessGuard.exe，也找不到 src\WpsProcessGuard.cs，无法继续' 'ERR'
        Say ('期望位置之一：' + (Join-Path $RepoRoot 'dist\WpsProcessGuard.exe') + ' 或 ' + $GuardBinExe) 'ERR'
        return $null
    }

    $csc = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $csc) { Say '未找到 csc.exe（.NET Framework 4.x 缺失？），无法现场编译' 'ERR'; return $null }

    New-Item -ItemType Directory -Path $GuardBinDir -Force | Out-Null
    $cargs = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001', ('/out:' + $GuardBinExe), $cs)
    Say ('编译守护程序: ' + $csc + ' ' + ($cargs -join ' ')) 'STEP'
    & $csc @cargs 2>&1 | ForEach-Object { Say ('  ' + $_) 'INFO' }
    if (Test-Path -LiteralPath $GuardBinExe) { Say ('已生成 ' + $GuardBinExe) 'OK'; return $GuardBinExe }
    Say '编译失败（见上面的 csc 输出）' 'ERR'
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

# 调用项目自带 exe，回显它的中文输出。
# 关键：不能用 StandardOutput.ReadToEnd() 等 EOF —— `--guard-install` 拉起的守护会继承输出句柄，
# ReadToEnd 永远等不到 EOF，脚本就挂死了（QA S1：-Install 卡 90s 不返回）。
# 改成 Start-Process -PassThru + 重定向到临时文件 + Wait-Process 超时，超时 kill 并报错。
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
# ── 状态 ──
function Show-GuardStatus {
    Step '进程清理状态'
    Say ('任务名: ' + $GuardTaskName) 'INFO'
    Say ('状态目录: ' + $StateDir) 'INFO'

    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        if ($DryRun) { Show-Cmd ($killer + ' --guard-status'); return 0 }
        return (Invoke-ProjectExe $killer @('--guard-status'))
    }

    $guard = Find-ProjectExe 'WpsProcessGuard.exe'
    if ($guard) {
        Say '未找到 WpsAutostartKiller.exe，改为直接问守护进程：' 'WARN'
        if ($DryRun) { Show-Cmd ($guard + ' --status'); return 0 }
        return (Invoke-ProjectExe $guard @('--status'))
    }

    Say '主程序与守护都不存在，改为读任务/进程/状态文件（等价命令）：' 'WARN'

    # v2.0.1：触发方式与当前阶段（按需模式看 phase，常驻模式看进程）
    $trig = '（未配置，按需 ondemand）'
    if (Test-Path -LiteralPath $GuardConfig) {
        $cfgText = Read-SharedText -Path $GuardConfig
        $m = [regex]::Match($cfgText, '"trigger"\s*:\s*"([^"]*)"')
        if ($m.Success -and $m.Groups[1].Value) { $trig = $m.Groups[1].Value }
    }
    $phase = '（无状态文件）'
    if (Test-Path -LiteralPath $GuardState) {
        $stText = Read-SharedText -Path $GuardState
        $m2 = [regex]::Match($stText, '"phase"\s*:\s*"([^"]*)"')
        if ($m2.Success -and $m2.Groups[1].Value) { $phase = $m2.Groups[1].Value }
    }
    Say ('  触发方式    : ' + $trig + '    （ondemand = 按需，WPS 启动时拉起、清理完退出；resident = 常驻）') 'INFO'
    Say ('  当前阶段    : ' + $phase + '    （monitoring / cleaning / exited）') 'INFO'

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

# 生成守护任务的 XML（UTF-16）。关键点：
#   ① LogonTrigger 里必须写 <UserId>当前用户</UserId>，缺了它这个触发器等于「任意用户登录」，
#      非提权注册会被拒（Access is denied，2026-11-29 本机实测）；
#   ② 按需模式（ondemand）动作是 `--auto`，触发器 = 登录 + 每分钟轮询；
#      常驻模式（resident）动作是 `--daemon`，触发器只有登录。
#      Task Scheduler 的重复间隔最小是 1 分钟（PT15S 会被拒），所以取 PT1M。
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

# ── 安装 ──
function Install-Guard {
    param([string]$Mode)
    Step ('安装守护（模式 ' + $Mode + '，宽限 ' + $Grace + ' 秒，触发 ' + $Trigger + '）')

    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        $kArgs = @('--guard-install', $Mode, ('--grace=' + $Grace), ('--trigger=' + $Trigger))
        if ($DryRun) { Show-Cmd ($killer + ' ' + ($kArgs -join ' ')); return 0 }
        $rc = Invoke-ProjectExe $killer $kArgs
        if ($rc -ne 0) {
            Say '安装没有成功。常见原因：' 'WARN'
            Say '  1) 缺 dist\WpsProcessGuard.exe → 跑 src\build.cmd，或把该 exe 与主程序放同一目录' 'WARN'
            Say '  2) 已有实例在跑但模式写不进去 → 先 -Uninstall 再 -Install' 'WARN'
            Say '  3) 只有 Program Files 全局安装、或系统策略禁止当前用户建任务时，才可能需要管理员' 'WARN'
        }
        return $rc
    }

    Say '未找到 WpsAutostartKiller.exe，改用 schtasks 等价命令安装（XML 方式，与程序一致）：' 'WARN'
    $guard = Get-GuardExe
    if (-not $guard) {
        Say '缺少 WpsProcessGuard.exe，安装中止（任务 XML 模板见手册 13.3.3）' 'ERR'
        return 1
    }
    $xmlFile = Join-Path $StateDir 'guard-task.xml'
    if ($Trigger -eq 'resident') {
        $start = 'Start-Process "' + $guard + '" -ArgumentList "--daemon","--mode=' + $Mode + '","--grace=' + $Grace + '" -WindowStyle Hidden'
    } else {
        $start = '（按需模式不常驻：无需手工启动；WPS 启动时由守卫壳拉起，平时由计划任务每分钟唤醒）'
    }
    Show-Cmd ('# 1) 生成 UTF-16 任务 XML → ' + $xmlFile)
    Show-Cmd ('schtasks /create /tn "' + $GuardTaskName + '" /xml "' + $xmlFile + '" /f')
    Show-Cmd $start
    Say '别用 schtasks /tr … /sc onlogon 形式：那种写法的登录触发器属于「任意用户」，非提权会被拒（Access is denied）。' 'INFO'
    if ($DryRun) { return 0 }

    New-Item -ItemType Directory -Path $StateDir -Force | Out-Null
    [pscustomobject]@{
        mode         = $Mode
        graceSeconds = $Grace
        trigger      = $Trigger
        taskName     = $GuardTaskName
        installedAt  = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        guardExe     = $guard
        version      = '2.0.1'
    } | ConvertTo-Json | Set-Content -LiteralPath $GuardConfig -Encoding UTF8
    Say ('已写配置: ' + $GuardConfig) 'OK'

    New-GuardTaskXml -Exe $guard -Mode $Mode -Grace $Grace -OutFile $xmlFile -Trigger $Trigger | Out-Null
    Say ('已生成任务 XML: ' + $xmlFile) 'OK'
    & cmd.exe /c ('schtasks /create /tn "' + $GuardTaskName + '" /xml "' + $xmlFile + '" /f') 2>&1 | ForEach-Object { Write-Host ('  ' + $_); Add-Content $Log ('  ' + $_) -Encoding UTF8 }

    if ($Trigger -eq 'resident') {
        Start-Process -FilePath $guard -ArgumentList @('--daemon', ('--mode=' + $Mode), ('--grace=' + $Grace)) -WindowStyle Hidden
        Start-Sleep -Milliseconds 800
        $n = @(Get-Process -Name 'WpsProcessGuard' -ErrorAction SilentlyContinue).Count
        Say ('守护进程数: ' + $n) $(if ($n -gt 0) { 'OK' } else { 'WARN' })
        if ($n -gt 0) { return 0 }
        Say '守护没有起来：任务若已注册会在下次登录时启动，也可手工执行上面的 Start-Process。' 'WARN'
        return 1
    }

    Say '按需模式已就绪：WPS 未运行时常驻进程数应为 0（计划任务每分钟唤醒一次，任务实例存在 <1s 属正常）。' 'OK'
    Say 'WPS 启动时由守卫壳（ksolaunch.exe）立即拉起；没装守卫壳的机器只能等下一分钟轮询，最坏约 60 秒。' 'INFO'
    return 0
}

# ── 卸载（= 恢复原状） ──
function Uninstall-Guard {
    Step '卸载守护（= 恢复原状）'
    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        if ($DryRun) { Show-Cmd ($killer + ' --guard-uninstall'); return 0 }
        $rc = Invoke-ProjectExe $killer @('--guard-uninstall')
        Say '说明：该功能不改 WPS 目录、不改注册表，卸载守护 + 删任务即恢复原状。' 'INFO'
        return $rc
    }

    Say '未找到 WpsAutostartKiller.exe，改用等价命令：' 'WARN'
    foreach ($c in @(
        ('schtasks /end /tn "' + $GuardTaskName + '"'),
        ('schtasks /delete /tn "' + $GuardTaskName + '" /f'),
        'taskkill /f /im WpsProcessGuard.exe'
    )) {
        Show-Cmd $c
        if ($DryRun) { continue }
        & cmd.exe /c $c 2>&1 | ForEach-Object { Write-Host ('  ' + $_); Add-Content $Log ('  ' + $_) -Encoding UTF8 }
    }
    if ($DryRun) { return 0 }
    foreach ($f in @($GuardConfig, $GuardState)) {
        if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue; Say ('已删除 ' + $f) 'OK' }
    }
    Say ('保留 ' + $GuardLog + '（审计）与 ' + $GuardBinExe + '（下次安装免复制）') 'INFO'
    $left = @(Get-Process -Name 'WpsProcessGuard' -ErrorAction SilentlyContinue).Count
    Say ('复查：守护进程数 ' + $left + '，guard.json 存在=' + (Test-Path -LiteralPath $GuardConfig)) $(if ($left -eq 0) { 'OK' } else { 'WARN' })
    return 0
}

# ── 立即清理一次 ──
function Invoke-Once {
    param([string]$Mode)
    Step ('立即清理一次（模式 ' + $Mode + '，宽限 ' + $Grace + ' 秒）')

    $guard = Find-ProjectExe 'WpsProcessGuard.exe'
    if ($guard) {
        if ($DryRun) { Show-Cmd ($guard + ' --once --mode=' + $Mode + ' --grace=' + $Grace); return 0 }
        return (Invoke-ProjectExe $guard @('--once', ('--mode=' + $Mode), ('--grace=' + $Grace)))
    }

    $killer = Find-ProjectExe 'WpsAutostartKiller.exe'
    if ($killer) {
        Say '未找到 WpsProcessGuard.exe，转调主程序的 --guard-once：' 'WARN'
        if ($DryRun) { Show-Cmd ($killer + ' --guard-once ' + $Mode); return 0 }
        return (Invoke-ProjectExe $killer @('--guard-once', $Mode))
    }

    Say '主程序与守护都不存在：脚本不自己实现「哪些进程算 WPS」的判定，故无法执行。' 'ERR'
    Say '手工等价命令（会结束所有同名进程，仅作排障参考；keep-sync 模式不要执行最后两条）：' 'WARN'
    foreach ($n in @('wps.exe', 'promecefpluginhost.exe', 'wpscloudsvr.exe', 'wpscloudlaunch.exe')) { Show-Cmd ('taskkill /f /im ' + $n) }
    return 1
}

# ══════════════════════════════════════════════════════════════
# 参数校验
# ══════════════════════════════════════════════════════════════
$actions = @()
if ($Status.IsPresent)    { $actions += 'Status' }
if ($Install.IsPresent)   { $actions += 'Install' }
if ($Uninstall.IsPresent) { $actions += 'Uninstall' }
if ($Once.IsPresent)      { $actions += 'Once' }

if ($actions.Count -eq 0) {
    Say '缺少动作参数：-Status / -Install / -Uninstall / -Once 必须选一个' 'ERR'
    Show-Usage
    exit 2
}
if ($actions.Count -gt 1) {
    Say ('动作参数一次只能给一个，当前给了：' + ($actions -join ' + ')) 'ERR'
    Show-Usage
    exit 2
}

$action = $actions[0]
if ($action -eq 'Install' -or $action -eq 'Once') {
    if (-not $Mode) {
        Say ('「-' + $action + '」必须带「-Mode ' + $ModeAll + '」或「-Mode ' + $ModeKeepSync + '」') 'ERR'
        Show-Usage
        exit 2
    }
    $Mode = $Mode.ToLowerInvariant()
    if ($ValidModes -notcontains $Mode) {
        Say ('「-Mode」只接受 ' + $ModeAll + ' 或 ' + $ModeKeepSync + '，收到: ' + $Mode) 'ERR'
        Show-Usage
        exit 2
    }
    if ($Grace -lt 0 -or $Grace -gt 120) {
        Say ('「-Grace」必须在 0-120 秒之间（默认 1；0 = 关窗立即清理），收到: ' + $Grace) 'ERR'
        exit 2
    }
    if ($Trigger -ne 'ondemand' -and $Trigger -ne 'resident') {
        Say ('「-Trigger」只接受 ondemand（按需，默认）或 resident（常驻），收到: ' + $Trigger) 'ERR'
        Show-Usage
        exit 2
    }
} else {
    if ($Mode) { Say ('「-Mode」只对 -Install / -Once 有效，本次忽略: ' + $Mode) 'WARN' }
    if ($PSBoundParameters.ContainsKey('Trigger')) {
        Say ('「-Trigger」只对 -Install 有效，本次忽略: ' + $Trigger) 'WARN'
    }
}

Say ('动作: ' + $action + '    -DryRun: ' + $DryRun.IsPresent + '    -Trigger: ' + $Trigger)
Say ('用户: ' + "$env:USERDOMAIN\$env:USERNAME" + '    管理员: ' + $isAdmin)

# ══════════════════════════════════════════════════════════════
# 执行
# ══════════════════════════════════════════════════════════════
$rc = 1
switch ($action) {
    'Status'    { $rc = Show-GuardStatus }
    'Install'   { $rc = Install-Guard -Mode $Mode }
    'Uninstall' { $rc = Uninstall-Guard }
    'Once'      { $rc = Invoke-Once -Mode $Mode }
}

Write-Host ''
if ($rc -eq 0) { Say '完成。' 'OK' } else { Say ('未完成，退出码 ' + $rc + '，细节见上面的输出或日志。') 'WARN' }
Say ('日志: ' + $Log)
exit $rc
