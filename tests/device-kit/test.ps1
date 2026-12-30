# 在 Windows 自带的 PowerShell 5.1 上检查 mpc750.ps1 和 4 个 .cmd，用缩小的文件。
# 会在 D:\MPC750 和「下载」里建测试文件，只在构建机上运行
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw '只在构建机上运行' }
$failed = 0
function Say([string]$Name, [bool]$Ok) {
    if ($Ok) { Write-Host "通过  $Name" }
    else { $script:failed++; Write-Host "::error title=测试文件脚本::没有通过：$Name" }
}
function Stops([string]$Name, [string]$Expected, [scriptblock]$Action) {
    $message = $null
    try { & $Action | Out-Null } catch { $message = $_.Exception.Message }
    Say "$Name（$(if ($message) { $message } else { '没有停下' })）" ($message -and $message -like "*$Expected*")
}
function Snapshot([string]$Folder) {
    @(Get-ChildItem -LiteralPath $Folder -Recurse -File -Force |
        ForEach-Object { "$($_.FullName) $($_.Length) $($_.LastWriteTimeUtc.Ticks)" })
}
# 从 .cmd 启动，把 Input 当作键盘输入
function Start-Cmd([string]$Name, [string[]]$Keys) {
    # 和中文 Windows 一样用 936；用完换回来，否则 CI 页面上是乱码
    $old = [Console]::OutputEncoding
    [Console]::OutputEncoding = [Text.Encoding]::GetEncoding(936)
    try { $Keys | & "$Kit\$Name.cmd" 2>&1 | Out-String } finally { [Console]::OutputEncoding = $old }
}
[Console]::OutputEncoding = [Text.Encoding]::UTF8

Say "版本是 5.1（$($PSVersionTable.PSVersion)）" ($PSVersionTable.PSVersion.Major -eq 5)
. "$PSScriptRoot\mpc750.ps1"

# 小文件用随机内容代替，数量少一些，名字和清单的写法与发布的一样
$small = @('Music/测试歌A.mp3', 'Music/周杰伦/子歌.mp3', 'Music/中文 歌名 (测试).mp3', '上传/B/测试歌A.mp3',
    '上传/B3/测试歌A.mp3', '上传/新歌B.mp3', '上传/新歌D.flac', '手机/第一批/空.mp3')
$small += 'mp3', 'm4a', 'aac', 'flac', 'wav', 'wma', 'aiff', 'aif', 'alac' | ForEach-Object { "Music/fmt.$_" }
$small += 1..4 | ForEach-Object { "上传/批量/批量$_.mp3" }
$size = 300000
$small | ForEach-Object {
    $size++
    $bytes = if ($_ -like '*空.mp3') { 0 } else { $size }
    $sha = Write-NewFile (Get-Target "$Kit\小文件" $_) $bytes
    [pscustomobject]@{ 文件 = $_; 字节 = $bytes; SHA256 = $sha }
} | Export-Csv -LiteralPath "$Kit\小文件清单.csv" -Encoding UTF8 -NoTypeInformation
$Large = $Large | ForEach-Object { , @($_[0], [long]($_[1] / 1024)) }
$NeedFree = $GB

# 1 准备文件：走完整的流程，只替换键盘输入
function Read-Host([string]$Prompt) { 'D' }
if (Test-Path D:\MPC750) { throw 'D:\MPC750 已经存在' }
Invoke-Prepare
$root = 'D:\MPC750'
$list = Read-List $root
Say "清单 $($list.Count) 行" ($list.Count -eq $small.Count + $Large.Count + $Copies.Count)
Say '每个文件的大小和内容与清单一致' (-not ($list | Where-Object {
    $path = "$root\$($_.'文件')"
    (Get-FileHash -LiteralPath $path).Hash -ne $_.SHA256 -or (Get-Item -LiteralPath $path).Length -ne [long]$_.'字节' }))
$before = Snapshot $root
Invoke-Prepare
Say '再运行一次，什么都没变' (-not (Compare-Object $before (Snapshot $root)))
[IO.File]::Delete("$root\手机\第一批\超限.wav")
Invoke-Prepare
Say '少了一个，只补这一个' ((Snapshot $root).Count -eq $before.Count)

# 已有别人的文件、指向别处的链接
$other = 'D:\MPC750-other'
[void][IO.Directory]::CreateDirectory("$other\Music")
[IO.File]::WriteAllText("$other\Music\测试歌A.mp3", '别人的歌')
Stops '有别人的同名文件时停下' '已经存在' { New-TestFiles $other }
Stops '直接写同名文件会出错' '' { Write-NewFile "$other\Music\测试歌A.mp3" 100 }
Say '别人的文件没有变，也没有留下临时文件' ([IO.File]::ReadAllText("$other\Music\测试歌A.mp3") -eq '别人的歌' -and
    -not (Get-ChildItem -LiteralPath $other -Recurse -Filter *.tmp))
foreach ($name in 'Music', '手机', '上传', '结果') {
    $linked = "D:\MPC750-link-$name"; $outside = "D:\MPC750-outside-$name"
    [void][IO.Directory]::CreateDirectory($linked); [void][IO.Directory]::CreateDirectory($outside)
    cmd /c mklink /J "$linked\$name" $outside | Out-Null
    Stops "「$name」指向别处时停下" '指向别处' { New-TestFiles $linked }
    Say '  那边没有多出任何东西' (-not (Get-ChildItem -LiteralPath $outside -Recurse -Force))
}

# U 盘：构建机没有可移动磁盘，用普通文件夹检查写文件的部分
$usb = 'D:\MPC750-usb'
New-UsbFiles $root $usb
Say 'U 盘上的文件一致' ((Get-Sha "$usb\Music\大文件2.flac") -eq (Get-Sha "$root\Music\大文件2.flac"))
$FillSize = 30 * $MB
New-Filler $usb (175 * $MB)
New-Filler $usb (110 * $MB)
$filled = @(Get-ChildItem -LiteralPath $usb -Filter '填充*')
Say "填充 $($filled.Count) 个，没有互相覆盖" ($filled.Count -eq 4 -and ($filled | Measure-Object Length -Sum).Sum -eq 85 * $MB)
# 这时的输入仍是 D，是本机硬盘
Stops '不是可移动磁盘时不填' '不是可移动磁盘' { Read-UsbDrive 'C:\MPC750' }

# 4 检查结果：从 .cmd 启动
$downloads = (New-Object -ComObject Shell.Application).NameSpace('shell:Downloads').Self.Path
[void][IO.Directory]::CreateDirectory($downloads)
[IO.File]::Copy("$root\上传\新歌B.mp3", "$downloads\新歌B (1).mp3")
[IO.File]::WriteAllText("$downloads\私人文件.xlsx", 'x')
$local = "$([Environment]::GetFolderPath('MyMusic'))\wmp-test"
[void][IO.Directory]::CreateDirectory($local)
[IO.File]::Copy("$root\Music\fmt.flac", "$local\fmt.flac")
[IO.File]::WriteAllText("$local\wmp-1.part.crswap", '半首')
$before = Snapshot $root
$screen = Start-Cmd '4 检查结果' ''
Write-Host $screen
$reports = @(Get-ChildItem -LiteralPath "$root\结果")
Say '4 检查结果：存下一份结果' ($reports.Count -eq 1)
$text = [IO.File]::ReadAllText($reports[0].FullName)
Say '  认出存入的歌' ($text -match 'fmt\.flac .*内容一致：Music/fmt\.flac')
Say '  列出没写完的文件' ($text -match 'wmp-1\.part\.crswap .*不是完整的测试文件')
Say '  找到「下载」里的测试文件' ($text -match '新歌B \(1\)\.mp3 .*内容一致：上传/新歌B\.mp3')
Say '  不列别的文件' ($text -notmatch '私人文件')
Say '  窗口里的中文正常' ($screen -match '全部完成')
Say '  其他文件没有变' (-not (Compare-Object $before (Snapshot $root | Where-Object { $_ -notlike '*\结果\*' })))

# 其余 3 个 .cmd：输入不对的盘符，看能不能启动、停下，而且不写文件
$before = Snapshot $root
foreach ($name in '1 准备文件', '2 准备U盘', '3 填满U盘') {
    $screen = Start-Cmd $name '12', ''
    Say "$name：能启动，输错盘符会停下" ($screen -match '已停止：请只输入一个盘符字母')
}
Say '停下后没有写文件' (-not (Compare-Object $before (Snapshot $root)))

$watch = [Diagnostics.Stopwatch]::StartNew()
[void](Write-NewFile 'D:\MPC750-usb\1G.bin' $GB)
Write-Host "::notice title=测试文件脚本::没有通过 $failed 项；生成 1 GB 用了 $([int]$watch.Elapsed.TotalSeconds) 秒"
exit [int]($failed -gt 0)
