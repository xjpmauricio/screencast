# ScreenCast

Transmite o ecrã do PC para a TV (WPF / .NET 8), com dois modos:

- **Direto para a TV (DLNA):** procura as TVs na rede (SSDP) e envia o ecrã + som em H.264/AAC (MPEG-TS, NVENC/QSV/AMF/x264)
  através de um servidor HTTP local; testado numa Samsung 7 Series (arranque ~1,6 s, atraso ~4,5 s).
- **Browser da TV:** abre o endereço mostrado no browser da TV e vê o ecrã em MJPEG.

## Compilar

Copiar `ffmpeg.exe` (não está no git) para `tools\` e depois:

```
dotnet build -c Release
```

Log de diagnóstico: `%LOCALAPPDATA%\ScreenCast\log.txt`.
