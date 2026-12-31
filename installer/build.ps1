param(
    [string] $WixDirectory = $env:WIX,
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\dist'),
    [switch] $Verify
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (!$WixDirectory) { throw 'Specify the WiX 3.14.1 binaries directory with -WixDirectory.' }
$wix = (Resolve-Path -LiteralPath $WixDirectory).Path
if (!(Test-Path -LiteralPath (Join-Path $wix 'candle.exe'))) { $wix = Join-Path $wix 'bin' }
$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($dest)
$version = [IO.File]::ReadAllText((Join-Path $root 'VERSION')).Trim()
$work = Join-Path ([IO.Path]::GetTempPath()) ('HuiyiMsi-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
try {
    & (Join-Path $root 'build.ps1') -OutputDirectory $work -Verify:$Verify
    & (Join-Path $wix 'candle.exe') -nologo -arch x64 "-dAppVersion=$version" "-dProjectDir=$root" "-dProgramDir=$work" -out (Join-Path $work 'Huiyi.wixobj') (Join-Path $PSScriptRoot 'Huiyi.wxs')
    if ($LASTEXITCODE -ne 0) { throw 'WiX compilation failed.' }
    $package = Join-Path $work 'LingoSeat-Setup-x64.msi'
    & (Join-Path $wix 'light.exe') -nologo '-cultures:zh-CN' -ext (Join-Path $wix 'WixUIExtension.dll') -out $package (Join-Path $work 'Huiyi.wixobj')
    if ($LASTEXITCODE -ne 0) { throw 'MSI packaging failed.' }
    $final = Join-Path $dest 'LingoSeat-Setup-x64.msi'
    Copy-Item -LiteralPath $package -Destination $final -Force
    Get-FileHash -LiteralPath $final -Algorithm SHA256
} finally {
    $absolute = [IO.Path]::GetFullPath($work)
    if ([IO.Path]::GetDirectoryName($absolute) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and [IO.Path]::GetFileName($absolute).StartsWith('HuiyiMsi-')) {
        [IO.Directory]::Delete($absolute,$true)
    }
}
