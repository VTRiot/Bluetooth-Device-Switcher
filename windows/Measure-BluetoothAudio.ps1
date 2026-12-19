#Requires -Version 5.1
<#
.SYNOPSIS
    BTDS Codex feasibility probe for one already paired Windows Classic device.
.DESCRIPTION
    Run in Windows PowerShell 5.1. Status and NativeRadioStatus are read-only. Connect and Disconnect
    use the locally staged BluetoothDevicePairing 14.0 release and can change
    the selected device's audio routing. Identifiers stay local.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Status', 'Preflight', 'Connect', 'Disconnect', 'NativeRadioStatus', 'DisconnectNative')]
    [string]$Operation = 'Status',
    [ValidateNotNullOrEmpty()]
    [string]$DeviceName,
    [ValidatePattern('^[0-9A-Fa-f]{12}$')]
    [string]$DeviceAddress,
    [string]$ReleaseDirectory,
    [switch]$ResultCodeOnly,
    [switch]$SelectOutput,
    [switch]$WaitForSource
)

$ErrorActionPreference = 'Stop'
if (!$DeviceName -and !$DeviceAddress) { throw 'Specify a paired device by name or address.' }
if ($SelectOutput -and $Operation -ne 'Connect') { throw 'Output selection requires Connect.' }
if ($WaitForSource -and ($Operation -ne 'Connect' -or !$ResultCodeOnly)) {
    throw 'Waiting for the source requires a machine-readable Connect operation.'
}
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$bluetooth = [Windows.Devices.Bluetooth.BluetoothDevice, Windows.Devices.Bluetooth, ContentType=WindowsRuntime]
$deviceInformation = [Windows.Devices.Enumeration.DeviceInformation, Windows.Devices.Enumeration, ContentType=WindowsRuntime]
$collection = [Windows.Devices.Enumeration.DeviceInformationCollection, Windows.Devices.Enumeration, ContentType=WindowsRuntime]
$media = [Windows.Media.Devices.MediaDevice, Windows.Media.Devices, ContentType=WindowsRuntime]
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
} | Select-Object -First 1

function Read-WinRt($Operation, [type]$ResultType) {
    $task = $asTask.MakeGenericMethod($ResultType).Invoke($null, @($Operation))
    if (!$task.Wait(8000)) { throw 'Windows Bluetooth query timed out.' }
    $task.Result
}

function Test-DefaultRenderContainer([guid]$Container) {
    $renderId = $media::GetDefaultAudioRenderId(0)
    if ($renderId -notmatch '\{[0-9a-f-]{36}\}') { return $null }
    $endpointGuid = $Matches[0]
    $endpoint = @(Get-PnpDevice -Class AudioEndpoint -PresentOnly | Where-Object {
        $_.InstanceId.EndsWith($endpointGuid, [StringComparison]::OrdinalIgnoreCase)
    })
    if ($endpoint.Count -ne 1) { return $null }
    $value = Get-PnpDeviceProperty -InstanceId $endpoint[0].InstanceId -KeyName DEVPKEY_Device_ContainerId
    [guid]$value.Data -eq $Container
}

function Get-Sha256([System.IO.Stream]$Stream) {
    $algorithm = [System.Security.Cryptography.SHA256]::Create()
    try {
        [BitConverter]::ToString($algorithm.ComputeHash($Stream)).Replace('-', '')
    } finally {
        $algorithm.Dispose()
    }
}

function Get-FileSha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try { Get-Sha256 $stream }
    finally { $stream.Dispose() }
}

function Get-VerifiedCli([string]$Path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archivePath = Join-Path $Path 'BluetoothDevicePairing.zip'
    $exePath = (Resolve-Path -LiteralPath (Join-Path $Path 'official-release\BluetoothDevicePairing.exe')).Path
    $releaseHash = '4BF4476FCD3E143C8143488E14BC82BD52CAECD38091CC9CAB7D5FE4B1F63839'
    if ((Get-FileSha256 $archivePath) -ne $releaseHash) { throw 'Unexpected release archive.' }
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $entry = $archive.GetEntry('BluetoothDevicePairing.exe')
        if (!$entry) { throw 'Expected release executable is missing.' }
        $stream = $entry.Open()
        try { $entryHash = Get-Sha256 $stream }
        finally { $stream.Dispose() }
    } finally { $archive.Dispose() }
    if ((Get-FileSha256 $exePath) -ne $entryHash) { throw 'Extracted executable differs from release.' }
    $exePath
}

function Invoke-BluetoothCli([string]$Executable, [string]$Verb, [string]$Address) {
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $Executable
    $start.Arguments = "$Verb --mac $Address --type Bluetooth"
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(10000)) {
            $process.Kill()
            [void]$process.WaitForExit(2000)
            return @{ ExitCode = $null; TimedOut = $true; PairedConnectPath = $false; FailureDetail = $null }
        }
        $output = $stdout.Result + $stderr.Result
        $failure = $null
        if ($process.ExitCode -ne 0) {
            $failure = $output -split '\r?\n' | Where-Object {
                $_ -match 'error|failed|exception|HRESULT|invalid|not connected|not supported|--type|Unrecognized' -and $_ -notmatch '^\s*at '
            } | Select-Object -First 3
            $failure = ($failure -join ' | ') -replace '(?i)(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}|\b[0-9a-f]{12}\b', '[address]'
        }
        @{
            ExitCode = $process.ExitCode
            TimedOut = $false
            PairedConnectPath = $output -match 'already paired\. Connecting associated audio devices'
            FailureDetail = $failure
        }
    } finally { $process.Dispose() }
}

if ($DeviceAddress) {
    $device = Read-WinRt ($bluetooth::FromBluetoothAddressAsync([Convert]::ToUInt64($DeviceAddress, 16))) $bluetooth
} else {
    $paired = @(Read-WinRt ($deviceInformation::FindAllAsync($bluetooth::GetDeviceSelectorFromPairingState($true))) $collection |
        Where-Object Name -eq $DeviceName)
    if ($paired.Count -ne 1) { throw 'Expected exactly one paired Classic device with that name.' }
    $device = Read-WinRt ($bluetooth::FromIdAsync($paired[0].Id)) $bluetooth
}
if (!$device) { throw 'Windows did not return the paired device.' }

try {
    if (!$device.DeviceInformation.Pairing.IsPaired) { throw 'Windows did not return a paired Classic device.' }
    if ($Operation -eq 'Preflight') {
        if ($device.ClassOfDevice.MajorClass.ToString() -ne 'AudioVideo') {
            throw 'The paired device is not a Classic Audio/Video device.'
        }
        try {
            if (!$ReleaseDirectory) { throw 'ReleaseDirectory is required for the CLI operation.' }
            [void](Get-VerifiedCli $ReleaseDirectory)
        } catch {
            if (!$ResultCodeOnly) { throw }
            'CONNECTOR_INVALID'
            exit 1
        }
        'READY'
        return
    }
    $localAddress = ('{0:X12}' -f $device.BluetoothAddress)
    $instanceId = 'BTHENUM\DEV_' + $localAddress + '\'
    $nodes = @(Get-PnpDevice -Class Bluetooth -PresentOnly | Where-Object {
        $_.InstanceId.StartsWith($instanceId, [StringComparison]::OrdinalIgnoreCase)
    })
    if ($nodes.Count -ne 1) { throw 'Expected exactly one Classic device node for the paired address.' }
    $container = [guid](Get-PnpDeviceProperty -InstanceId $nodes[0].InstanceId -KeyName DEVPKEY_Device_ContainerId).Data
    $before = $device.ConnectionStatus.ToString()
    $result = [ordered]@{
        Device = $device.Name
        Operation = $Operation
        LinkBefore = $before
        LinkAfter = $before
        DefaultRenderMatchesDevice = $null
    }

    if ($Operation -in 'NativeRadioStatus', 'DisconnectNative') {
        if ($device.ClassOfDevice.MajorClass.ToString() -ne 'AudioVideo') {
            throw 'The native probe is limited to a paired Classic Audio/Video device.'
        }
        Add-Type -Path (Join-Path $PSScriptRoot 'NativeBluetoothDisconnect.cs')
        if ($Operation -eq 'NativeRadioStatus') {
            $result['NativeRadioHandleAvailable'] = [NativeBluetoothDisconnect]::CheckSingleRadio()
        }
    }

    if ($Operation -in 'Connect', 'Disconnect', 'DisconnectNative') {
        if (!$device.DeviceInformation.Pairing.IsPaired) { throw 'The device is no longer paired.' }
        $expected = if ($Operation -eq 'Connect') { 'Connected' } else { 'Disconnected' }
        if ($before -eq $expected -and !($Operation -eq 'Connect' -and $SelectOutput)) { throw 'The link is already in the requested state.' }
        if (!$PSCmdlet.ShouldProcess($device.Name, $Operation)) { return }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        if ($Operation -eq 'DisconnectNative') {
            $request = @{
                ExitCode = [NativeBluetoothDisconnect]::Request($device.BluetoothAddress)
                TimedOut = $false
            }
        } elseif ($before -eq 'Connected' -and $Operation -eq 'Connect') {
            $request = @{ ExitCode = 0; TimedOut = $false; PairedConnectPath = $true }
        } else {
            if (!$ReleaseDirectory) { throw 'ReleaseDirectory is required for the CLI operation.' }
            try {
                $exe = Get-VerifiedCli $ReleaseDirectory
            } catch {
                if (!$ResultCodeOnly) { throw }
                'CONNECTOR_INVALID'
                exit 1
            }
            $verb = if ($Operation -eq 'Connect') { 'pair-by-mac' } else { 'disconnect-bluetooth-audio-device-by-mac' }
            $address = $localAddress -replace '..(?!$)', '$0:'
            if ($WaitForSource) {
                [Console]::WriteLine('PREPARED')
                [Console]::Out.Flush()
                if ([Console]::ReadLine() -cne 'CONNECT') {
                    'SOURCE_NOT_RELEASED'
                    exit 1
                }
                if (!$device.DeviceInformation.Pairing.IsPaired) { throw 'The device is no longer paired.' }
            }
            $clock.Restart()
            $request = Invoke-BluetoothCli $exe $verb $address
        }
        $result['RequestExitCode'] = $request.ExitCode
        $result['RequestElapsedMs'] = $clock.ElapsedMilliseconds
        $result['RequestTimedOut'] = $request.TimedOut
        if ($request.FailureDetail) { $result['RequestFailureDetail'] = $request.FailureDetail }
        if ($Operation -eq 'Connect') { $result['PairedConnectPath'] = $request.PairedConnectPath }
        do {
            $result.LinkAfter = $device.ConnectionStatus.ToString()
            if ($result.LinkAfter -eq $expected) { break }
            Start-Sleep -Milliseconds 200
        } while ($clock.ElapsedMilliseconds -lt $result.RequestElapsedMs + 8000)
        $result['LinkObservedMs'] = $clock.ElapsedMilliseconds
        $result['ReachedExpectedLink'] = $result.LinkAfter -eq $expected
        if ($Operation -eq 'DisconnectNative') {
            $pairedAfter = @(Read-WinRt ($deviceInformation::FindAllAsync($bluetooth::GetDeviceSelectorFromPairingState($true))) $collection |
                Where-Object Id -eq $device.DeviceInformation.Id)
            $result['PairingPreserved'] = $pairedAfter.Count -eq 1
        }
    }
    $linkReadyForOutput = $SelectOutput -and $result.ReachedExpectedLink -and
        $result.RequestExitCode -eq 0 -and $result.PairedConnectPath
    if ($linkReadyForOutput) {
        $endpointClock = [Diagnostics.Stopwatch]::StartNew()
        $attemptedEndpoint = $null
        do {
            try {
                $result['DefaultRenderMatchesDevice'] = Test-DefaultRenderContainer $container
                if ($result.DefaultRenderMatchesDevice) { break }
                $outputCandidates = @(Read-WinRt ($deviceInformation::FindAllAsync($media::GetAudioRenderSelector())) $collection |
                    Where-Object IsEnabled | ForEach-Object {
                        if ($_.Id -match '\{0\.0\.0\.00000000\}\.\{[0-9a-f-]{36}\}') {
                            $endpointId = $Matches[0]
                            $property = Get-PnpDeviceProperty -InstanceId ('SWD\MMDEVAPI\' + $endpointId) `
                                -KeyName DEVPKEY_Device_ContainerId -ErrorAction SilentlyContinue
                            if ($property -and [guid]$property.Data -eq $container) {
                                $endpointId
                            }
                        }
                    } | Select-Object -Unique)
                if ($device.ConnectionStatus.ToString() -ne 'Connected') { break }
                if ($outputCandidates.Count -eq 1 -and $outputCandidates[0] -ne $attemptedEndpoint) {
                    if (!('WindowsAudioOutput' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'WindowsAudioOutput.cs') }
                    [WindowsAudioOutput]::SetDefaultPlayback($outputCandidates[0])
                    $attemptedEndpoint = $outputCandidates[0]
                }
            } catch {
                $result['OutputSelectionError'] = $_.Exception.GetType().Name
            }
            Start-Sleep -Milliseconds 350
        } while ($endpointClock.ElapsedMilliseconds -lt 12000)
    }
    try {
        $result['DefaultRenderMatchesDevice'] = Test-DefaultRenderContainer $container
    } catch {
        $result['OutputSelectionError'] = $_.Exception.GetType().Name
    }
    if ($ResultCodeOnly) {
        if ($result.RequestTimedOut) { 'CONNECT_TIMED_OUT' }
        elseif ($result.RequestExitCode -ne 0) { 'CONNECT_REJECTED' }
        elseif (!$result.PairedConnectPath) { 'CONNECT_PATH_UNVERIFIED' }
        elseif ($result.LinkAfter -ne 'Connected') { 'LINK_UNCONFIRMED' }
        elseif ($result.DefaultRenderMatchesDevice) { 'ROUTED' }
        else { 'LINK_ONLY' }
    } else {
        [pscustomobject]$result
    }
} finally { $device.Dispose() }

if ($Operation -in 'Connect', 'Disconnect', 'DisconnectNative' -and ($result.RequestExitCode -ne 0 -or !$result.ReachedExpectedLink -or
    ($Operation -eq 'Connect' -and !$result.PairedConnectPath) -or
    ($Operation -eq 'DisconnectNative' -and !$result.PairingPreserved))) {
    exit 1
}
