# 从同版本官方 Windows x64 包组装。仅发布 WPF 连接组件，整包只用于回归。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $MaaVersion,
    [Parameter(Mandatory)][string] $OfficialZip,
    [Parameter(Mandatory)][string] $OfficialSha256,
    [Parameter(Mandatory)][string] $PublishDir,
    [Parameter(Mandatory)][string] $OutputDir,
    [string] $Edition = '1.0.2'
)
$ErrorActionPreference = 'Stop'
if ($MaaVersion -cnotmatch '^v\d+\.\d+\.\d+$' -or $Edition -notmatch '^\d+\.\d+\.\d+$') { throw '版本号不正确' }
if (Test-Path -LiteralPath $OutputDir) { throw '请使用新的输出目录' }
function Hash([string] $File) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($File))).ToLowerInvariant()
}
if ((Hash $OfficialZip) -ne $OfficialSha256) { throw '官方 ZIP 校验失败' }
$stock = Join-Path $OutputDir 'stock'
$full = Join-Path $OutputDir 'full'
$component = Join-Path $OutputDir 'component'
[IO.Compression.ZipFile]::ExtractToDirectory($OfficialZip, $stock)
[IO.Directory]::CreateDirectory($component) | Out-Null
foreach ($dir in $stock, $PublishDir) {
    $ver = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $dir 'MAA.dll'))
    if ("v$($ver.FileMajorPart).$($ver.FileMinorPart).$($ver.FileBuildPart)" -cne $MaaVersion) { throw '组件和官方版本不一致' }
}

# 官方包自带原生启动器、运行参数和内核。对发布目录的其他差异留下明细，不携带 SDK apphost。
$delta = foreach ($f in Get-ChildItem -LiteralPath $PublishDir -Recurse -File) {
    $path = [IO.Path]::GetRelativePath($PublishDir, $f.FullName).Replace('\', '/')
    $old = Join-Path $stock $path
    if (!(Test-Path -LiteralPath $old -PathType Leaf) -or (Hash $old) -ne (Hash $f.FullName)) { $path }
}
$delta | Set-Content (Join-Path $OutputDir 'publish-diff.txt') -Encoding utf8NoBOM
$unexpected = @($delta | Where-Object { $_ -notin 'MAA.dll','MAA.exe','MAA.runtimeconfig.json' -and $_ -notlike '*.pdb' })
if ($unexpected) { throw "需要人工确认新增运行依赖：$unexpected" }

Copy-Item -LiteralPath $stock -Destination $full -Recurse
Copy-Item -LiteralPath (Join-Path $PublishDir 'MAA.dll') -Destination $full -Force
$inventory = @(Get-ChildItem -LiteralPath $full -File -Recurse)
$files = @(foreach ($f in $inventory) {
    $path = [IO.Path]::GetRelativePath($full, $f.FullName).Replace('\', '/')
    $digest = Hash $f.FullName
    if ((Hash (Join-Path $stock $path)) -eq $digest) { continue }
    if ($path -cne 'MAA.dll') { throw "非界面文件发生变化：$path" }
    Copy-Item -LiteralPath $f.FullName -Destination $component
    [ordered]@{ path = $path; sha256 = $digest }
})
if ($files.Count -ne 1) { throw '没有找到连接版组件' }
[ordered]@{ maa_version = $MaaVersion; edition = $Edition; files = $files } |
    ConvertTo-Json -Depth 4 | Set-Content (Join-Path $component 'component.json') -Encoding utf8NoBOM
$name = "MAA-PRTS-PC-$MaaVersion-win-x64"
[IO.Compression.ZipFile]::CreateFromDirectory($component, (Join-Path $OutputDir "$name-component.zip"))
[IO.Compression.ZipFile]::CreateFromDirectory($full, (Join-Path $OutputDir "$name-diagnostic.zip"))
Write-Host "比对 $($inventory.Count) 个文件，组件：$($files.path)"
Get-FileHash -LiteralPath (Join-Path $OutputDir "$name-component.zip") | Format-List
