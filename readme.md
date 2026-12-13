<div align="center">

   ![Logo](FitOSC%20Banner.png)

</div>


<div align="center">

[Key Features](#key-features) •
[Pre-Requisites](#pre-requisites) •
[Install](#install) •
[Documentation](#documentation) •
[Contact & Support](#contact--support) •
[About Me](#about-me) •
[Other Projects](#other-projects) •
[Mentions](#mentions) •
[License](#license)

</div>

<br>
<br>

## Key Features

- 📶 **Treadmill Support** - Connects to Bluetooth treadmills over FTMS, with dedicated drivers for KingSmith WalkingPad, ES Linker, UREVO, and Sperax.
- 📡 **Bluetooth Your Way** - Connect through the PC's Bluetooth adapter or an ESPHome Bluetooth proxy on your network.
- 🎮 **Walk In-Game** - Your treadmill moves you in-game in real time, through VRChat OSC or the bundled SteamVR driver.
- 🕹️ **Controller Bindings** - Default SteamVR bindings for walking and treadmill control on Steam Frame, Valve Index, Quest, Vive, Pico, WMR, and PS VR2 controllers.
- 🔍 **OSC Query Support** - Automatically discovers and connects to VRChat via OSC Query with no manual setup required.
- ❤️ **Integration Support** - Integrates with Pulsoid for real-time heart rate data during workouts.
- 🔄 **Automatic Updates** - Installs once and keeps itself up to date.

## Pre-Requisites

- A Bluetooth treadmill with [FTMS](https://www.bluetooth.com/specifications/specs/fitness-machine-service-1-0/) support or one of the brands listed above.
- [VRChat](https://vrchat.com/home/download) with OSC enabled, or SteamVR for the SteamVR walking mode.
- Windows 10 (v1903) or later operating system.
- Either a compatible BLE adapter on the PC ([recommended adapter](https://www.amazon.com/TP-Link-Bluetooth-Receiver-Controller-UB500/dp/B09DMP6T22)) or an ESPHome Bluetooth proxy on the same local network.

## Install

Download `FitOSC-win-Setup.exe` from the [latest release](https://github.com/Duinrahaic/FitOSC/releases/latest) and run it. FitOSC keeps itself up to date from then on; the options are in Settings → General → Updates.

The installer isn't code-signed, so Windows may show "Windows protected your PC". Choose **More info → Run anyway**.

## Building the desktop app

Both builds use the same Blazor components, PhotinoX window and Three.js scene. Windows uses WebView2 and Linux uses WebKitGTK. The treadmill scene requires WebGL. From the repository root, publish the whole app with the .NET 8 SDK or later.

```sh
dotnet publish FitOSC/FitOSC.csproj -c Release -r win-x64 --self-contained
dotnet publish FitOSC/FitOSC.csproj -c Release -r linux-x64 --self-contained
```

Keep the executable together with the rest of its publish directory. The [Windows adapter](FitOSC/PhotinoX/README.md) requests WebView2's low-memory mode. Building the Windows SteamVR joystick driver requires Visual Studio C++ tools.

The experimental Linux x64 build requires a graphical session, GTK 3, WebKitGTK 4.1 and libnotify. On Ubuntu 24.04 install `libwebkit2gtk-4.1-0` and `libnotify4`. Use an ESPHome Bluetooth proxy for treadmill connections and OSC for locomotion. Local Bluetooth, MIDI output, the SteamVR joystick driver and the installer with automatic updates currently require Windows.

## Documentation

Full documentation is available at [www.duinrahaic.app/fitosc](https://www.duinrahaic.app/fitosc).

## Contact & Support

For additional support, please consider joining my Discord server [here](https://discord.gg/aZQfy6H9fA).

[![Ko-fi](https://img.shields.io/badge/Ko--fi-F16061?style=flat-square&logo=ko-fi&logoColor=white)](https://ko-fi.com/Duinrahaic)
[![X](https://img.shields.io/badge/X-000000?style=flat-square&logo=x&logoColor=white)](https://x.com/Duinrahaic)
[![Bluesky](https://img.shields.io/badge/Bluesky-00A0DC?style=flat-square&logo=bluesky&logoColor=white)](https://bsky.app/profile/duinrahaic.app)
[![GitHub](https://img.shields.io/badge/GitHub-181717?style=flat-square&logo=github&logoColor=white)](https://github.com/Duinrahaic)

## About Me

I'm a self-taught developer and community organizer working primarily around VRChat. My friends, communities, and supporters drive me to work harder and to never stop making.

## Other Projects

- [VRCDollyManager](https://github.com/Duinrahaic/VRCDollyManager) - A Dolly Manager for VRChat.
- [VRCPictureToClipboard](https://github.com/Duinrahaic/VRCPictureToClipboard) - A tool to copy the latest picture from VRChat to your clipboard.

## Mentions

FitOSC is built on the shoulders of these open-source libraries:

- [Blazor](https://dotnet.microsoft.com/apps/aspnet/web-apps/blazor) and [PhotinoX](https://github.com/ivanvoyager/PhotinoX.Blazor) - Shared desktop interface.
- [LucHeart.CoreOSC](https://github.com/LucHeart/CoreOSC-UTF8-ASYNC) - OSC protocol implementation for .NET.
- [OscQueryLibrary](https://github.com/Natsumi-sama/OscQueryLibrary) - OSCQuery auto-negotiation library for VRChat.
- [NAudio](https://github.com/naudio/NAudio) - Audio and MIDI library for .NET.
- [Noise.NET](https://github.com/Metalnem/noise) - Noise Protocol implementation for encrypted ESPHome connections.
- [libsodium](https://github.com/jedisct1/libsodium) - Cryptography library.
- [Protocol Buffers](https://github.com/protocolbuffers/protobuf) - Message serialization for the ESPHome native API.
- [Velopack](https://github.com/velopack/velopack) - Installer and automatic updates.
- [Three.js](https://github.com/mrdoob/three.js) - JavaScript 3D library.
- [Font Awesome](https://github.com/FortAwesome/Font-Awesome) - Icon toolkit.
- [Serilog](https://github.com/serilog/serilog) - Structured logging for .NET.
- [OpenVR SDK](https://github.com/ValveSoftware/openvr) - Valve's VR hardware access SDK.

## License

FitOSC is licensed under the MIT License. Modify and distribute as needed.

---
