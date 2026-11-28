# Compila o ScreenCast (Release) e abre-o.
# Uso: duplo clique em "Executar.cmd" (ou: powershell -File Executar.ps1 [filme.mkv])

$ErrorActionPreference = 'Stop'
$root = if (Test-Path (Join-Path $PSScriptRoot 'ScreenCast.csproj')) { $PSScriptRoot } else { 'C:\Users\bluem\WORK\scan' }
$exe  = Join-Path $root 'bin\Release\net8.0-windows\ScreenCast.exe'

function Fail($msg) {
    Write-Host ""
    Write-Host $msg -ForegroundColor Red
    Read-Host "Carrega em Enter para fechar"
    exit 1
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Fail "Não encontrei o .NET SDK (dotnet). Instala o .NET 8 SDK."
}
if (-not (Test-Path (Join-Path $root 'tools\ffmpeg.exe'))) {
    Write-Host "Aviso: falta tools\ffmpeg.exe — o modo direto para a TV não funciona (o modo browser sim)." -ForegroundColor Yellow
}

# O executável fica bloqueado enquanto a app está aberta: fecha-a antes de compilar.
$running = Get-Process ScreenCast -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "A fechar o ScreenCast que está aberto..." -ForegroundColor DarkGray
    $running | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    $running | Wait-Process -Timeout 6 -ErrorAction SilentlyContinue
    Get-Process ScreenCast -ErrorAction SilentlyContinue | Stop-Process -Force
}

Write-Host "A compilar o ScreenCast..." -ForegroundColor Cyan
Push-Location $root
try {
    dotnet build -c Release --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { Fail "A compilação falhou (ver erros acima)." }
}
finally { Pop-Location }

if (-not (Test-Path $exe)) { Fail "Não encontrei $exe" }

Write-Host "A abrir o ScreenCast..." -ForegroundColor Green
if ($args.Count -gt 0) { Start-Process $exe -ArgumentList ('"{0}"' -f $args[0]) }
else { Start-Process $exe }
