# Скачивает бинарники и списки, которые не лежат в git:
#   winws.exe, cygwin1.dll, WinDivert.dll, WinDivert64.sys, стратегии, lists, fakes
#
# Запуск (из корня репозитория):
#   pwsh -File tools/fetch-deps.ps1
#
# Источники:
#   zapret (bol-van)          — release zip, ветка binaries/windows-x86_64
#   zapret-discord-youtube    — стратегии, lists, bin

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$tmp = Join-Path $env:TEMP ('zapret-deps-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

function Download($url, $file) {
    Write-Host "  скачиваю $url"
    Invoke-WebRequest -Uri $url -OutFile $file -UseBasicParsing -Headers @{ 'User-Agent' = 'zapret-gui' }
}

try {
    # 1) zapret release -> winws.exe, cygwin1.dll, WinDivert
    Write-Host '== zapret (bol-van) =='
    $rel = Invoke-RestMethod -Uri 'https://api.github.com/repos/bol-van/zapret/releases/latest' -Headers @{ 'User-Agent' = 'zapret-gui' }
    $asset = $rel.assets | Where-Object { $_.name -like '*.zip' } | Select-Object -First 1
    if (-not $asset) { throw 'не найден zip в последнем релизе zapret' }
    $zip = Join-Path $tmp 'zapret.zip'
    Download $asset.browser_download_url $zip
    Expand-Archive -Path $zip -DestinationPath $tmp -Force
    $bin = Get-ChildItem $tmp -Recurse -Directory | Where-Object { $_.Name -eq 'windows-x86_64' } | Select-Object -First 1
    if (-not $bin) { throw 'в архиве zapret нет binaries/windows-x86_64' }
    foreach ($f in @('winws.exe', 'WinDivert.dll', 'WinDivert64.sys', 'cygwin1.dll')) {
        Copy-Item (Join-Path $bin.FullName $f) $root -Force
        Write-Host "  -> $f"
    }

    # 2) стратегии, списки, фейки из zapret-discord-youtube
    Write-Host '== zapret-discord-youtube (Flowseal) =='
    $raw = 'https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/'
    $tree = Invoke-RestMethod -Uri 'https://api.github.com/repos/Flowseal/zapret-discord-youtube/git/trees/main?recursive=1' -Headers @{ 'User-Agent' = 'zapret-gui' }
    foreach ($item in $tree.tree) {
        $p = $item.path
        if ($item.type -ne 'blob') { continue }
        $isBat = $p -like '*.bat' -and $p -notmatch '/'
        $isList = $p -like 'lists/*.txt'
        $isBin = $p -like 'bin/*.bin'
        if (-not ($isBat -or $isList -or $isBin)) { continue }

        if ($isBat) { $dest = Join-Path $root ('strategies\' + (Split-Path -Leaf $p)) }
        elseif ($isList) { $dest = Join-Path $root ('lists\' + (Split-Path -Leaf $p)) }
        else { $dest = Join-Path $root ('fakes\' + (Split-Path -Leaf $p)) }

        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
        try {
            Download ($raw + ($p -replace ' ', '%20')) $dest
        } catch {
            Write-Warning "не скачалось: $p"
        }
    }

    # 3) пути в .bat: bin -> ..\fakes, lists -> ..\lists, winws -> ..\winws.exe
    Write-Host '== правка путей в стратегиях =='
    Get-ChildItem (Join-Path $root 'strategies') -Filter *.bat | ForEach-Object {
        $text = Get-Content $_.FullName -Raw -Encoding UTF8
        $text = $text -replace 'call service\.bat[^\r\n]*', ''
        $text = $text -replace '%~dp0bin\\', '%~dp0..\fakes\'
        $text = $text -replace '%~dp0lists\\', '%~dp0..\lists\'
        $text = $text -replace '"%BIN%winws\.exe"', '"%~dp0..\winws.exe"'
        $text = $text -replace 'start "[^"]*"\s*/min\s+', ''
        Set-Content -Path $_.FullName -Value $text -Encoding UTF8
    }
    Remove-Item (Join-Path $root 'strategies\service.bat') -Force -ErrorAction SilentlyContinue

    Write-Host ''
    Write-Host 'Готово. Теперь можно собирать: dotnet build -c Release'
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}