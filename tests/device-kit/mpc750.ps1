# MPC-750 真机测试用的文件。只在 X:\MPC750\ 下新建文件：不覆盖、不删除、不改名已有的文件。
# 写到一半出错时，只清掉本次运行自己正在写的那一个临时文件。
param([ValidateSet('Prepare', 'Usb', 'Fill', 'Check')][string]$Action = 'Prepare')

$ErrorActionPreference = 'Stop'
$MB = [long]1048576
$GB = [long]1073741824
$NeedFree = 45 * $GB          # 测试盘至少要留出的空间
$KeepFree = 100 * $MB         # 填满 U 盘时留下的空间
$FillSize = 3 * $GB           # FAT32 单个文件不能超过 4 GB
$Kit = $PSScriptRoot

# 大文件：相对路径、字节数
$Large = @(
    @('Music/大文件2.flac', 1073741824), @('Music/500M.flac', 524288000), @('Music/接近2G.wav', 2100000000),
    @('Music/重复2G.wav', 2147483648), @('Music/大文件10G.wav', 10737418240),
    @('手机/大文件1.flac', 1073741824), @('手机/第一批/超限.wav', 2147483649),
    @('手机/长队列1.flac', 1073741824), @('手机/长队列2.flac', 1073741825), @('手机/长队列3.flac', 1073741826),
    @('手机/长队列4.flac', 1073741827), @('手机/长队列5.flac', 1073741828), @('手机/长队列6.flac', 1073741829)
)
# 内容相同、放在另一处的副本：来源（相对测试目录）、去处
$Copies = @(
    @('Music/测试歌A.mp3', '上传/A/测试歌A.mp3'), @('Music/重复2G.wav', '上传/重复2G.wav'),
    @('Music/周杰伦/子歌.mp3', '外部.mp3'),
    @('Music/测试歌A.mp3', '手机/第二批/测试歌A.mp3'), @('Music/测试歌A.mp3', '手机/第二批/改名A.mp3'),
    @('上传/新歌B.mp3', '手机/第二批/新歌B.mp3'), @('上传/新歌D.flac', '手机/第二批/新歌D.flac'),
    @('上传/B/测试歌A.mp3', '手机/第三批/测试歌A.mp3'), @('上传/B3/测试歌A.mp3', '手机/第四批/测试歌A.mp3')
)
foreach ($n in 1..4) { $Copies += , @("上传/批量/批量$n.mp3", "手机/批量/批量$n.mp3") }
foreach ($e in 'mp3', 'm4a', 'aac', 'flac', 'wav', 'wma', 'aiff', 'aif', 'alac') {
    $Copies += , @("Music/fmt.$e", "手机/第一批/fmt.$e")
}

function Get-Target([string]$Root, [string]$Relative) {
    if ($Relative -match '\.\.' -or [IO.Path]::IsPathRooted($Relative)) { throw "路径不对：$Relative" }
    [IO.Path]::GetFullPath([IO.Path]::Combine($Root, $Relative))
}

function New-Folder([string]$Path) { [void][IO.Directory]::CreateDirectory($Path) }

# 这个文件夹和它上面的每一级都不能是指向别处的链接，否则会写到别的地方
function Assert-Plain([string]$Path) {
    for ($folder = $Path; $folder; $folder = [IO.Path]::GetDirectoryName($folder)) {
        if ((Test-Path -LiteralPath $folder) -and
            ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "$folder 是指向别处的链接，为免写错地方，已停止"
        }
    }
}

# 写出一个新文件并返回 SHA-256。Source 为空时写随机内容
function Write-NewFile([string]$Path, [long]$Size, [string]$Source) {
    Assert-Plain ([IO.Path]::GetDirectoryName($Path))
    New-Folder ([IO.Path]::GetDirectoryName($Path))
    $temp = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    $sha = New-Object Security.Cryptography.SHA256CryptoServiceProvider
    $random = New-Object Security.Cryptography.RNGCryptoServiceProvider
    $buffer = New-Object byte[] (4 * $MB)
    $in = $null; $out = $null; $finished = $false
    try {
        if ($Source) { $in = [IO.File]::OpenRead($Source); $Size = $in.Length }
        $out = New-Object IO.FileStream($temp, [IO.FileMode]::CreateNew)
        $left = $Size
        while ($left -gt 0) {
            $count = [int][Math]::Min($left, $buffer.Length)
            if ($in) {
                $count = $in.Read($buffer, 0, $count)
                if ($count -eq 0) { throw "读不全：$Source" }
            }
            else { $random.GetBytes($buffer) }
            $out.Write($buffer, 0, $count)
            [void]$sha.TransformBlock($buffer, 0, $count, $null, 0)
            $left -= $count
        }
        [void]$sha.TransformFinalBlock($buffer, 0, 0)
        $out.Close()
        [IO.File]::Move($temp, $Path)      # 已有同名文件时会出错，不会覆盖
        $finished = $true
    }
    finally {
        if ($in) { $in.Close() }
        if ($out) { $out.Close() }
        if (-not $finished -and [IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
        $random.Dispose()
    }
    -join ($sha.Hash | ForEach-Object { $_.ToString('x2') })
}

function Get-Sha([string]$Path) {
    $sha = New-Object Security.Cryptography.SHA256CryptoServiceProvider
    $in = New-Object IO.FileStream($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite, (4 * $MB))
    try { -join ($sha.ComputeHash($in) | ForEach-Object { $_.ToString('x2') }) }
    finally { $in.Close(); $sha.Dispose() }
}

function Get-ListPath([string]$Root) { [IO.Path]::Combine($Root, '清单.csv') }

function Read-List([string]$Root) {
    $path = Get-ListPath $Root
    if (Test-Path -LiteralPath $path) { @(Import-Csv -LiteralPath $path -Encoding UTF8) } else { @() }
}

# 清单只往后加，不改已有的行
function Add-ToList([string]$Root, [string]$Relative, [long]$Size, [string]$Sha) {
    [pscustomobject]@{ 文件 = $Relative; 字节 = $Size; SHA256 = $Sha } |
        Export-Csv -LiteralPath (Get-ListPath $Root) -Encoding UTF8 -NoTypeInformation -Append
}

function Add-TestFile([string]$Root, [string]$Relative, [long]$Size, [string]$Source, [string]$Expected) {
    $path = Get-Target $Root $Relative
    $known = Read-List $Root | Where-Object { $_.'文件' -eq $Relative } | Select-Object -Last 1
    if (Test-Path -LiteralPath $path) {
        $length = (Get-Item -LiteralPath $path).Length
        if ($known -and [long]$known.'字节' -eq $length) { Write-Host "  已有  $Relative"; return }
        throw "$path 已经存在，但不是本脚本生成的，或者大小不对。没有动它。请把截图发给测试工程师"
    }
    $sha = Write-NewFile $path $Size $Source
    if ($Expected -and $sha -ne $Expected) { throw "$Relative 和发布时不一致，请重新解压测试包" }
    Add-ToList $Root $Relative (Get-Item -LiteralPath $path).Length $sha
    Write-Host "  生成  $Relative"
}

function New-TestFiles([string]$Root) {
    Assert-Plain $Root
    New-Folder $Root
    foreach ($name in '结果', '从手机拷回', '移出') {
        Assert-Plain (Get-Target $Root $name)
        New-Folder (Get-Target $Root $name)
    }
    foreach ($row in Import-Csv -LiteralPath ([IO.Path]::Combine($Kit, '小文件清单.csv')) -Encoding UTF8) {
        $source = [IO.Path]::Combine($Kit, '小文件', $row.'文件')
        Add-TestFile $Root $row.'文件' ([long]$row.'字节') $source $row.SHA256
    }
    foreach ($item in $Large) { Add-TestFile $Root $item[0] $item[1] }
    foreach ($item in $Copies) { Add-TestFile $Root $item[1] 0 (Get-Target $Root $item[0]) }
}

# U 盘上的音乐文件夹（用例 004、014、015），和 091 用的本地文件夹
function New-UsbFiles([string]$Root, [string]$Usb) {
    Assert-Plain (Get-Target $Usb '本地')
    New-Folder (Get-Target $Usb '本地')
    foreach ($name in 'Music/测试歌A.mp3', 'Music/大文件2.flac') {
        Add-TestFile $Usb $name 0 (Get-Target $Root $name)
    }
}

# 只占位置，不真的写内容，所以很快（FAT32 除外）
function New-Filler([string]$Usb, [long]$Free) {
    Assert-Plain $Usb
    New-Folder $Usb
    $left = $Free - $KeepFree
    if ($left -le 0) { Write-Host '剩余空间已经不到 100 MB，不用再填'; return }
    $n = 0
    while ($left -gt 0) {
        do { $n++; $path = Get-Target $Usb "填充$n.bin" } while (Test-Path -LiteralPath $path)
        $size = [Math]::Min($left, $FillSize)
        $file = New-Object IO.FileStream($path, [IO.FileMode]::CreateNew)
        try { $file.SetLength($size) } finally { $file.Close() }
        Write-Host "  生成  填充$n.bin"
        $left -= $size
    }
}

# 列出一个文件夹里的全部文件，并和清单比对内容。只读
function Get-FolderReport([string]$Title, [string]$Folder, $List, [switch]$OnlyTestNames) {
    "== $Title：$Folder"
    if (-not (Test-Path -LiteralPath $Folder)) { '   （没有这个文件夹）'; return }
    $names = @($List | ForEach-Object { ($_.'文件' -split '/')[-1] })
    $files = if ($OnlyTestNames) {
        # 「下载」里有业主自己的文件，只看名字属于测试文件的
        @(Get-ChildItem -LiteralPath $Folder -File -Force |
            Where-Object { $names -contains ($_.Name -replace ' ?\(\d+\)(?=\.[^.]+$)', '') })
    }
    else { @(Get-ChildItem -LiteralPath $Folder -File -Force -Recurse) }
    if (-not $files.Count) { '   （没有文件）'; return }
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($Folder.Length).TrimStart('\', '/')
        $same = @($List | Where-Object { [long]$_.'字节' -eq $file.Length })
        if (-not $same.Count) { $result = '不是完整的测试文件' }
        elseif ($file.Length -gt 5 * $GB) { $result = '大小一致（太大，没有比对内容）' }
        else {
            try {
                $sha = Get-Sha $file.FullName
                $match = $same | Where-Object { $_.SHA256 -eq $sha } | Select-Object -First 1
                $result = if ($match) { "内容一致：$($match.'文件')" } else { '大小相同，内容不一致' }
            }
            catch { $result = "读不了：$($_.Exception.Message)" }
        }
        '   {0}  |  {1} 字节  |  {2:MM-dd HH:mm:ss}  |  {3}' -f $relative, $file.Length, $file.LastWriteTime, $result
    }
}

function Find-Root {
    $found = @([IO.DriveInfo]::GetDrives() | Where-Object { $_.IsReady } |
        ForEach-Object { [IO.Path]::Combine($_.Name, 'MPC750') } |
        Where-Object { Test-Path -LiteralPath ([IO.Path]::Combine($_, '结果')) })
    if ($found.Count -ne 1) { throw "找到 $($found.Count) 个准备好的 MPC750 文件夹，应当正好 1 个。请先运行「1 准备文件」" }
    $found[0]
}

function Read-Drive([string]$Prompt, [string]$Default) {
    $text = (Read-Host $Prompt).Trim().TrimEnd(':', '\')
    if (-not $text) { $text = $Default }
    if ($text -notmatch '^[A-Za-z]$') { throw '请只输入一个盘符字母' }
    $drive = New-Object IO.DriveInfo("$($text.ToUpper()):\")
    if (-not $drive.IsReady) { throw "没有 $text 盘，或者还没有接好" }
    $drive
}

function Read-UsbDrive([string]$Root) {
    $drive = Read-Drive 'U 盘是哪个盘？直接按回车用 E' 'E'
    if ($drive.Name -eq [IO.Path]::GetPathRoot($Root) -or $drive.Name -eq "$env:SystemDrive\") {
        throw "$($drive.Name) 是系统盘或测试盘，不是 U 盘"
    }
    if ($drive.DriveType -ne [IO.DriveType]::Removable) { throw "$($drive.Name) 不是可移动磁盘，为免填满别的硬盘，已停止" }
    Write-Host ('U 盘 {0} 「{1}」，共 {2:N1} GB，剩余 {3:N1} GB' -f $drive.Name, $drive.VolumeLabel,
        ($drive.TotalSize / $GB), ($drive.AvailableFreeSpace / $GB))
    if ((Read-Host '确认是这个 U 盘，请输入 Y') -ne 'Y') { throw '已取消，没有写任何文件' }
    $drive
}

function Invoke-Prepare {
    $drive = Read-Drive '测试文件放在哪个盘？直接按回车用 D' 'D'
    if ($drive.DriveType -ne [IO.DriveType]::Fixed) { throw "$($drive.Name) 不是本机硬盘" }
    if ($drive.DriveFormat -like 'FAT*') { throw "$($drive.Name) 是 $($drive.DriveFormat) 格式，放不下 10 GB 的文件，请换一个盘" }
    $root = [IO.Path]::Combine($drive.Name, 'MPC750')
    $have = [long]0
    foreach ($row in Read-List $root) { $have += [long]$row.'字节' }
    if ($drive.AvailableFreeSpace + $have -lt $NeedFree) {
        throw ('{0} 剩余 {1:N1} GB，不够。至少要 45 GB，请换一个盘或腾出空间' -f $drive.Name, ($drive.AvailableFreeSpace / $GB))
    }
    Write-Host "在 $root 生成测试文件，共约 27 GB，请等到出现「全部完成」"
    New-TestFiles $root
    Write-Host "全部完成。要拷到手机的文件在 $([IO.Path]::Combine($root, '手机'))"
}

function Invoke-Usb {
    $root = Find-Root
    $drive = Read-UsbDrive $root
    if ($drive.AvailableFreeSpace -lt 3 * $GB) { throw 'U 盘剩余空间不到 3 GB，不够测试用' }
    New-UsbFiles $root ([IO.Path]::Combine($drive.Name, 'MPC750'))
    Write-Host '全部完成'
}

function Invoke-Fill {
    $drive = Read-UsbDrive (Find-Root)
    New-Filler ([IO.Path]::Combine($drive.Name, 'MPC750')) $drive.AvailableFreeSpace
    $drive = New-Object IO.DriveInfo($drive.Name)
    Write-Host ('全部完成，U 盘剩余 {0:N0} MB。用完后请自己删除「填充」开头的文件' -f ($drive.AvailableFreeSpace / $MB))
}

function Invoke-Check {
    $root = Find-Root
    $list = Read-List $root
    $music = [Environment]::GetFolderPath('MyMusic')
    $downloads = (New-Object -ComObject Shell.Application).NameSpace('shell:Downloads').Self.Path
    $path = Get-Target $root "结果/检查-$(Get-Date -Format 'MMdd-HHmmss').txt"
    $lines = & {
        Get-FolderReport '音乐文件夹' (Get-Target $root 'Music') $list
        Get-FolderReport '第二个音乐文件夹' (Get-Target $root 'Music2') $list
        Get-FolderReport 'Chrome 存入的文件夹' ([IO.Path]::Combine($music, 'wmp-test')) $list
        Get-FolderReport 'Edge 存入的文件夹' ([IO.Path]::Combine($music, 'wmp-test-edge')) $list
        Get-FolderReport '「下载」里的测试文件' $downloads $list -OnlyTestNames
        Get-FolderReport '从手机拷回的文件' (Get-Target $root '从手机拷回') $list
        foreach ($drive in [IO.DriveInfo]::GetDrives()) {
            if ($drive.DriveType -ne [IO.DriveType]::Removable -or -not $drive.IsReady) { continue }
            $usb = [IO.Path]::Combine($drive.Name, 'MPC750')
            foreach ($name in 'Music', '本地') {
                if (Test-Path -LiteralPath (Get-Target $usb $name)) { Get-FolderReport "U 盘 $name" (Get-Target $usb $name) $list }
            }
        }
    }
    Assert-Plain ([IO.Path]::GetDirectoryName($path))
    $file = New-Object IO.FileStream($path, [IO.FileMode]::CreateNew)
    $writer = New-Object IO.StreamWriter($file, (New-Object Text.UTF8Encoding($true)))
    try { $lines | ForEach-Object { $writer.WriteLine($_) } } finally { $writer.Close() }
    $lines | ForEach-Object { Write-Host $_ }
    Write-Host "全部完成。结果已存到 $path"
}

if ($MyInvocation.InvocationName -eq '.') { return }
try { & "Invoke-$Action" }
catch { Write-Host "已停止：$($_.Exception.Message)" -ForegroundColor Red }
[void](Read-Host '按回车关闭窗口')
