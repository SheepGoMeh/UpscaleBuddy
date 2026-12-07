<img src="images/icon.png" align="right" width="96">

# UpscaleBuddy

A Dalamud plugin for Final Fantasy XIV. It replaces the upscaler on the game's DLSS path with other temporal upscalers.

## Features

- **FSR 3.1**, built into the plugin. It works on all GPUs.
- **FSR 4**, through AMD's FSR DLL on D3D12. It needs a GPU and driver that support it.
- **XeSS**, through Intel's XeSS DLL on D3D12.
- Quality presets and Native AA.
- **Frame generation** with AMD FSR frame generation. The game UI and nameplates do not go into the generated frames.
- A low-latency frame limiter. It replaces the game's 60/30 fps limit.

## Usage

Type `/upscalebuddy` in game to open the settings.

For native DLSS, select NVIDIA DLSS in the game's graphics settings and in UpscaleBuddy. Choose Native AA (DLAA) for full resolution or a DLSS quality preset for a fixed render size. Choose Game settings to use the game's DLSS quality and dynamic scaling.

For FSR or XeSS through UpscaleBuddy, select AMD FSR in the game's graphics settings.

## License

MIT. See [LICENSE](LICENSE). FidelityFX and XeSS have their own licenses in `Shaders/`.
