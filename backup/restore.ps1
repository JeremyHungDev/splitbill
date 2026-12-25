#Requires -Version 7.4
# 從備份還原。新電腦：裝好 Docker、Git，下載專案後執行
#   docker compose up -d
#   pwsh backup/restore.ps1 -File "G:\我的雲端硬碟\SplitBill\splitbill-….dump.gpg"
# 只會還原到還沒有群組的資料庫，不會蓋掉現有的帳。
# 想確認備份能不能用：加上 -Database restore_test，會還原到另一個資料庫，不影響網站
param(
    [Parameter(Mandatory)] [string] $File,
    [ValidatePattern('^[a-z_][a-z0-9_]*$')] [string] $Database = 'splitbill'
)
. "$PSScriptRoot/common.ps1"

function Invoke-Sql([string] $Sql, [string] $In = 'postgres') { Invoke-Compose exec -T db psql -U splitbill -d $In -At -v ON_ERROR_STOP=1 -c $Sql }

$File = (Resolve-Path -LiteralPath $File).Path
$work = Join-Path $StateDir 'restore'
$inContainer = '/tmp/splitbill-restore.dump'
$apiStopped = $false
try {
    $exists = (Invoke-Sql "SELECT count(*) FROM pg_database WHERE datname = '$Database'") -eq '1'
    if ($exists -and (Invoke-Sql "SELECT to_regclass('public.groups') IS NOT NULL" $Database) -eq 't' -and [long](Invoke-Sql 'SELECT count(*) FROM groups' $Database) -gt 0) {
        throw "資料庫 $Database 裡已經有群組，為了不蓋掉現有的帳，不會還原"
    }

    $password = Read-Host '備份密碼' -AsSecureString | ConvertFrom-SecureString -AsPlainText
    New-Item -ItemType Directory -Force $work | Out-Null
    $w = $work.Replace('\', '/')
    Copy-Item -LiteralPath $File "$work/backup.gpg"
    Invoke-Gpg @('--output', "$w/plain.dump", '--decrypt', "$w/backup.gpg") $password
    Invoke-Compose cp "$work/plain.dump" "db:$inContainer" | Out-Null

    if ($Database -eq 'splitbill') { Invoke-Compose stop api | Out-Null; $apiStopped = $true }
    if ($exists) { Invoke-Sql "DROP DATABASE $Database" | Out-Null }
    Invoke-Sql "CREATE DATABASE $Database" | Out-Null
    Invoke-Compose exec -T db pg_restore -U splitbill -d $Database --exit-on-error $inContainer | Out-Null
    Invoke-Sql 'ANALYZE' $Database | Out-Null

    $counts = (Invoke-Sql 'SELECT (SELECT count(*) FROM groups), (SELECT count(*) FROM expenses), (SELECT count(*) FROM repayments), (SELECT count(*) FROM receipts)' $Database) -split '\|'
    Write-Host "已還原到 ${Database}：$($counts[0]) 個群組、$($counts[1]) 筆費用、$($counts[2]) 筆還款、$($counts[3]) 張收據照片" -ForegroundColor Green
} catch {
    Write-Host "沒有還原：$_" -ForegroundColor Red
    exit 1
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    try { Invoke-Compose exec -T db rm -f $inContainer | Out-Null } catch { }
    if ($apiStopped) { Invoke-Compose start api | Out-Null }
}
