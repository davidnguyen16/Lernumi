[CmdletBinding()]
param(
    [switch]$Smoke,
    [switch]$Test,
    [switch]$SkipBuild,
    [switch]$Client
)

$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$backendComposeArguments = @('compose', '-f', (Join-Path $projectRoot 'server/compose.yaml'))

function Invoke-Docker {
    param([string[]]$DockerArguments)
    & docker @DockerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Docker command failed (exit $LASTEXITCODE). Fix the reported error and run this script again."
    }
}

Push-Location $projectRoot
try {
    $lernumiEnvPath = Join-Path $projectRoot 'server/.env'
    if (-not (Test-Path -LiteralPath $lernumiEnvPath -PathType Leaf)) {
        throw 'Create and configure server/.env locally before starting Lernumi. Environment files and templates are not stored in Git.'
    }
    if ($Client -and -not (Get-Command pnpm -ErrorAction SilentlyContinue)) {
        throw 'Install Node.js and pnpm before using -Client.'
    }
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        throw 'Install Docker Desktop and start its Linux engine first.'
    }
    Invoke-Docker -DockerArguments @('info', '--format', '{{.ServerVersion}}')

    $lernumiEnvironment = [IO.File]::ReadAllText($lernumiEnvPath)
    $lernumiKeyMatch = [Regex]::Match($lernumiEnvironment, '(?m)^[ \t]*APP_KEY[ \t]*=([^\r\n]*)')
    $lernumiCurrentKey = ($lernumiKeyMatch.Groups[1].Value -replace '#.*$', '').Trim().Trim('"', "'")
    if ([string]::IsNullOrWhiteSpace($lernumiCurrentKey)) {
        $lernumiBytes = New-Object byte[] 32
        $lernumiRandom = [System.Security.Cryptography.RandomNumberGenerator]::Create()
        try { $lernumiRandom.GetBytes($lernumiBytes) }
        finally { $lernumiRandom.Dispose() }
        $lernumiKeyLine = 'APP_KEY=base64:' + [Convert]::ToBase64String($lernumiBytes)
        if ($lernumiKeyMatch.Success) {
            $lernumiEnvironment = $lernumiEnvironment.Remove($lernumiKeyMatch.Index, $lernumiKeyMatch.Length).Insert($lernumiKeyMatch.Index, $lernumiKeyLine)
        } else {
            $lernumiEnvironment = $lernumiEnvironment.TrimEnd() + [Environment]::NewLine + $lernumiKeyLine + [Environment]::NewLine
        }
        [IO.File]::WriteAllText($lernumiEnvPath, $lernumiEnvironment)
    }

    if (-not $SkipBuild) {
        Invoke-Docker -DockerArguments ($backendComposeArguments + @('build', 'api'))
    }

    Invoke-Docker -DockerArguments ($backendComposeArguments + @('up', '-d', '--wait', '--wait-timeout', '120', 'postgres'))
    Invoke-Docker -DockerArguments ($backendComposeArguments + @('run', '--rm', '--no-deps', 'api', 'migrate', '--seed'))
    Invoke-Docker -DockerArguments ($backendComposeArguments + @('exec', '-T', 'postgres', 'psql', '-v', 'ON_ERROR_STOP=1', '-U', 'lernumi', '-d', 'postgres', '-f', '/docker-entrypoint-initdb.d/10-testing.sql'))
    Invoke-Docker -DockerArguments ($backendComposeArguments + @('up', '-d', '--wait', '--wait-timeout', '120'))

    if ($Smoke -or $Test) {
        Invoke-Docker -DockerArguments ($backendComposeArguments + @('exec', '-T', 'api', 'dotnet', 'Lernumi.Api.dll', 'smoke'))
    }

    $apiBinding = & docker @backendComposeArguments port api 8000
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the local API port.' }
    $apiPort = ($apiBinding | Select-Object -First 1) -replace '^.*:', ''
    Write-Host "Backend and PostgreSQL are ready. API: http://localhost:$apiPort"
    Write-Host "Database health: http://localhost:$apiPort/api/v1/health"
    Write-Host 'From the repository root, run docker compose -f server/compose.yaml down to stop; the database volume is retained.'

    if ($Client) {
        Push-Location (Join-Path $projectRoot 'client')
        try {
            & pnpm install --frozen-lockfile
            if ($LASTEXITCODE -ne 0) { throw 'Frontend dependency installation failed.' }
            Write-Host 'Frontend: http://localhost:3001/auth. Ctrl+C stops Next.js; Docker services keep running.'
            & pnpm dev
            if ($LASTEXITCODE -ne 0) { throw "Frontend stopped with exit code $LASTEXITCODE." }
        }
        finally {
            Pop-Location
        }
    }
}
finally {
    Pop-Location
}
