param([string] $OutputDirectory = (Join-Path $PSScriptRoot 'build'), [switch] $Verify, [switch] $CheckDevices)
$ErrorActionPreference = 'Stop'
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$version = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VERSION')).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'VERSION must contain major.minor.patch.' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path -LiteralPath (Join-Path $framework 'csc.exe'))) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$csc = Join-Path $framework 'csc.exe'
$source = Join-Path $PSScriptRoot 'src'
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$output = Join-Path $OutputDirectory '译席.exe'
$metadata = Join-Path ([IO.Path]::GetTempPath()) ('HuiyiBuild-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($metadata)
$generated = Join-Path $metadata 'Version.cs'
$manifest = Join-Path $metadata 'app.manifest'
try {
    [IO.File]::WriteAllText($generated,('[assembly: System.Reflection.AssemblyVersion("' + $version + '.0")]'))
    [xml]$xml = [IO.File]::ReadAllText((Join-Path $source 'app.manifest'))
    $xml.assembly.assemblyIdentity.SetAttribute('version', $version + '.0')
    $xml.Save($manifest)
    $common = @('/nologo','/platform:anycpu','/optimize+','/utf8output','/codepage:65001')
    foreach ($name in @('System.dll','System.Core.dll','System.Net.Http.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll','System.Windows.Forms.dll','System.Web.Extensions.dll','System.Security.dll','System.Xaml.dll','System.Xml.dll','WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll')) {
        $common += '/reference:' + (Join-Path $framework $name)
    }
    $common += '/reference:' + (Join-Path $framework 'System.Xml.Linq.dll')
    $common += & (Join-Path $source 'Materials\PdfLibraries.ps1') -Work $metadata -Cache (Join-Path $PSScriptRoot 'build\packages')
    foreach ($file in @('Main.xaml','Materials.xaml','TermBank.xaml','LinkProject.xaml','LiveSettings.xaml','Settings.xaml','Components.xaml','engine-components.json','Meeting.xaml','MeetingList.xaml','TermSheet.xaml','Theme.xaml','Mark.png')) {
        $common += '/resource:' + (Join-Path $source $file) + ',' + $file
    }
    $common += '/resource:' + (Join-Path $source 'cmudict\cmudict.dict.gz') + ',cmudict.dict.gz'
    $common += '/resource:' + (Join-Path $source 'cmudict\LICENSE.txt') + ',cmudict.LICENSE.txt'
    $common += '/win32icon:' + (Join-Path $source 'App.ico')
    $common += '/win32manifest:' + $manifest
    $common += $generated
    $common += @(Get-ChildItem -LiteralPath $source -Filter '*.cs' -Recurse -File | Sort-Object FullName | ForEach-Object FullName)
    & $csc '/target:winexe' "/out:$output" @common
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'speech\meeting_worker.py') -Destination (Join-Path $OutputDirectory 'meeting_worker.py')
    if ([Reflection.AssemblyName]::GetAssemblyName($output).Version.ToString(3) -ne $version) { throw 'Unexpected assembly version.' }
    if ($Verify) {
        $checkDir = Join-Path ([IO.Path]::GetTempPath()) ('HuiyiCheck-' + [Guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($checkDir)
        $check = Join-Path $checkDir 'Checks.exe'
        Copy-Item -LiteralPath (Join-Path $OutputDirectory 'meeting_worker.py') -Destination $checkDir
        $testSrc = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'tests') -Filter '*.cs' -File | ForEach-Object FullName)
        & $csc '/target:exe' '/main:Huiyi.Checks' "/out:$check" @common @testSrc
        if ($LASTEXITCODE -ne 0) { throw 'Check compilation failed.' }
        if ($CheckDevices) { & $check $checkDir devices } else { & $check $checkDir }
        if ($LASTEXITCODE -ne 0) { throw 'Verification failed.' }
    }
    Get-Item -LiteralPath $output | Select-Object FullName,Length
} finally {
    foreach ($file in [IO.Directory]::GetFiles($metadata)) { [IO.File]::Delete($file) }
    [IO.Directory]::Delete($metadata)
}
