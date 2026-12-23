# DisplayKit Bad Apple for SCP:SL 15.0

A LabAPI 2.0 plugin for synchronized black-and-white video with mono audio.
One screening uses a single DisplayKit canvas, a shared clock and a fixed audience.
The server selects a video track by audience size. Each connection still receives
its own network traffic. Playback targets 16:9 screens and can contain rapid flashes.

## Build

Use Python 3 with NumPy and OpenCV, FFmpeg with libopus, the .NET Framework 4.8
targeting pack and a recent .NET SDK. Set `SCP_SL_MANAGED` to your 15.0 server's Managed
directory. Supply a 4:3 video with audio that you have permission to use.

```powershell
python bake.py path/to/badapple.mp4
dotnet build -c Release -p:DeployToLocalServer=false
```

Install the resulting `bin/Release/net48/DisplayKitBadApple.dll` as a LabAPI plugin.
The DLL embeds your media. Only the player and build tools are licensed under MIT.
No video, audio, game assemblies or compiled plugin are distributed here.

## Remote Admin

Requires Broadcasting permission. Warn viewers about flashes before playback.
Use `badapple play all` for living players, `badapple play all+spectators` for
everyone currently connected, or `badapple play 2,5` for specific player IDs.
Late arrivals and reconnects are excluded. `badapple stop 2` detaches one viewer.
`badapple stop` ends the screening. Run `badapple` for the complete syntax.

## Offline checks

Use .NET 10 and PowerShell 7.4 or newer for the
binary pipe. The probe reads the embedded movie, checks timing under simulated
jitter and renders the requested frame range without starting the game. It
does not emulate Unity clipping precision, network delivery or audio.

```powershell
dotnet build offline/Probe.csproj -c Release
# Check the paint order on every scanline of the embedded movie.
dotnet offline/bin/Release/net10.0/Probe.dll bin/Release/net48/DisplayKitBadApple.dll
# Measure native serialization and test simulated observer ACKs and disconnects.
pwsh -NoProfile -File offline/Observers.ps1
dotnet offline/bin/Release/net10.0/Probe.dll bin/Release/net48/DisplayKitBadApple.dll 210 270 |
  ffmpeg -f rawvideo -pixel_format gray -video_size 1440x1080 -framerate 30 -i - -pix_fmt yuv420p preview.mp4
```

Reference input: [Felixoofed/badapple-frames](https://github.com/Felixoofed/badapple-frames/blob/main/badapple.mp4),
SHA-256 `dc4faefff54e668394f91a383a4259777ab86d751b4a1277b869b55731de1913`.
