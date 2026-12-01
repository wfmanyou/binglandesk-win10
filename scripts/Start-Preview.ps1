[CmdletBinding()]
param(
    # Runs the build against the real profile, so full taskbar hide and the user's own
    # widgets are active. Without it the build uses the isolated interactive-QA profile,
    # where full hide is deliberately unavailable.
    [switch]$Live
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$previewRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'BingLan-Preview'
$previewDirectory = Join-Path $previewRoot ([guid]::NewGuid().ToString('N'))

Push-Location -LiteralPath $repository
try {
    dotnet publish .\src\BingLan.App\BingLan.App.csproj -c Release -o $previewDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "预览构建失败（退出码 $LASTEXITCODE）。"
    }
} finally {
    Pop-Location
}

$executable = Join-Path $previewDirectory 'BingLan.exe'
if ($Live) {
    # Ask any earlier isolated preview to exit so a single dock remains; production
    # "--replace" below covers the installed instance.
    $qaExit = $null
    if ([System.Threading.EventWaitHandle]::TryOpenExisting('Local\BingLan.Desktop.InteractiveQa.Exit', [ref]$qaExit)) {
        try { $qaExit.Set() } finally { $qaExit.Dispose() }
        for ($wait = 0; $wait -lt 50; $wait++) {
            $running = @(Get-Process -Name BingLan -ErrorAction SilentlyContinue | ForEach-Object Path)
            if (-not ($running | Where-Object { $_ -and $_.StartsWith($previewRoot + '\') })) { break }
            Start-Sleep -Milliseconds 200
        }
    }
    $preview = Start-Process -FilePath $executable -ArgumentList '--replace' -PassThru
} else {
    # The app also reads this marker when the staged executable is opened directly.
    New-Item -ItemType File -Path (Join-Path $previewDirectory 'BingLan.preview') | Out-Null
    $preview = Start-Process -FilePath $executable -ArgumentList '--interactive-qa', '--replace' -PassThru
}
$preview

# Each preview is a full build; remove earlier ones once the replaced instance has exited.
Start-Sleep -Seconds 5
$running = @(Get-Process -Name BingLan -ErrorAction SilentlyContinue | ForEach-Object Path)
Get-ChildItem -LiteralPath $previewRoot -Directory |
    Where-Object { $_.FullName -ne $previewDirectory -and $_.Name -match '^[0-9a-f]{32}$' } |
    Where-Object { $prefix = $_.FullName + '\'; -not ($running | Where-Object { $_ -and $_.StartsWith($prefix) }) } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
