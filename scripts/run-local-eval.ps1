# Asks the 30 evaluation questions in both modes (RAG and GraphRAG) with the free local model.
#
#   powershell -ExecutionPolicy Bypass -File scripts\run-local-eval.ps1
#
# About 2 hours on a laptop CPU, longer if it is busy. Free: it never calls Claude. It starts Docker if needed, keeps the PC
# awake (plugged in, lid open), saves every answer, and puts the normal stack back at the end.
# Interrupted? Run it again: it continues where it stopped. See docs/phase2/local-model.md.
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)

function Write-Step([string]$text) { Write-Host "[$(Get-Date -Format 'HH:mm')] $text" -ForegroundColor Cyan }

function Test-Docker {
    # cmd hides the error text: in Windows PowerShell a redirected native error would stop the script.
    cmd /c "docker info >nul 2>nul"
    return $LASTEXITCODE -eq 0
}

function Invoke-Compose {
    & docker compose --profile local-chat @args
    if ($LASTEXITCODE -ne 0) { throw "docker compose $args failed" }
}

function Wait-Healthy([string]$service, [int]$minutes) {
    $until = (Get-Date).AddMinutes($minutes)
    while ((docker inspect -f '{{.State.Health.Status}}' "scraper-$service-1") -ne 'healthy') {
        if ((Get-Date) -gt $until) { throw "$service is not healthy after $minutes minutes (docker logs scraper-$service-1)" }
        Start-Sleep 5
    }
}

# Keeps Windows from going to sleep while this script runs; the screen may still turn off.
Add-Type -Namespace Eval -Name Power -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);'
[void][Eval.Power]::SetThreadExecutionState([uint32]2147483649) # continuous + system required

$changed = $false
try {
    if (-not (Test-Docker)) {
        Write-Step 'Starting Docker Desktop...'
        Start-Process "$env:ProgramFiles\Docker\Docker\Docker Desktop.exe"
        $until = (Get-Date).AddMinutes(8)
        while (-not (Test-Docker)) {
            if ((Get-Date) -gt $until) { throw 'Docker did not start within 8 minutes. Open Docker Desktop, then run this again.' }
            Start-Sleep 5
        }
    }

    Write-Step 'Starting the local model (the workers, browser and test site are paused to free memory)...'
    $changed = $true
    $env:AI_CHAT_PROVIDER = 'Local'
    $env:AI_QUERY_TIMEOUT_SECONDS = '120'
    $env:EXTRACTION_ENABLED = 'true' # as in the normal stack; extraction only runs when asked for
    Invoke-Compose up -d --no-build embeddings chat api
    Invoke-Compose stop worker browser testsite
    Wait-Healthy 'embeddings' 10
    Wait-Healthy 'chat' 15
    Wait-Healthy 'api' 5

    # The generated admin password, read from the container and never shown.
    $line = docker exec scraper-api-1 cat /secrets/env | Where-Object { $_ -match '^(export )?ADMIN_PASSWORD=' } | Select-Object -First 1
    if (-not $line) { throw 'No admin password in the secrets volume' }
    $env:SCRAPER_USER = 'admin'
    $env:SCRAPER_PASSWORD = ($line -replace '^(export )?ADMIN_PASSWORD=', '').Trim("'", '"', ' ')
    $env:PYTHONIOENCODING = 'utf-8'

    Write-Step 'Asking the questions. When the first line "sf01: ..." appears (about 5 minutes), it works and you can leave.'
    foreach ($mode in 'rag', 'graph') {
        $folder = if ($mode -eq 'graph') { 'eval\results\graph-local' } else { 'eval\results\small-local' }
        if ((Test-Path "$folder\summary.json") -and -not (Test-Path "$folder\progress.jsonl")) {
            Write-Step "Mode ${mode}: already finished ($folder)."
            continue
        }

        # Each try keeps the good answers and repeats only the failed ones. The last try keeps failures as errors.
        for ($try = 1; $try -le 4; $try++) {
            Write-Step "Mode ${mode}, try $try of 4"
            $extra = if ($try -eq 4) { @('--keep-failures') } else { @() }
            & python eval/run_eval.py run --mode $mode --no-judge --label local --resume @extra
            if ($LASTEXITCODE -eq 0) { break }
            if ($try -eq 4) { throw "Mode $mode did not finish. The answers so far are saved: run this script again to continue." }
            Start-Sleep 60
        }
    }

    Write-Step 'FINISHED: both modes are answered. Next: grade the answers.'
}
finally {
    $env:SCRAPER_PASSWORD = $null
    if ($changed) {
        Write-Step 'Putting the normal stack back (free fake answers)...'
        $env:AI_CHAT_PROVIDER = 'Fake'
        $env:AI_QUERY_TIMEOUT_SECONDS = $null
        & docker compose --profile local-chat stop chat
        & docker compose up -d --no-build
    }

    [void][Eval.Power]::SetThreadExecutionState([uint32]2147483648) # normal sleep settings again
}
