#requires -Version 7
<#
Quickstart smoke test: init --quickstart to a dir: target, patch an empty install with --trusted-key, verify.
Usage: quickstart-smoke.ps1 [-Cli <path-to-chunkferry>]   (or $env:CHUNKFERRY_CLI; default: dotnet run --project ChunkFerry.CLI --)
The published binary is chunkferry(.exe): dotnet publish ChunkFerry.CLI -c Release -> ChunkFerry.CLI/bin/Release/net11.0/<rid>/publish/.
Requires PowerShell 7+ (pwsh) on Windows, Linux or macOS. Exits non-zero on any failure. Generated keys live only in a temp dir that is removed on exit.
#>
param([string]$Cli = $env:CHUNKFERRY_CLI)
$ErrorActionPreference = 'Stop'

$repo = Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')
if ($Cli) { $cmd = @($Cli) } else { $cmd = @('dotnet', 'run', '--project', (Join-Path $repo 'ChunkFerry.CLI'), '--') }

$tmp = Join-Path ([IO.Path]::GetTempPath()) ('chunkferry-smoke-' + [guid]::NewGuid().ToString('N'))
try {
    $srcDir = Join-Path $tmp 'source'
    New-Item -ItemType Directory -Path (Join-Path $srcDir 'data') | Out-Null
    $rng = [Security.Cryptography.RandomNumberGenerator]
    foreach ($f in @(@((Join-Path $srcDir 'a.bin'), 200000), @((Join-Path (Join-Path $srcDir 'data') 'b.bin'), 80000))) {
        $bytes = [byte[]]::new($f[1]); $rng::Fill($bytes)
        [IO.File]::WriteAllBytes($f[0], $bytes)
    }
    Set-Content -Path (Join-Path $srcDir 'readme.txt') -Value 'hello'

    # Runs the CLI with --json; stdout must be one JSON document with ok=true. Returns the parsed document.
    function Step([string]$Name, [string[]]$CliArgs) {
        $all = @($cmd[1..($cmd.Length)] | Where-Object { $_ }) + $CliArgs + '--json'
        $out = (& $cmd[0] @all | Out-String)
        $code = $LASTEXITCODE
        $doc = $null
        try { $doc = $out | ConvertFrom-Json } catch { }
        if ($code -ne 0 -or -not $doc -or -not $doc.ok) { throw "FAIL: $Name (exit $code)`n$out" }
        Write-Host "ok: $Name"
        return $doc
    }

    $src = Join-Path $tmp 'source'; $cdn = Join-Path $tmp 'cdn'; $install = Join-Path $tmp 'install'
    $init = Step 'quickstart' @('init', (Join-Path $tmp 'workspace'), '--quickstart', '--source', $src, '--target', "dir:$cdn")
    $channelUrl = $init.data.channelUrl
    $pub = $init.data.keyPath + '.pub.pem'
    if (-not $channelUrl -or -not (Test-Path $pub)) { throw 'FAIL: no channelUrl or public key in quickstart result' }

    $player = @('--url', $channelUrl, '--install', $install, '--trusted-key', $pub, '--channel-id', 'prod')
    Step 'patch' (@('patch') + $player) | Out-Null
    Step 'verify' (@('verify') + $player) | Out-Null

    $n = (Get-ChildItem $install -Recurse -File | Where-Object { ([IO.Path]::GetRelativePath($install, $_.FullName) -split '[\\/]')[0] -ne '.chunkferry' }).Count
    if ($n -ne 3) { throw "FAIL: install holds $n files, expected 3" }
    Write-Host 'quickstart smoke passed'
}
catch { Write-Error $_; exit 1 }
finally { if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue } }
