param([string] $Work, [string] $Cache)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# The desktop app reads these assemblies directly from an embedded, compressed resource.
$packages = @(
    @('pdfpig','0.1.16','net471','D67171846EA8C28F50359137065FEC4514266D7A32B23EAE6C5F2EBED8FFCFC4'),
    @('microsoft.bcl.hashcode','6.0.0','net462','F3B9B2BAB0BF8CC717D5FDF6D7AEE3EC54E36D9E85BD41347ACAE161319CBD6B'),
    @('system.memory','4.6.0','net462','3A10042B350CE9E11A1FDF4370668CCF6A452C6FEAFCDE0A556AAA881614385A'),
    @('system.buffers','4.6.0','net462','736425805075E8895F066B3960BB1308543F41E2A84BAA61D5AF6675192AFC97'),
    @('system.numerics.vectors','4.6.0','net462','7CA4B7B964361E647AF6F3610C7A8F2D834EB77AA98E25903976431EF444D475'),
    @('system.runtime.compilerservices.unsafe','6.1.0','net462','372AAAA51707BA6CD2C69B2044382E0F9486C1D50D1C16E8D0E39DCCB4C8CC25')
)
[void][IO.Directory]::CreateDirectory($Cache)
$bundlePath = Join-Path $Work 'pdf.zip'
$bundle = [IO.Compression.ZipFile]::Open($bundlePath, 'Create')
try {
    foreach ($package in $packages) {
        $name,$version,$framework,$hash = $package
        $file = "$name.$version.nupkg"
        $path = Join-Path $Cache $file
        if (!(Test-Path -LiteralPath $path)) {
            $download = Join-Path $Work $file
            Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/$name/$version/$file" -OutFile $download -TimeoutSec 90
            if ((Get-FileHash -LiteralPath $download).Hash -ne $hash) { throw "Unexpected package checksum: $file" }
            Copy-Item -LiteralPath $download -Destination $path
        }
        if ((Get-FileHash -LiteralPath $path).Hash -ne $hash) { throw "Verify or remove cached package: $path" }
        $archive = [IO.Compression.ZipFile]::OpenRead($path)
        try {
            foreach ($entry in $archive.Entries) {
                if ($entry.FullName -notlike "lib/$framework/*.dll" -or $entry.Name -like '*.Package.dll') { continue }
                $target = Join-Path $Work $entry.Name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($bundle,$target,$entry.Name)
                if ($name -in @('pdfpig','system.memory')) { '/reference:' + $target }
            }
        } finally { $archive.Dispose() }
    }
    foreach ($file in @('PdfPig.LICENSE.txt','PdfPig.NOTICES.txt','Microsoft.LICENSE.txt')) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($bundle,(Join-Path $PSScriptRoot $file),$file)
    }
} finally { $bundle.Dispose() }
'/resource:' + $bundlePath + ',pdf.zip'
