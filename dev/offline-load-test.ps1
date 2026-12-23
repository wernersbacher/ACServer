#Requires -Version 7.0
param(
    [ValidateRange('Positive')][int]$DurationSeconds = 300,
    [ValidateRange(1, 40)][int]$Bots = 1,
    [ValidateSet('', 'Timeout', 'PacketLoss', 'LowRate', 'HighPing', 'BelowLimits', 'Clearance', 'Kick', 'ServerOutage')][string]$Ghost = '',
    [ValidateRange(10, 60)][int]$SendRateHz = 18,
    # 0 = same as the send rate
    [ValidateRange(0, 120)][int]$ServerTickRateHz = 0,
    # This port and the next three are used, so that several runs can go in parallel
    [ValidateRange(1024, 65532)][int]$BasePort = 19600,
    # Use the existing build output (parallel runs must not build at the same time)
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$run = Join-Path ([System.IO.Path]::GetTempPath()) "assettoserver-loadtest-$([guid]::NewGuid().ToString('N'))"
$cfg = Join-Path $run 'cfg'
$track = Join-Path $run 'content/tracks/loadtest/data'
$car = Join-Path $run 'content/cars/loadtest_car'
$null = New-Item -ItemType Directory -Path $cfg, $track, $car
$serverName = Split-Path -Leaf $run
$httpPort = $basePort + 1
$pluginPort = $basePort + 2
$observerPort = $basePort + 3

@"
[SERVER]
NAME=$serverName
TRACK=loadtest
TCP_PORT=$basePort
UDP_PORT=$basePort
HTTP_PORT=$httpPort
UDP_PLUGIN_LOCAL_PORT=$pluginPort
UDP_PLUGIN_ADDRESS=127.0.0.1:$observerPort
REGISTER_TO_LOBBY=0
CLIENT_SEND_INTERVAL_HZ=$SendRateHz
MAX_CLIENTS=$Bots
TIME_OF_DAY_MULT=1

[PRACTICE]
INFINITE=1

[WEATHER_0]
GRAPHICS=3_clear_type=15
BASE_TEMPERATURE_AMBIENT=18
BASE_TEMPERATURE_ROAD=6
"@ | Set-Content -LiteralPath (Join-Path $cfg 'server_cfg.ini')

$slots = foreach ($slot in 0..($Bots - 1)) {
    @"
[CAR_$slot]
MODEL=loadtest_car
SKIN=loadtest

"@
}
$slots | Set-Content -LiteralPath (Join-Path $cfg 'entry_list.ini')

@'
UseSteamAuth: false
EnableUPnP: false
EnablePlugins: []
EnableServerDetails: false
EnableWeatherFx: false
MinimumCSPVersion: 3424
EnableLegacyPluginInterface: true
IgnoreConfigurationErrors:
  MissingTrackParams: true
'@ | Set-Content -LiteralPath (Join-Path $cfg 'extra_cfg.yml')
if ($ServerTickRateHz -gt 0) {
    "Network:`n  ServerTickRateHz: $ServerTickRateHz" | Add-Content -LiteralPath (Join-Path $cfg 'extra_cfg.yml')
}

# Exercise real checksum validation with synthetic local files.
"`n[SURFACE_0]`nKEY=ROAD" | Set-Content -LiteralPath (Join-Path $track 'surfaces.ini')
'Offline load test car content' | Set-Content -LiteralPath (Join-Path $car 'data.acd')

Write-Host "Offline load test files and logs: $run"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$cache = (dotnet nuget locals global-packages --list) -replace '^global-packages:\s*'
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $cache -PathType Container)) {
    throw 'The local NuGet package cache is unavailable.'
}

Push-Location -LiteralPath $repo
try {
    $serverProject = 'AssettoServer/AssettoServer.csproj'
    $botProject = 'AssettoServer.LoadTest/AssettoServer.LoadTest.csproj'
    if (-not $NoBuild) {
        dotnet build $serverProject --source $cache -p:NuGetAudit=false -p:UseSharedCompilation=false
        if ($LASTEXITCODE -ne 0) { throw 'Offline server build failed. Check the local SDK and NuGet cache.' }
        dotnet build $botProject --source $cache -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw 'Offline bot build failed. Check the local SDK and NuGet cache.' }
    }
    $serverDll = dotnet msbuild $serverProject -getProperty:TargetPath
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the local server executable.' }
    $botDll = dotnet msbuild $botProject -getProperty:TargetPath
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the local bot executable.' }
} finally {
    Pop-Location
}

# Stage the build outputs so Windows won't lock the checkout's binaries for the duration of a run.
$serverBuild = Join-Path $run 'server'
$botBuild = Join-Path $run 'bot'
Copy-Item -LiteralPath (Split-Path -Parent $serverDll) -Destination $serverBuild -Recurse -Force
Copy-Item -LiteralPath (Split-Path -Parent $botDll) -Destination $botBuild -Recurse -Force
$serverDll = Join-Path $serverBuild (Split-Path -Leaf $serverDll)
$botDll = Join-Path $botBuild (Split-Path -Leaf $botDll)

$start = [System.Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application).Source)
$start.WorkingDirectory = $run
$start.CreateNoWindow = $true
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.Environment['STATE_DIRECTORY'] = $run
$start.Environment['CONFIGURATION_DIRECTORY'] = $cfg
$start.Environment['CACHE_DIRECTORY'] = Join-Path $run 'cache'
$start.Environment['LOGS_DIRECTORY'] = Join-Path $run 'logs'
$start.ArgumentList.Add($serverDll)
$start.ArgumentList.Add('--offline')
$server = [System.Diagnostics.Process]::new()
$server.StartInfo = $start
$stdout = [System.IO.File]::Open((Join-Path $run 'server.log'), 'Create', 'Write', 'Read')
$stderr = [System.IO.File]::Open((Join-Path $run 'server-error.log'), 'Create', 'Write', 'Read')
$handler = [System.Net.Http.SocketsHttpHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [System.Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(1)
$started = $false

try {
    $started = $server.Start()
    if (-not $started) { throw 'Could not start the local server process.' }
    $server.StandardInput.Close()
    $copyOut = $server.StandardOutput.BaseStream.CopyToAsync($stdout)
    $copyErr = $server.StandardError.BaseStream.CopyToAsync($stderr)

    $startup = [System.Diagnostics.Stopwatch]::StartNew()
    $ready = $false
    while (-not $ready -and -not $server.HasExited -and $startup.Elapsed.TotalSeconds -lt 30) {
        try {
            $info = $client.GetStringAsync("http://127.0.0.1:$httpPort/INFO").GetAwaiter().GetResult() | ConvertFrom-Json
            $ready = $info.name -eq $serverName
        } catch {
            $ready = $false
        }
        if (-not $ready) { Start-Sleep -Milliseconds 200 }
    }
    if (-not $ready -or $server.HasExited) { throw "Local server did not start. See $run/server.log and server-error.log." }

    $botArgs = @('--http-port', $httpPort, '--content', $run, '--bots', $Bots)
    $botArgs += $Ghost ? @('--ghost', $Ghost) : @('--duration', $DurationSeconds)
    if ($Bots -eq 1) { $botArgs += @('--observe-port', $observerPort) }
    dotnet $botDll @botArgs
    if ($LASTEXITCODE -ne 0) { throw "The local load test failed. See $run/server.log and server-error.log." }
} finally {
    $client.Dispose()
    if ($started) {
        if (-not $server.HasExited) { $server.Kill() }
        $server.WaitForExit()
    }
    if ($copyOut) { $null = $copyOut.GetAwaiter().GetResult() }
    if ($copyErr) { $null = $copyErr.GetAwaiter().GetResult() }
    $stdout.Dispose()
    $stderr.Dispose()
    $server.Dispose()
}
