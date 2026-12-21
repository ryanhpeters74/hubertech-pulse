<#
.SYNOPSIS
    Builds (when needed) and runs Hubertech.Pulse locally at http://127.0.0.1:<Port>.

.DESCRIPTION
    Windows PowerShell 5.1 launcher for intermittent, local-only use.
      1. Builds the Angular SPA into src\Hubertech.Pulse.Api\wwwroot when -Rebuild is given or wwwroot\index.html is missing.
      2. Publishes the API (Release) to artifacts\api-release when -Rebuild is given, the DLL is missing, or the UI was just rebuilt.
         The published wwwroot is replaced each time, so it holds exactly the current UI build (MapLibre assets included).
      3. Runs "dotnet <dll>" directly (not "dotnet run", which leaves an orphaned child process on Ctrl+C),
         waits for /health, opens the browser, and stops the API when you press Ctrl+C.

.PARAMETER Rebuild
    Rebuild the Angular UI and republish the API even if build output already exists.

.PARAMETER Port
    Loopback port to listen on (1024-65535). Default 5180.

.PARAMETER NoBrowser
    Do not open the browser once the API is healthy.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\start-pulse.ps1 -Rebuild -Port 5181 -NoBrowser
#>
[CmdletBinding()]
param(
    [switch]$Rebuild,

    [ValidateRange(1024, 65535)]
    [int]$Port = 5180,

    [switch]$NoBrowser
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------------------------------------ Paths

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$webDir = Join-Path $repoRoot 'src\hubertech-pulse-web'
$apiDir = Join-Path $repoRoot 'src\Hubertech.Pulse.Api'
$apiProject = Join-Path $apiDir 'Hubertech.Pulse.Api.csproj'
$wwwroot = Join-Path $apiDir 'wwwroot'
$indexHtml = Join-Path $wwwroot 'index.html'
$publishDir = Join-Path $repoRoot 'artifacts\api-release'
$apiDll = Join-Path $publishDir 'Hubertech.Pulse.Api.dll'
$baseUrl = "http://127.0.0.1:$Port"
$healthUrl = "$baseUrl/health"
$defaultDatabase = Join-Path $env:LOCALAPPDATA 'Hubertech.Pulse\hubertech_pulse.db'

function Get-NormalizedPath([string]$Path) {
    return [System.IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
}

function Get-RequiredCommand([string[]]$Names, [string]$Hint) {
    foreach ($name in $Names) {
        $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $command) {
            return $command.Source
        }
    }
    throw "'$($Names[0])' was not found on PATH. $Hint"
}

<# Reads the browser bundle directory from angular.json (application builder: outputPath string or { base, browser }). #>
function Get-AngularBrowserOutput {
    $angularJson = Join-Path $webDir 'angular.json'
    if (-not (Test-Path -LiteralPath $angularJson)) {
        throw "Cannot find $angularJson."
    }
    $workspace = Get-Content -LiteralPath $angularJson -Raw | ConvertFrom-Json
    $project = $workspace.projects.PSObject.Properties | Select-Object -First 1
    if ($null -eq $project) {
        throw "angular.json defines no projects."
    }
    $outputPath = $project.Value.architect.build.options.outputPath
    if ($null -eq $outputPath) {
        throw "angular.json has no build.options.outputPath for project '$($project.Name)'."
    }

    if ($outputPath -is [string]) {
        $base = $outputPath
        $browser = 'browser'
    }
    else {
        $base = $outputPath.base
        $browser = 'browser'
        if ($outputPath.PSObject.Properties.Name -contains 'browser') {
            $browser = [string]$outputPath.browser
        }
    }

    $baseFull = Join-Path $webDir $base
    if ([string]::IsNullOrEmpty($browser)) {
        return Get-NormalizedPath $baseFull
    }
    return Get-NormalizedPath (Join-Path $baseFull $browser)
}

function Clear-Directory([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        Get-ChildItem -LiteralPath $Path -Force | Remove-Item -Recurse -Force
    }
    else {
        New-Item -ItemType Directory -Path $Path | Out-Null
    }
}

function Test-PortFree([int]$PortNumber) {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $PortNumber)
    try {
        $listener.Start()
        return $true
    }
    catch {
        return $false
    }
    finally {
        $listener.Stop()
    }
}

function Stop-PulseApi($Process) {
    if ($null -eq $Process) {
        return
    }
    if (-not $Process.HasExited) {
        # With -NoNewWindow the API shares this console, so Ctrl+C already asked it to shut down; give it a moment.
        if (-not $Process.WaitForExit(5000)) {
            Write-Host "Stopping API process $($Process.Id)..."
            Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue
            $Process.WaitForExit(5000) | Out-Null
        }
    }
}

# ------------------------------------------------------------------------------------------ .gitignore

$gitignore = Join-Path $repoRoot '.gitignore'
$ignored = $false
if (Test-Path -LiteralPath $gitignore) {
    $ignored = [bool](Select-String -LiteralPath $gitignore -Pattern '^/?artifacts/?\s*$' -Quiet)
}
if (-not $ignored) {
    Add-Content -LiteralPath $gitignore -Value "`r`n# Local launcher output (scripts/start-pulse.ps1)`r`nartifacts/" -Encoding UTF8
    Write-Host "Added artifacts/ to .gitignore."
}

# ------------------------------------------------------------------------------------------ UI build

$uiBuilt = $false
if ($Rebuild -or -not (Test-Path -LiteralPath $indexHtml)) {
    $npm = Get-RequiredCommand @('npm.cmd', 'npm') 'Install Node.js (which includes npm) and open a new terminal.'
    $browserOutput = Get-AngularBrowserOutput
    $wwwrootFull = Get-NormalizedPath $wwwroot
    $buildsIntoWwwroot = [string]::Equals($browserOutput, $wwwrootFull, [System.StringComparison]::OrdinalIgnoreCase)

    if ($buildsIntoWwwroot) {
        # angular.json writes straight into wwwroot: clear it first so stale hashed bundles cannot survive.
        Clear-Directory $wwwroot
    }

    Push-Location -LiteralPath $webDir
    try {
        if (-not (Test-Path -LiteralPath (Join-Path $webDir 'node_modules'))) {
            Write-Host 'Installing npm packages (npm ci)...'
            & $npm 'ci'
            if ($LASTEXITCODE -ne 0) {
                throw "npm ci failed with exit code $LASTEXITCODE."
            }
        }
        Write-Host 'Building the Angular UI (production)...'
        $npmArgs = @('run', 'build', '--', '--configuration', 'production')
        & $npm @npmArgs
        if ($LASTEXITCODE -ne 0) {
            throw "npm run build failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    if (-not $buildsIntoWwwroot) {
        if (-not (Test-Path -LiteralPath (Join-Path $browserOutput 'index.html'))) {
            throw "The Angular build finished but $browserOutput\index.html does not exist."
        }
        Clear-Directory $wwwroot
        Copy-Item -Path (Join-Path $browserOutput '*') -Destination $wwwroot -Recurse -Force
    }

    if (-not (Test-Path -LiteralPath $indexHtml)) {
        throw "The UI build did not produce $indexHtml."
    }
    $uiBuilt = $true
}

# ------------------------------------------------------------------------------------------ API publish

if ($Rebuild -or $uiBuilt -or -not (Test-Path -LiteralPath $apiDll)) {
    $dotnetPath = Get-RequiredCommand @('dotnet.exe', 'dotnet') 'Install the .NET 10 SDK (see global.json).'
    Write-Host "Publishing the API (Release) to $publishDir..."
    # dotnet publish never deletes old files: clear the published wwwroot so stale hashed bundles cannot pile up.
    $publishedWwwroot = Join-Path $publishDir 'wwwroot'
    if (Test-Path -LiteralPath $publishedWwwroot) {
        Remove-Item -LiteralPath $publishedWwwroot -Recurse -Force
    }
    # Run from the repo root so global.json selects the pinned SDK.
    Push-Location -LiteralPath $repoRoot
    try {
        & $dotnetPath 'publish' $apiProject '-c' 'Release' '-o' $publishDir '--nologo'
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }
    if (-not (Test-Path -LiteralPath $apiDll)) {
        throw "dotnet publish finished but $apiDll does not exist."
    }
}

# ------------------------------------------------------------------------------------------ Run

$null = Get-RequiredCommand @('dotnet.exe', 'dotnet') 'Install the .NET 10 runtime.'
if (-not (Test-PortFree $Port)) {
    Write-Host "start-pulse: port $Port on 127.0.0.1 is already in use. Close the other instance or pass -Port <number>." -ForegroundColor Red
    exit 1
}

$exitCode = 0
$api = $null
try {
    # The content root is the working directory, so wwwroot and appsettings.json come from the published folder.
    $arguments = @("`"$apiDll`"", '--urls', "`"$baseUrl`"")
    $api = Start-Process -FilePath 'dotnet' -ArgumentList $arguments -WorkingDirectory $publishDir -PassThru -NoNewWindow
    $null = $api.Handle # keeps the process handle so ExitCode stays readable after exit (Windows PowerShell quirk)

    $deadline = (Get-Date).AddSeconds(30)
    $healthy = $false
    while ((Get-Date) -lt $deadline) {
        if ($api.HasExited) {
            throw "The API exited during startup with exit code $($api.ExitCode). See the log output above."
        }
        try {
            $health = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 2 -UseBasicParsing
            if ($null -ne $health -and $health.status -eq 'Healthy') {
                $healthy = $true
                break
            }
        }
        catch {
            # Not listening yet.
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $healthy) {
        throw "The API did not report healthy at $healthUrl within 30 seconds."
    }

    if (-not $NoBrowser) {
        Start-Process $baseUrl
    }

    Write-Host ''
    Write-Host 'Hubertech.Pulse is running.' -ForegroundColor Green
    Write-Host "  URL:      $baseUrl"
    Write-Host "  PID:      $($api.Id)"
    Write-Host "  Database: $defaultDatabase (default location)"
    Write-Host "  Backup:   Invoke-RestMethod -Method Post -Uri $baseUrl/api/system/backup"
    Write-Host '  Press Ctrl+C to stop.'
    Write-Host ''

    while (-not $api.HasExited) {
        Start-Sleep -Milliseconds 500
    }
    $exitCode = $api.ExitCode
    if ($exitCode -ne 0) {
        Write-Host "The API stopped with exit code $exitCode." -ForegroundColor Yellow
    }
}
catch {
    Write-Host "start-pulse: $($_.Exception.Message)" -ForegroundColor Red
    $exitCode = 1
}
finally {
    # Runs on normal exit, on errors and on Ctrl+C.
    Stop-PulseApi $api
}

exit $exitCode
