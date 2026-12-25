# backup.ps1、setup.ps1、restore.ps1 共用
$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path $PSScriptRoot
$StateDir = Join-Path $HOME '.splitbill'                    # 備份密碼（用 Windows 帳號加密）、記錄、暫存檔
$PasswordFile = Join-Path $StateDir 'backup-password.txt'
$LogFile = Join-Path $StateDir 'backup.log'
$TaskName = 'SplitBill 備份'
$KeepCount = 14

function Get-BackupDir {
    $dir = $env:BACKUP_DIR
    if (-not $dir) {
        $line = Get-Content (Join-Path $RepoRoot '.env') -ErrorAction SilentlyContinue | Where-Object { $_ -match '^BACKUP_DIR=' } | Select-Object -Last 1
        $dir = $line -replace '^BACKUP_DIR='
    }
    if (-not $dir) { throw '沒有設定備份資料夾：請在 .env 加上 BACKUP_DIR=資料夾路徑' }
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) { throw "找不到備份資料夾 $dir（Google Drive 有開啟並登入嗎？）" }
    $dir
}

# 執行 docker compose，失敗就丟例外；回傳輸出
function Invoke-Compose {
    Push-Location $RepoRoot
    try {
        $output = & docker compose @args 2>&1
        if ($LASTEXITCODE -ne 0) { throw "docker compose $($args[0]) 失敗：$($output -join ' ')" }
        $output
    } finally { Pop-Location }
}

# 密碼從標準輸入傳給 gpg，不會出現在指令列或檔案裡
function Invoke-Gpg([string[]] $Arguments, [string] $Password) {
    $gpg = @((Get-Command gpg -ErrorAction SilentlyContinue).Source, "$env:ProgramFiles\Git\usr\bin\gpg.exe", "${env:ProgramFiles(x86)}\GnuPG\bin\gpg.exe") |
        Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $gpg) { throw '找不到 gpg：請安裝 Git for Windows 或 Gpg4win' }

    $start = [Diagnostics.ProcessStartInfo]::new($gpg)
    $start.RedirectStandardInput = $start.RedirectStandardError = $true
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($a in @('--batch', '--yes', '--no-symkey-cache', '--pinentry-mode', 'loopback', '--passphrase-fd', '0') + $Arguments) { $start.ArgumentList.Add($a) }
    $process = [Diagnostics.Process]::Start($start)
    $process.StandardInput.Write($Password + "`n")
    $process.StandardInput.Close()
    $errors = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) {
        if ($errors -match 'Bad session key') { throw '密碼不對' }
        throw "gpg 失敗：$errors"
    }
}

function Get-Sha256([string] $Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
