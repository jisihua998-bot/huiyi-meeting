param(
    [string] $EnginePackage = (Join-Path $PSScriptRoot '会译-1.3.1-Windows-x64-迁移包.zip'),
    [string] $OutputDirectory = $PSScriptRoot,
    [switch] $SourceOnly
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$version = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VERSION')).Trim()
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($destination)
$work = Join-Path $destination ('.huiyi-package-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
function Get-NativePath([string] $path) {
    # Windows PowerShell 5.1 needs extended paths for nested files inside the Python runtime.
    if ($path.StartsWith('\\?\')) { return $path }
    if ($path.StartsWith('\\')) { return '\\?\UNC\' + $path.Substring(2) }
    return '\\?\' + $path
}
function Write-PackageZip([string] $folder, [string] $zipPath) {
    $native = Get-NativePath $folder
    $label = [IO.Path]::GetFileName($folder)
    $archive = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in [IO.Directory]::EnumerateFiles($native, '*', [IO.SearchOption]::AllDirectories)) {
            $relative = $label + '/' + $file.Substring($native.Length + 1).Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file, $relative, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $archive.Dispose() }
}
try {
    if ($SourceOnly) {
        $final = Join-Path $destination ("会译-$version-开发包.zip")
        if (Test-Path -LiteralPath $final) { throw 'Output exists. Choose a new output directory.' }
        $prefix = "会译-$version-开发包"
        $srcdir = Join-Path $work $prefix
        $snapshot = Join-Path $work 'source.zip'
        $tag = "v$version"
        $head = git -C $PSScriptRoot rev-parse HEAD
        $release = git -C $PSScriptRoot rev-parse --verify $tag
        if ($LASTEXITCODE -ne 0 -or $head -ne $release) { throw 'Publish the release tag on HEAD before making its source handoff.' }
        git -C $PSScriptRoot archive --format=zip "--output=$snapshot" $tag
        if ($LASTEXITCODE -ne 0) { throw 'Source archive failed.' }
        [IO.Compression.ZipFile]::ExtractToDirectory($snapshot, $srcdir, [Text.Encoding]::UTF8)
        $bundle = Join-Path $srcdir '会译历史.bundle'
        git -C $PSScriptRoot bundle create $bundle refs/heads/main --tags
        if ($LASTEXITCODE -ne 0) { throw 'History export failed.' }
        git -C $PSScriptRoot bundle verify $bundle
        if ($LASTEXITCODE -ne 0) { throw 'History verification failed.' }
        $zip = Join-Path $work 'developer.zip'
        Write-PackageZip $srcdir $zip
        [IO.File]::Move($zip,$final)
        Get-Item -LiteralPath $final
        return
    }
    $label = "会译-$version-迁移包"
    $finalFolder = Join-Path $destination $label
    $finalZip = Join-Path $destination ("会译-$version-Windows-x64-迁移包.zip")
    if ((Test-Path -LiteralPath $finalFolder) -or (Test-Path -LiteralPath $finalZip)) { throw 'Output exists. Choose a new output directory.' }
    $stage = Join-Path $work $label
    $bin = Join-Path $stage ("会译-$version")
    [void][IO.Directory]::CreateDirectory($bin)
    $source = (Resolve-Path -LiteralPath $EnginePackage).Path
    $archive = [IO.Compression.ZipFile]::OpenRead($source)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName.Replace('\','/')
            $first = $name.IndexOf('/')
            if ($first -lt 0) { continue }
            $rel = $name.Substring($first + 1)
            if ($rel -notmatch '^(会议引擎/|许可证/|第三方组件\.txt$)' -or $rel.EndsWith('/')) { continue }
            $leaf = [IO.Path]::GetFullPath((Join-Path $stage $rel))
            if (!$leaf.StartsWith($stage + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid engine archive path.' }
            [void][IO.Directory]::CreateDirectory((Get-NativePath ([IO.Path]::GetDirectoryName($leaf))))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,(Get-NativePath $leaf),$false)
        }
    } finally { $archive.Dispose() }
    foreach ($required in @('会议引擎\runtime\Scripts\python.exe','会议引擎\models\whisper-small\model.bin','会议引擎\models\speaker-embedding.onnx','会议引擎\models\speaker-segmentation.onnx','第三方组件.txt')) {
        if (!(Test-Path -LiteralPath (Join-Path $stage $required) -PathType Leaf)) { throw ('Incomplete engine bundle: '+$required) }
    }
    & (Join-Path $PSScriptRoot 'build.ps1') -OutputDirectory $bin
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '使用说明.md') -Destination $stage
    $exeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $bin '会译.exe')).Hash
    $history = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '版本记录.md'))
    $row = '(?m)^(?<row>\|[^\r\n]*?\| \x60v' + [regex]::Escape($version) + '\x60 \|[^\r\n|]*\|) [^|\r\n]* \|(?=\r?$)'
    if ([regex]::Matches($history,$row).Count -ne 1) { throw 'Missing unique release entry in version history.' }
    $history = [regex]::Replace($history,$row,('${row} ' + [char]96 + $exeHash.Substring(0,16) + [char]96 + ' |'))
    [IO.File]::WriteAllText((Join-Path $stage '版本记录.md'), $history, [Text.UTF8Encoding]::new($false))
    $guide = @(
        "会译 $version · Windows x64", '',
        "完整解压，双击「会译-$version」目录里的「会译.exe」。",
        '点「会议记录」可录音或导入手机文件。录音按钮下方显示录音时长。',
        '将手机录音复制到 Windows 后，点「导入手机录音…」选择文件。选好 OpenAI 或 DeepSeek，在「会后纪要」中点「从录音生成纪要」。',
        '会译先保存原始逐字稿，再校对专业用词，最后从校对稿生成纪要。要先核对术语，可在「逐字稿」页点「校对专业用词」、回听并保存。',
        '旧会议可从历史记录打开，也可点「打开旧目录…」选 meeting.json。已有逐字稿时点「从逐字稿生成」。',
        '会译使用本机保存的服务商设置。在另一台电脑上请重新配置密钥。完整离线引擎已随包附带。',
        '每场会议和每个导入录音各有独立目录。在「会后纪要」点「打开稿件」可找到原稿、校对稿、术语校对记录和纪要。迁移时复制整场目录。')
    [IO.File]::WriteAllLines((Join-Path $stage '打开方法.txt'),$guide,[Text.UTF8Encoding]::new($true))
    $zip = Join-Path $work 'application.zip'
    Write-PackageZip $stage $zip
    [IO.Directory]::Move($stage,$finalFolder)
    [IO.File]::Move($zip,$finalZip)
    Get-Item -LiteralPath $finalZip
} finally {
    $resolvedWork = [IO.Path]::GetFullPath($work)
    if ([IO.Path]::GetDirectoryName($resolvedWork) -eq $destination.TrimEnd('\') -and [IO.Path]::GetFileName($resolvedWork).StartsWith('.huiyi-package-') -and [IO.Directory]::Exists($resolvedWork)) {
        [IO.Directory]::Delete((Get-NativePath $resolvedWork),$true)
    }
}
