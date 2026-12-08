<#
.SYNOPSIS
Checks that a published build is for the right processor, and that both programs run.

.DESCRIPTION
Run it on a machine with the same processor as the build. Agent Monitor mustn't already be
running, because a second copy exits straight away.
#>
param(
    [Parameter(Mandatory)] [string] $Path,
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'win-arm64')] [string] $Rid
)

$ErrorActionPreference = 'Stop'
$Path = (Resolve-Path $Path).Path

# The other DLLs are .NET code that runs on any processor.
$expected = if ($Rid -eq 'win-arm64') { 'Arm64' } else { 'Amd64' }
foreach ($name in 'AgentMonitor.exe', 'AgentMonitor.HookSink.exe', 'e_sqlite3.dll') {
    $stream = [IO.File]::OpenRead((Join-Path $Path $name))
    try {
        $machine = [Reflection.PortableExecutable.PEReader]::new($stream).PEHeaders.CoffHeader.Machine
    }
    finally {
        $stream.Dispose()
    }

    if ("$machine" -ne $expected) { throw "$name is $machine, not $expected" }
    Write-Host "$name is $machine"
}

# Keep away from any real sessions.
$root = Join-Path ([IO.Path]::GetTempPath()) "amcheck-$([guid]::NewGuid().ToString('N'))"
$status = Join-Path $root 'agent-monitor/status'
$null = New-Item -ItemType Directory -Path $status, (Join-Path $root 'sessions')
$oldClaude = $env:CLAUDE_CONFIG_DIR
$oldCodex = $env:CODEX_HOME
$env:CLAUDE_CONFIG_DIR = $root
$env:CODEX_HOME = Join-Path $root 'no-codex'
$tray = $null

try {
    '{"session_id":"check","hook_event_name":"Stop"}' | & (Join-Path $Path 'AgentMonitor.HookSink.exe')
    $marker = Join-Path $status 'check.json'
    if (-not (Test-Path $marker)) { throw "The hook sink didn't write a status file" }
    Write-Host 'The hook sink wrote a status file'

    # The tray app deletes old status files when it starts. Just checking that the process is
    # there isn't enough, because it stays open to show an error if .NET is missing.
    (Get-Item $marker).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-8)
    $tray = Start-Process (Join-Path $Path 'AgentMonitor.exe') -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ((Test-Path $marker) -and -not $tray.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }

    if ($tray.HasExited) { throw "The tray app exited with code $($tray.ExitCode). Is it already running?" }
    if (Test-Path $marker) { throw "The tray app didn't start up within 30 seconds" }

    # Long enough to create the icon and poll a few times.
    if ($tray.WaitForExit(5000)) { throw "The tray app exited with code $($tray.ExitCode) after starting" }
    Write-Host 'The tray app started and kept running'
}
finally {
    if ($tray -and -not $tray.HasExited) {
        $tray.Kill()
        $tray.WaitForExit()
    }

    $env:CLAUDE_CONFIG_DIR = $oldClaude
    $env:CODEX_HOME = $oldCodex
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
}
