# Reconocedor de voz (VOZ39B): installs the speech recognizer the voice reads (src/baxy_mind/voice.py, BAXY_RENEW_STT_DIR):
# the sherpa-onnx bundle sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8 (NVIDIA Parakeet TDT 0.6B v3, CC-BY-4.0) that
# assets.manifest.json names for stt_parakeet, from the k2-fsa/sherpa-onnx `asr-models` release on GitHub, checked by its
# SHA-256 BEFORE anything is extracted. Idempotent: a folder already there with the receipt of this hash is kept.
# Nothing is written outside -Destination (the download and the staging folder live in it and are removed).
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\voice\instalar_reconocedor.ps1 -Destination DIR
# DIR is the folder that holds the bundle folder (the manifest's `${BAXY_ASSETS_ROOT}\stt`): the recognizer ends in
# DIR\sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8. The script prints that path; BAXY_RENEW_STT_DIR must point at it.
# It is not the production recognizer (Parakeet Ultra, which only ships inside the package): it is the one the manifest names.
# Extraction (INST1): System32\tar.exe has no bzip2 inside, it runs the `bzip2 -d` it finds on PATH (the one of Git for
# Windows, for instance) and that pipe stalls for good on this 490 MB archive. So the archive is read with Python's own
# bz2 (scripts\voice\extraer_tar_bz2.py, nothing taken from PATH, every member checked before it is written). Python is
# -Python, then $env:BAXY_PYTHON, then python/py on PATH; with none, System32\tar.exe is the fallback. Either way the
# extractor is watched: no new bytes in -StallSeconds (or -MaxMinutes in all) stops it by PID and says `stt_extract_stalled`.
# The script prints `stt_extractor: python|tar.exe` before extracting. With tar.exe the members are not checked before they
# are written (Assert-StagingClean looks afterwards); the pinned SHA-256 is what covers that.
param(
    [Parameter(Mandatory = $true)]
    [string]$Destination,
    [string]$Python = '',
    [ValidateSet('Auto', 'Python', 'Tar')]
    [string]$Extractor = 'Auto',
    [ValidateRange(5, 3600)]
    [int]$StallSeconds = 180,
    [ValidateRange(1, 240)]
    [int]$MaxMinutes = 30
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ProgressPreference = 'SilentlyContinue'

$bundle = 'sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8'
$sha256 = '1495e91b59d7fc53ddca91f3431758ec99f8fa253fdb0e1e851be0f72b14b0f9'
$url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2'
$requiredFiles = @('encoder.int8.onnx', 'decoder.int8.onnx', 'joiner.int8.onnx', 'tokens.txt')
$receiptName = 'bundle.sha256'

$Destination = [IO.Path]::GetFullPath($Destination)
$target = Join-Path $Destination $bundle

function Test-BundleReady([string]$Folder) {
    foreach ($file in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $Folder $file) -PathType Leaf)) { return $false }
    }
    $stored = Join-Path $Folder $receiptName
    return (Test-Path -LiteralPath $stored -PathType Leaf) -and
        ((Get-Content -LiteralPath $stored -Raw).Trim() -eq $sha256)
}

function Find-Python {
    $explicit = @(@($Python, $env:BAXY_PYTHON) | Where-Object { $_ })
    $candidates = $explicit
    if (-not $candidates) {
        foreach ($name in 'python.exe', 'py.exe') {
            # The Microsoft Store alias in WindowsApps is not a Python: running it opens the Store; the next one on PATH may be.
            $found = Get-Command $name -All -CommandType Application -ErrorAction SilentlyContinue |
                Where-Object { $_.Source -notmatch '\\WindowsApps\\' } | Select-Object -First 1
            if ($found) { $candidates += $found.Source }
        }
    }
    foreach ($candidate in $candidates) {
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            if ($explicit) { Write-Warning "stt_python_unusable: $candidate does not exist." }
            continue
        }
        $extra = if ((Split-Path -Leaf $candidate) -match '^py(\.exe)?$') { @('-3') } else { @() }
        # A launcher without a Python behind it (py.exe) or an old one writes to stderr: that is "not this one", not a failure.
        try {
            & $candidate @extra -I -c 'import bz2, tarfile, sys; sys.exit(0 if sys.version_info >= (3, 8) else 1)' 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) { return , (@($candidate) + $extra) }
        } catch { $null = $_ }
        if ($explicit) { Write-Warning "stt_python_unusable: $candidate is not a Python 3.8+ with bz2 and tarfile." }
    }
    return $null
}

function Get-TreeBytes([string]$Folder) {
    $sum = 0L
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Recurse -File -Force -ErrorAction SilentlyContinue) { $sum += $file.Length }
    return $sum
}

# Stops a process and its children by PID (taskkill /T /F) and says whether it is gone. It never throws: with
# $ErrorActionPreference = 'Stop' in Windows PowerShell 5.1, taskkill writing "process not found" to stderr would raise
# and, from a `finally`, replace the real reason (stt_extract_stalled / stt_extract_failed).
function Stop-ProcessTree([int]$ProcessId) {
    try { $proc = [Diagnostics.Process]::GetProcessById($ProcessId) } catch { return $true }   # already gone
    try {
        try { & "$env:SystemRoot\System32\taskkill.exe" /T /F /PID $ProcessId 2>&1 | Out-Null } catch { $null = $_ }
        if (-not $proc.WaitForExit(10000)) {
            try { $proc.Kill() } catch { $null = $_ }
            $null = $proc.WaitForExit(5000)
        }
        return [bool]$proc.HasExited
    } catch {
        return $false
    } finally {
        $proc.Dispose()
    }
}

# Runs one extractor and watches it: when it stops writing for $StallSeconds (or runs past $MaxMinutes) it and its
# children are stopped by PID (only the ones started here) and the install fails saying so.
function Invoke-Extractor([string]$Label, [string]$Exe, [string[]]$Arguments, [string]$Folder, [string]$LogBase) {
    $quoted = ($Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    $process = Start-Process -FilePath $Exe -ArgumentList $quoted -NoNewWindow -PassThru `
        -RedirectStandardOutput "$LogBase.out" -RedirectStandardError "$LogBase.err"
    $null = $process.Handle   # keeps the handle so ExitCode is readable after the process ends
    $started = Get-Date
    $last = ''
    $lastMove = Get-Date
    try {
        while (-not $process.WaitForExit(2000)) {
            $now = Get-Date
            $size = Get-TreeBytes $Folder
            # Progress = bytes written, or CPU used by the extractor (a file being written shows 0 bytes until it closes).
            $mark = "$size|$([long]$process.TotalProcessorTime.TotalMilliseconds)"
            if ($mark -ne $last) { $last = $mark; $lastMove = $now }
            $idle = [int]($now - $lastMove).TotalSeconds
            $total = ($now - $started).TotalMinutes
            if ($idle -ge $StallSeconds -or $total -ge $MaxMinutes) {
                throw ("stt_extract_stalled: $Label stopped after ${idle}s without writing or computing (${size} bytes extracted, " +
                    "$([int]$total) min in all). Nothing was installed. If it repeats, install Python 3 and run again with -Python <python.exe>.")
            }
        }
    } finally {
        # Whatever ended the wait (a stall, Ctrl+C), the extractor and its children started here do not outlive the script.
        if (-not $process.HasExited -and -not (Stop-ProcessTree $process.Id)) {
            Write-Warning "stt_extractor_not_stopped: $Label (PID $($process.Id)) is still running; stop it by hand."
        }
    }
    if ($process.ExitCode -ne 0) {
        $detail = if (Test-Path -LiteralPath "$LogBase.err") { "$(Get-Content -LiteralPath "$LogBase.err" -Raw -ErrorAction SilentlyContinue)" } else { '' }
        $hint = if ($Label -eq 'tar.exe') { ' It needs a bzip2 on PATH or built in: install Python 3 and run again with -Python <python.exe>.' } else { '' }
        throw "stt_extract_failed: $Label exit code $($process.ExitCode). $($detail.Trim())$hint"
    }
}

# Nothing an archive extracted may be a link, and everything must be inside the staging folder.
function Assert-StagingClean([string]$Folder) {
    $root = [IO.Path]::GetFullPath($Folder).TrimEnd('\') + '\'
    foreach ($item in Get-ChildItem -LiteralPath $Folder -Recurse -Force) {
        $full = [IO.Path]::GetFullPath($item.FullName)
        if (-not $full.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -or
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "stt_unsafe_member: $($item.FullName) is a link or lies outside the staging folder; nothing was installed."
        }
    }
}

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
if (Test-BundleReady $target) {
    Write-Output "stt_ready: $target"
    return
}
if (Test-Path -LiteralPath $target) {
    # A folder this script did not leave (no receipt of this hash) is never deleted: it may be a copy put there by hand.
    throw "stt_folder_exists: $target is there without the receipt of this bundle; move it or remove it yourself and run again."
}

$work = Join-Path $Destination ".instalar-reconocedor-$PID"
$archive = Join-Path $work "$bundle.tar.bz2"
$staging = Join-Path $work 'extraido'
New-Item -ItemType Directory -Force -Path $staging | Out-Null
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing

    $got = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
    if ($got -ne $sha256) {
        throw "stt_hash_mismatch: $got (expected $sha256); nothing was extracted."
    }

    $pyCommand = if ($Extractor -eq 'Tar') { $null } else { Find-Python }
    if ($Extractor -eq 'Python' -and -not $pyCommand) { throw 'stt_no_python: -Extractor Python but no usable Python 3 was found (-Python, BAXY_PYTHON or PATH).' }
    if ($pyCommand) {
        $extractScript = Join-Path $PSScriptRoot 'extraer_tar_bz2.py'
        $lead = @($pyCommand | Select-Object -Skip 1)
        Write-Output "stt_extractor: python ($($pyCommand[0]))"
        Invoke-Extractor 'python' $pyCommand[0] ($lead + @('-I', $extractScript, $archive, $staging)) $staging (Join-Path $work 'extract')
    } else {
        # No Python: bsdtar by absolute path. It still needs a `bzip2` on PATH, so it is watched like the other.
        $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
        if (-not (Test-Path -LiteralPath $tar -PathType Leaf)) { $tar = 'tar.exe' }
        Write-Output "stt_extractor: tar.exe ($tar)"
        Invoke-Extractor 'tar.exe' $tar @('-xjf', $archive, '-C', $staging) $staging (Join-Path $work 'extract')
    }
    Assert-StagingClean $staging

    $extracted = Join-Path $staging $bundle
    foreach ($file in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $extracted $file) -PathType Leaf)) {
            throw "stt_incomplete: $file is missing after extracting $bundle"
        }
    }
    @"
${bundle}: NVIDIA Parakeet TDT 0.6B v3 (int8), converted for sherpa-onnx by k2-fsa.
https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3 - https://github.com/k2-fsa/sherpa-onnx
License: CC-BY-4.0 (https://creativecommons.org/licenses/by/4.0/). Attribution: NVIDIA.
"@ | Set-Content -Encoding utf8 (Join-Path $extracted 'NOTICE.txt')
    Set-Content -Encoding ascii -LiteralPath (Join-Path $extracted $receiptName) -Value $sha256

    # Another install may have finished first: Move-Item onto an existing folder would put this one inside it.
    if (Test-Path -LiteralPath $target) {
        if (Test-BundleReady $target) { Write-Output "stt_ready: $target"; return }
        throw "stt_folder_exists: $target appeared while this install was running; nothing was moved."
    }
    Move-Item -LiteralPath $extracted -Destination $target
} finally {
    # A cleanup that cannot finish (a file still held for a moment) must not hide the error that got us here.
    for ($try = 0; $try -lt 5 -and (Test-Path -LiteralPath $work); $try++) {
        try { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop } catch { Start-Sleep -Seconds 2 }
    }
    if (Test-Path -LiteralPath $work) { Write-Warning "stt_work_folder_left: $work could not be removed; delete it by hand." }
}

if (-not (Test-BundleReady $target)) { throw "stt_incomplete: $target is not ready after installing" }
Write-Output "stt_installed: $target"
