param([string]$InnoCompiler, [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'DC07Pro.Wpf.csproj'
$publish = Join-Path $PSScriptRoot 'publish'
$iss = Join-Path $PSScriptRoot 'installer\DAC-Control-Center.iss'

Write-Host 'Publishing DAC Control Center (self-contained Windows x64)...' -ForegroundColor Cyan
dotnet publish $project -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None `
  -p:DebugSymbols=false `
  -o $publish
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$compilerCandidates = @(
  $InnoCompiler,
  "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
  "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
)
$iscc = $compilerCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $iscc) {
  Write-Host 'Publish succeeded. Inno Setup 6 was not found.' -ForegroundColor Yellow
  Write-Host 'Install Inno Setup 6, then run this script again to create the Setup.exe.'
  exit 0
}

Write-Host 'Compiling installer...' -ForegroundColor Cyan
$compilerArgs = @($iss)
if ($OutputDirectory) { $compilerArgs = @("/O$OutputDirectory") + $compilerArgs }
& $iscc @compilerArgs
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }
