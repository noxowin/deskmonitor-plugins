param(
    [string]$Package = (Join-Path $PSScriptRoot 'bin\Release\net48\localsend.plugin'),
    [string]$ExpectedVersion = ''
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

# This probe deliberately does not start DeskMonitor or show any window.
$marker = 'DeskMonitorPlugin1'
$bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Package).Path)
$magicOffset = $bytes.Length - $marker.Length
if ($magicOffset -lt 8 -or [Text.Encoding]::ASCII.GetString($bytes, $magicOffset, $marker.Length) -ne $marker) {
    throw 'Invalid DeskMonitor package marker.'
}
$manifestLength = [BitConverter]::ToInt32($bytes, $magicOffset - 4)
$exeLength = $magicOffset - 4 - $manifestLength
if ($manifestLength -le 0 -or $manifestLength -gt 16384 -or $exeLength -le 0) { throw 'Invalid manifest size.' }
$manifest = [Text.Encoding]::UTF8.GetString($bytes, $exeLength, $manifestLength) | ConvertFrom-Json
if ($manifest.id -ne 'monitor.localsend' -or ($ExpectedVersion -and $manifest.version -ne $ExpectedVersion)) {
    throw 'Unexpected plugin ID or version.'
}

function Get-HashBytes([byte[]]$data) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($data)) }
    finally { $sha.Dispose() }
}

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$build = Join-Path $root '.build'
$cache = Join-Path $build ('localsend-qa-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($cache) | Out-Null
$exe = Join-Path $cache 'payload.exe'
$out = [IO.File]::Create($exe)
try { $out.Write($bytes, 0, $exeLength) }
finally { $out.Dispose() }

$startInfo = [Diagnostics.ProcessStartInfo]::new($exe, '--poll')
$startInfo.RedirectStandardOutput = $true
$startInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$process = [Diagnostics.Process]::Start($startInfo)
try {
    $output = $process.StandardOutput.ReadToEndAsync()
    if (!$process.WaitForExit(10000)) { $process.Kill(); throw 'Plugin poll did not exit.' }
    $report = $output.GetAwaiter().GetResult() | ConvertFrom-Json
    if ($process.ExitCode -ne 0 -or $report.readings[0].label -ne 'LocalSend') { throw 'Plugin poll failed.' }
} finally { $process.Dispose() }

Add-Type -AssemblyName PresentationCore
foreach ($layer in $report.readings[0].symbol) {
    if ($layer.path.Length -gt 2000 -or $layer.path -notmatch '\A[MLCQZmlcqz0-9.,+\-\s]+\z') { throw 'Invalid icon syntax.' }
    $g = [Windows.Media.Geometry]::Parse('F1 ' + $layer.path)
    if ($g.Bounds.IsEmpty -or $g.Bounds.Left -lt 0 -or $g.Bounds.Right -gt 48 -or $g.Bounds.Top -lt 0 -or $g.Bounds.Bottom -gt 48) {
        throw 'Invalid icon bounds.'
    }
}
if ($report.readings[0].symbol.Count -ne 2) { throw 'Expected two LocalSend symbol layers.' }

$assembly = [Reflection.Assembly]::LoadFile($exe)
$deviceType = $assembly.GetType('LocalSendPlugin.DeviceSymbols', $true)
$deviceIcons = $deviceType.GetField('Panel').GetValue($null)
foreach ($path in @($deviceIcons.Phone, $deviceIcons.Tablet, $deviceIcons.Computer)) {
    if (!$path -or $path.Length -gt 2000 -or $path -notmatch '\A[MLCQZmlcqz0-9.,+\-\s]+\z') {
        throw 'Invalid device icon syntax.'
    }
    $bounds = [Windows.Media.Geometry]::Parse('F1 ' + $path).Bounds
    if ($bounds.IsEmpty -or $bounds.Left -lt 0 -or $bounds.Right -gt 48 -or $bounds.Top -lt 0 -or $bounds.Bottom -gt 48) {
        throw 'Invalid device icon bounds.'
    }
}
$resolver = $assembly.GetType('LocalSendPlugin.BundledTransport', $true).GetMethod('Resolve')
$runtime = $resolver.Invoke($null, [string[]]@([string]$cache))
$expected = Get-HashBytes ([IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'bridge.py')))
$bridge = Join-Path $runtime 'localsend\bridge.py'
if ((Get-HashBytes ([IO.File]::ReadAllBytes($bridge))) -ne $expected) { throw 'Packaged bridge source is stale.' }
if ($resolver.Invoke($null, [string[]]@([string]$cache)) -ne $runtime) { throw 'Runtime cache was not reused.' }
[IO.File]::WriteAllText($bridge, '# incomplete cache fixture')
if ($resolver.Invoke($null, [string[]]@([string]$cache)) -ne $runtime -or (Get-HashBytes ([IO.File]::ReadAllBytes($bridge))) -ne $expected) {
    throw 'Runtime cache repair did not restore exact packaged bytes.'
}
"Verified $($manifest.id) $($manifest.version): package, --poll, icon, bridge hash, cache reuse and repair."

$test = Join-Path $PSScriptRoot 'test_bridge.py'
$entry = "import sys,runpy; sys.path.insert(0,sys.argv[1]); path=sys.argv[2]; sys.argv=[path]; runpy.run_path(path,run_name='__main__')"
& (Join-Path $runtime 'python\python.exe') -B -X utf8 -c $entry (Join-Path $runtime 'localsend') $test
if ($LASTEXITCODE -ne 0) { throw 'Loopback transport tests failed.' }
