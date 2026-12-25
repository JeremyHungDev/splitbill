#Requires -Version 7.4
# 設定（或更換）備份密碼、建立每天的排程，並馬上備份一次。執行：pwsh backup/setup.ps1
# 密碼用 Windows 帳號加密後存在 ~/.splitbill，只有這台電腦的這個帳號讀得到
param([string] $At = '21:30')
. "$PSScriptRoot/common.ps1"

$target = Get-BackupDir
Write-Host "備份資料夾：$target"
Write-Host '請設定備份密碼：至少 16 個字，只能用英文、數字、符號。輸入時畫面不會顯示。' -ForegroundColor Cyan
Write-Host '這組密碼一定要另外存在別的地方（手機的密碼管理器或紙上）。忘記的話，備份誰都解不開。' -ForegroundColor Yellow
if (Test-Path $PasswordFile) { Write-Host '之前已經設定過。換了密碼以後，舊的備份仍然要用舊密碼解開。' -ForegroundColor Yellow }

while ($true) {
    $first = Read-Host '備份密碼' -AsSecureString
    $plain = $first | ConvertFrom-SecureString -AsPlainText
    if ($plain.Length -lt 16) { Write-Host '太短，至少 16 個字。' -ForegroundColor Red; continue }
    if ($plain -notmatch '^[\x21-\x7E][\x20-\x7E]*[\x21-\x7E]$') { Write-Host '只能用英文、數字、符號，前後不能有空白。' -ForegroundColor Red; continue }
    if ((Read-Host '再輸入一次' -AsSecureString | ConvertFrom-SecureString -AsPlainText) -cne $plain) { Write-Host '兩次不一樣，請重來。' -ForegroundColor Red; continue }
    break
}
New-Item -ItemType Directory -Force $StateDir | Out-Null
$first | ConvertFrom-SecureString | Set-Content $PasswordFile

# 商店版 pwsh 的實際路徑每次更新都會變，要用固定的捷徑
$pwsh = (Get-Command pwsh -All | Where-Object Source -NotLike "$env:ProgramFiles\WindowsApps\*" | Select-Object -First 1).Source
$task = @{
    TaskName    = $TaskName
    Description = '每天把 SplitBill 資料庫加密備份到 Google Drive'
    Action      = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument "--headless `"$pwsh`" -NoProfile -File `"$PSScriptRoot\backup.ps1`"" -WorkingDirectory $RepoRoot
    Trigger     = New-ScheduledTaskTrigger -Daily -At $At
    # 時間到了電腦沒開：開機登入後補做
    Settings    = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 1)
}
Register-ScheduledTask @task -Force | Out-Null
Write-Host "已排程：每天 $At。先備份一次…"
& "$PSScriptRoot/backup.ps1"
