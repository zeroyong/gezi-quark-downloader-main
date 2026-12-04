# GeZi 一键发布到夸克更新源
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\publish-quark.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\publish-quark.ps1 -Version 2.9.2
#
# 前置：
#   1. 已跑过 tools\package.ps1（或本脚本会自动跑）
#   2. dist\更新日志.md 已更新为当前版本的日志
#   3. 本地已登录夸克（accounts\*.xml 里有登录态）
#
# 本脚本做四件事：
#   ① 从 accounts\*.xml 解密 Cookie（DPAPI + 项目固定的 entropy）
#   ② 上传 dist\GeZi-v{版本}-win64.zip
#   ③ 上传 dist\更新日志.md（重名时自动把旧的改名腾位，而不是产生"(1)"副本）
#   ④ 验证目录内容并打印结果
#
# ⚠️ Cookie 只明文存在于 %TEMP%\gezi_cookie.txt，用完立即删除。

param(
    [string]$Version = "",
    [string]$PublishFid = "b318d453ff75454aaea26e474855d3c6",  # 书籍+软件分享/鸽子下载自用版-备份
    [switch]$SkipPackage,
    [switch]$SkipLog
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$ApiBase  = "https://drive-pc.quark.cn"
$UA       = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) quark-cloud-drive/2.5.20 Chrome/100.0.4896.160 Safari/537.36"
$Entropy  = [System.Text.Encoding]::UTF8.GetBytes("GeZi.Downloader.Cookie.v1")

function Step($msg) { Write-Host ""; Write-Host "==> $msg" -ForegroundColor Cyan }

# ---------- 0. 解析版本号 ----------
if (-not $Version) {
    $csproj = Get-Content "src\GeZi\GeZi.csproj" -Raw
    if ($csproj -match '<Version>([\d\.]+)</Version>') { $Version = $Matches[1] }
    else { throw "无法从 GeZi.csproj 解析 <Version>" }
}
$zipName = "GeZi-v$Version-win64.zip"
Write-Host "版本: v$Version  包名: $zipName"

# ---------- 1. 打包（可选） ----------
if (-not $SkipPackage) {
    Step "打包"
    Get-Process -Name GeZi -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    & powershell -NoProfile -ExecutionPolicy Bypass -File ".\tools\package.ps1"
    if ($LASTEXITCODE -ne 0) { throw "打包失败" }
}
$zipPath = "dist\$zipName"
if (-not (Test-Path $zipPath)) { throw "找不到 $zipPath —— 先跑 tools\package.ps1 或加 -SkipPackage 前确认包已存在" }

# ---------- 2. 解密 Cookie ----------
Step "解密登录态"
$accDir = Join-Path $env:LOCALAPPDATA "鸽子下载\accounts"
if (-not (Test-Path $accDir)) { throw "找不到账号目录: $accDir（请先在 GeZi 里登录夸克）" }
$accFile = Get-ChildItem $accDir -Filter "*.xml" | Where-Object {
    try { ([xml](Get-Content $_.FullName -Raw -Encoding UTF8)).AccountProfile.Platform -eq "quark" } catch { $false }
} | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $accFile) { throw "没有找到 quark 平台的账号文件" }

Add-Type -AssemblyName System.Security
[xml]$ax = Get-Content $accFile.FullName -Raw -Encoding UTF8
$enc = $ax.AccountProfile.Cookie
if (-not $enc) { throw "账号文件里没有 Cookie 节点" }
$b64 = $enc -replace '^enc:v1:', ''
$plain = [System.Security.Cryptography.ProtectedData]::Unprotect(
    [Convert]::FromBase64String($b64), $Entropy,
    [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
$cookie = [System.Text.Encoding]::UTF8.GetString($plain)
if (-not $cookie) { throw "Cookie 解密为空（可能换了机器/用户）" }

$cookieFile = Join-Path $env:TEMP "gezi_cookie.txt"
[System.IO.File]::WriteAllText($cookieFile, $cookie, (New-Object System.Text.UTF8Encoding $false))
Write-Host "  账号: $($ax.AccountProfile.Nick)  cookie: $($cookie.Length) 字节"

$H = @{ Cookie = $cookie; 'User-Agent' = $UA; Referer = 'https://pan.quark.cn/'; Origin = 'https://pan.quark.cn' }

# 【坑 2026-12-04】直接用解密的 cookie 打接口会偶发 401 —— 必须先访问一次首页
# 让服务端刷新 __puus / __kp 等滚动票据，否则 drive-pc 域认为会话未建立。
# 实测：不预热直接 file/sort → 401；预热后同一 cookie → code=0。
Write-Host "  预热会话…"
try {
    $warm = Invoke-WebRequest "https://pan.quark.cn/" -Headers @{ Cookie = $cookie; 'User-Agent' = $UA } `
        -UseBasicParsing -TimeoutSec 20
    Write-Host "  预热完成（HTTP $([int]$warm.StatusCode)）"
} catch {
    Write-Host "  预热失败（继续尝试）: $($_.Exception.Message)" -ForegroundColor Yellow
}

# 【坑 2026-12-04 · 必须用 HttpWebRequest，不能用 Invoke-RestMethod】
# Windows PowerShell 5.1 的 Invoke-RestMethod 传 Cookie 头会丢/被改写，
# 同一份 cookie 用 pwsh 7 正常、用 5.1 必 401。
# tools\package.ps1 等既有脚本都是 5.1 语境（powershell.exe 调用），
# 所以这里统一用 HttpWebRequest，两个版本都稳。
function Invoke-QuarkApi($url, $method = "GET", $bodyObj = $null) {
    $req = [System.Net.HttpWebRequest]::Create($url)
    $req.Method = $method
    $req.UserAgent = $UA
    $req.Referer = "https://pan.quark.cn/"
    $req.Timeout = 60000
    # 显式设置 Cookie 头（Headers.Add 在 5.1 下比 -Headers 可靠）
    $req.Headers.Add("Cookie", $cookie)
    $req.Headers.Add("Origin", "https://pan.quark.cn")
    if ($bodyObj -ne $null) {
        $json = $bodyObj | ConvertTo-Json -Depth 8 -Compress
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
        $req.ContentType = "application/json; charset=utf-8"
        $req.ContentLength = $bytes.Length
        $rs = $req.GetRequestStream()
        $rs.Write($bytes, 0, $bytes.Length)
        $rs.Close()
    }
    $resp = $req.GetResponse()
    try {
        $sr = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
        $text = $sr.ReadToEnd()
        $sr.Close()
    } finally { $resp.Close() }
    if (-not $text) { return $null }
    return $text | ConvertFrom-Json
}

function List-PublishDir {
    $u = "$ApiBase/1/clouddrive/file/sort?pr=ucpro&fr=pc&uc_param_str=&pdir_fid=$PublishFid&_page=1&_size=100&_fetch_total=1&_sort=file_type:asc,updated_at:desc"
    (Invoke-QuarkApi $u).data.list
}

function Remove-QuarkFile($fid) {
    $b = @{ action_type = 2; filelist = @($fid); exclude_fids = @() }
    Invoke-QuarkApi "$ApiBase/1/clouddrive/file/delete?pr=ucpro&fr=pc&uc_param_str=" "POST" $b | Out-Null
}

function Rename-QuarkFile($fid, $newName) {
    $b = @{ fid = $fid; file_name = $newName }
    Invoke-QuarkApi "$ApiBase/1/clouddrive/file/rename?pr=ucpro&fr=pc&uc_param_str=" "POST" $b | Out-Null
}

try {
    $before = List-PublishDir
    Write-Host "  发布目录现有 $($before.Count) 项"

    # ---------- 3. 上传 zip ----------
    Step "上传 $zipName"
    $exist = $before | Where-Object { $_.file_name -eq $zipName -and -not $_.dir }
    if ($exist) {
        Write-Host "  同名包已存在（fid=$($exist.fid)），先删除以便覆盖" -ForegroundColor Yellow
        Remove-QuarkFile $exist.fid
        Start-Sleep -Seconds 1
    }
    & "$PSScriptRoot\..\test\release-upload\ReleaseUploader.exe" `
        (Resolve-Path $zipPath).Path $PublishFid $zipName
    if ($LASTEXITCODE -ne 0) { throw "zip 上传失败（exit=$LASTEXITCODE）" }

    # ---------- 4. 上传更新日志（重名处理） ----------
    if (-not $SkipLog) {
        Step "上传 更新日志.md"
        $logPath = "dist\更新日志.md"
        if (-not (Test-Path $logPath)) { throw "找不到 $logPath（更新日志必须和包同层，更新弹窗会读取）" }

        # 已存在同名 → 改名成 更新日志.v{旧版本}.md 腾位（不删旧档，留痕）
        $oldLog = $before | Where-Object { $_.file_name -eq "更新日志.md" -and -not $_.dir }
        if ($oldLog) {
            $stamp = "更新日志.v$((Get-Date).ToString('yyyyMMdd-HHmm')).md"
            Write-Host "  旧日志改名腾位 -> $stamp" -ForegroundColor Yellow
            Rename-QuarkFile $oldLog.fid $stamp
            Start-Sleep -Milliseconds 500
        }
        & "$PSScriptRoot\..\test\release-upload\ReleaseUploader.exe" `
            (Resolve-Path $logPath).Path $PublishFid "更新日志.md"
        if ($LASTEXITCODE -ne 0) { throw "更新日志上传失败（exit=$LASTEXITCODE）" }
    }

    # ---------- 5. 验证 ----------
    Step "验证"
    # 【坑 2026-12-04】上传成功后立刻列目录会读到旧缓存（服务端目录列表有秒级延迟），
    # 实测刚传完立即查会「查不到刚上传的文件」。这里最多重试 6 次、每次间隔 2 秒。
    $gotZip = $null
    $gotLog = $null
    for ($i = 1; $i -le 6; $i++) {
        Start-Sleep -Seconds 2
        $after = List-PublishDir
        $gotZip = $after | Where-Object { $_.file_name -eq $zipName }
        $gotLog = $after | Where-Object { $_.file_name -eq "更新日志.md" }
        if ($gotZip -and ($SkipLog -or $gotLog)) { break }
        Write-Host "  第 $i 次校验未就绪（目录列表有延迟），等待…" -ForegroundColor DarkGray
    }
    if (-not $gotZip) { throw "验证失败：目录里没有 $zipName（重试 6 次仍未出现）" }
    if (-not $SkipLog -and -not $gotLog) { throw "验证失败：目录里没有 更新日志.md（重试 6 次仍未出现）" }

    Write-Host ""
    Write-Host "发布目录（最新在上）：" -ForegroundColor Green
    $after | Sort-Object updated_at -Descending |
        Select-Object @{n='类型';e={if($_.dir){'DIR'}else{'FILE'}}},
                      file_name,
                      @{n='MB';e={if($_.size){[math]::Round($_.size/1MB,2)}else{''}}},
                      @{n='更新';e={[DateTimeOffset]::FromUnixTimeMilliseconds($_.updated_at).LocalDateTime.ToString('MM-dd HH:mm')}} |
        Format-Table -AutoSize

    Write-Host "完成：v$Version 已上传到夸克更新源" -ForegroundColor Green
    Write-Host "分享: https://pan.quark.cn/s/065af2172c40 （提取码 VD8m）"
    Write-Host ""
    Write-Host "提醒：若该目录未包含在分享内，需在夸克网页端把新文件加入分享，" -ForegroundColor Yellow
    Write-Host "      否则客户端检查更新看不到新版本。" -ForegroundColor Yellow
}
finally {
    # Cookie 用完即删
    if (Test-Path $cookieFile) { Remove-Item $cookieFile -Force -ErrorAction SilentlyContinue }
    Write-Host "（临时 cookie 已清理）"
}
