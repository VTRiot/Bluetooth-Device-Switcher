# Codex: builds BTDS and its installer locally. Does not install or open either.
[CmdletBinding()]
param(
    [string]$InnoCompiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    [string]$ConnectorDirectory,
    [string]$BuildDirectory = (Join-Path $PSScriptRoot 'build')
)

$ErrorActionPreference = 'Stop'
$buildDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BuildDirectory)
[IO.Directory]::CreateDirectory($buildDirectory) | Out-Null
$connectorBuild = Join-Path $buildDirectory 'BluetoothDevicePairing'
if ($ConnectorDirectory) {
    $archive = Join-Path $ConnectorDirectory 'BluetoothDevicePairing.zip'
    $license = Join-Path $ConnectorDirectory 'LICENSE.txt'
    if ((Get-FileHash -LiteralPath $archive).Hash -ne '4BF4476FCD3E143C8143488E14BC82BD52CAECD38091CC9CAB7D5FE4B1F63839') {
        throw 'Use the verified BluetoothDevicePairing v14.0 archive.'
    }
    [IO.Directory]::CreateDirectory($connectorBuild) | Out-Null
    Copy-Item -LiteralPath $archive,$license -Destination $connectorBuild
    Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $connectorBuild 'official-release') -Force
}
$connectorArchive = Join-Path $connectorBuild 'BluetoothDevicePairing.zip'
if (!(Test-Path -LiteralPath $connectorArchive) -or
        (Get-FileHash -LiteralPath $connectorArchive).Hash -ne '4BF4476FCD3E143C8143488E14BC82BD52CAECD38091CC9CAB7D5FE4B1F63839') {
    throw 'Specify -ConnectorDirectory containing the official v14.0 ZIP and LICENSE.txt.'
}
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$packageDirectory = Join-Path $PSScriptRoot 'build/dependencies'
[IO.Directory]::CreateDirectory($packageDirectory) | Out-Null
$qrPackage = Join-Path $packageDirectory 'ZXing.Net.0.16.11.nupkg'
$qrHash = '7D39234D668E558B3D374D18116ED57021D7C0DF482801F1E1DB4F1DB9314EC3'
if (!(Test-Path -LiteralPath $qrPackage)) {
    $download = Join-Path $packageDirectory ('ZXing.Net-' + [Guid]::NewGuid().ToString('N') + '.nupkg')
    Invoke-WebRequest -Uri 'https://api.nuget.org/v3-flatcontainer/zxing.net/0.16.11/zxing.net.0.16.11.nupkg' -OutFile $download
    if ((Get-FileHash -LiteralPath $download).Hash -ne $qrHash) { throw 'ZXing.Net package verification failed.' }
    if (!(Test-Path -LiteralPath $qrPackage)) { [IO.File]::Move($download, $qrPackage) }
}
if ((Get-FileHash -LiteralPath $qrPackage).Hash -ne $qrHash) { throw 'ZXing.Net package verification failed.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$qrLibrary = Join-Path $buildDirectory 'zxing.dll'
$qrArchive = [IO.Compression.ZipFile]::OpenRead($qrPackage)
try {
    [IO.Compression.ZipFileExtensions]::ExtractToFile($qrArchive.GetEntry('lib/net48/zxing.dll'), $qrLibrary, $true)
} finally {
    $qrArchive.Dispose()
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ZXing.Net.LICENSE.txt') -Destination $buildDirectory

$executable = Join-Path $buildDirectory 'BTDS.exe'
$icon = Join-Path $PSScriptRoot 'Assets\BTDS.ico'
$manifest = Join-Path $PSScriptRoot 'BTDS\BTDS.manifest'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'BTDS') -Filter '*.cs' -File | ForEach-Object FullName)
$arguments = @(
    '/nologo', '/target:winexe', '/codepage:65001', '/optimize+', '/warnaserror+',
    "/out:$executable", "/win32icon:$icon", "/win32manifest:$manifest",
    '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Security.dll',
    '/reference:Microsoft.CSharp.dll',
    "/reference:$qrLibrary",
    (Join-Path $PSScriptRoot 'NativeBluetoothDisconnect.cs')
) + $sources
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "BTDS compiler exited with $LASTEXITCODE" }

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'BTDS\BTDS.exe.config') -Destination $buildDirectory
foreach ($support in @('Measure-BluetoothAudio.ps1', 'NativeBluetoothDisconnect.cs', 'WindowsAudioOutput.cs')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $support) -Destination $buildDirectory
}
& $InnoCompiler "/DBuildDir=$buildDirectory" (Join-Path $PSScriptRoot 'installer\BTDS.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compiler exited with $LASTEXITCODE" }
