#Requires -Version 7.4
# 備份整個資料庫（含收據照片）：匯出 → 檢查 → 加密 → 放到備份資料夾，只留最近 14 份。
# 平常由排程每天執行（見 setup.ps1），也可以自己執行。失敗時跳 Windows 通知，紀錄在 ~/.splitbill/backup.log
. "$PSScriptRoot/common.ps1"

# 通知要用 Windows 內建的 PowerShell 5.1，新版沒有這個 API
function Show-Failure([string] $Message) {
    $env:SPLITBILL_MESSAGE = $Message
    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command {
        [void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        $xml = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent('ToastText02')
        $text = $xml.GetElementsByTagName('text')
        [void]$text.Item(0).AppendChild($xml.CreateTextNode("SplitBill $([char]0x5099)$([char]0x4EFD)$([char]0x5931)$([char]0x6557)"))
        [void]$text.Item(1).AppendChild($xml.CreateTextNode($env:SPLITBILL_MESSAGE))
        $app = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($app).Show([Windows.UI.Notifications.ToastNotification]::new($xml))
    }
}

function Write-Log([string] $Message) {
    New-Item -ItemType Directory -Force $StateDir | Out-Null
    Add-Content -LiteralPath $LogFile "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $Message"
}

$work = Join-Path $StateDir 'work'
$inContainer = '/tmp/splitbill-backup.dump'
try {
    if (-not (Test-Path $PasswordFile)) { throw '還沒設定備份密碼：請先執行 pwsh backup/setup.ps1' }
    $password = Get-Content $PasswordFile | ConvertTo-SecureString | ConvertFrom-SecureString -AsPlainText
    $target = Get-BackupDir
    $name = "splitbill-$(Get-Date -Format 'yyyy-MM-dd-HHmmss').dump.gpg"
    New-Item -ItemType Directory -Force $work | Out-Null

    # 匯出後整份讀過一遍，確定是完整的才往下做
    Invoke-Compose exec -T db sh -c "umask 077; pg_dump -U splitbill -Fc -f $inContainer splitbill && pg_restore -f /dev/null $inContainer" | Out-Null
    Invoke-Compose cp "db:$inContainer" "$work/plain.dump" | Out-Null
    $hash = Get-Sha256 "$work/plain.dump"
    $size = (Get-Item "$work/plain.dump").Length
    if ($size -eq 0) { throw '匯出的檔案是空的' }

    $w = $work.Replace('\', '/')
    Invoke-Gpg @('--symmetric', '--cipher-algo', 'AES256', '--compress-algo', 'none', '--output', "$w/$name", "$w/plain.dump") $password
    # 用同一組密碼解開，確定和原本一模一樣
    Remove-Item "$work/plain.dump"
    Invoke-Gpg @('--output', "$w/check.dump", '--decrypt', "$w/$name") $password
    if ((Get-Sha256 "$work/check.dump") -ne $hash) { throw '加密後解開的內容和原本不同' }

    # 先用暫時的檔名，複製完整才改成正式檔名
    $partial = Join-Path $target "$name.partial"
    Copy-Item -LiteralPath "$work/$name" $partial
    if ((Get-Sha256 $partial) -ne (Get-Sha256 "$work/$name")) { throw '複製到備份資料夾的檔案不完整' }
    Move-Item -LiteralPath $partial (Join-Path $target $name)

    # 新的一份確定沒問題才刪舊的；只刪檔名符合的檔案
    Get-ChildItem -LiteralPath $target -File | Where-Object Name -Match '^splitbill-\d{4}-\d\d-\d\d-\d{6}\.dump\.gpg$' |
        Sort-Object Name -Descending | Select-Object -Skip $KeepCount | Remove-Item

    $done = "完成 $name（$([math]::Round($size / 1MB)) MB）"
    Write-Log $done
    Write-Host $done
} catch {
    Write-Log "失敗：$_"
    Show-Failure "$_"
    Write-Host "備份失敗：$_" -ForegroundColor Red
    exit 1
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    try { Invoke-Compose exec -T db rm -f $inContainer | Out-Null } catch { }
}
