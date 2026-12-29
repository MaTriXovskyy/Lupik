# Compiles tools/pdf-thumb/LupikPdfThumb.dll using the built-in .NET Framework 4.x csc.exe
# and Windows WinRT metadata (zero downloads, zero external SDKs).
# Uses plain .NET calls so it stays safe when dotnet build passes PowerShell 7's PSModulePath.
param(
    [Parameter(Mandatory = $true)]
    [string]$OutDll
)

$ErrorActionPreference = 'Stop'

$scriptDir = [System.IO.Path]::GetDirectoryName($MyInvocation.MyCommand.Path)
$srcDir = [System.IO.Path]::Combine($scriptDir, 'pdf-thumb')
$outDir = [System.IO.Path]::GetDirectoryName($OutDll)

$fwDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$csc = [System.IO.Path]::Combine($fwDir, 'csc.exe')
$winmdDir = 'C:\Windows\System32\WinMetadata'

if (-not [System.IO.File]::Exists($csc)) {
    throw "Built-in C# compiler not found: $csc"
}

[System.IO.Directory]::CreateDirectory($outDir) | Out-Null

$refs = @(
    "$fwDir\System.dll",
    "$fwDir\System.Core.dll",
    "$fwDir\System.Drawing.dll",
    "$fwDir\System.Xml.dll",
    "$fwDir\System.Runtime.dll",
    "$fwDir\System.Threading.Tasks.dll",
    "$fwDir\System.IO.dll",
    "$fwDir\System.Runtime.InteropServices.dll",
    "$fwDir\System.Runtime.WindowsRuntime.dll",
    "$winmdDir\Windows.Foundation.winmd",
    "$winmdDir\Windows.Storage.winmd",
    "$winmdDir\Windows.Data.winmd",
    "$winmdDir\Windows.Graphics.winmd",
    "$winmdDir\Windows.UI.winmd"
)

$cscArgs = @(
    '/nologo',
    '/target:library',
    '/platform:x64',
    '/optimize+',
    "/out:$OutDll"
)

foreach ($r in $refs) {
    if (-not [System.IO.File]::Exists($r)) {
        throw "Required Windows reference not found: $r"
    }
    $cscArgs += "/r:$r"
}

$sources = [System.IO.Directory]::GetFiles($srcDir, '*.cs')
[System.Array]::Sort($sources, [System.StringComparer]::Ordinal)
foreach ($src in $sources) {
    $cscArgs += $src
}

Write-Host "Building LupikPdfThumb.dll..."
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) {
    throw "LupikPdfThumb.dll compilation failed (exit code $LASTEXITCODE)."
}
Write-Host "LupikPdfThumb ready: $OutDll"
