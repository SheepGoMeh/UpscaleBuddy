<img src="images/icon.png" align="right" width="96">

# UpscaleBuddy

A Dalamud plugin for Final Fantasy XIV. It replaces the upscaler on the game's DLSS path with other temporal upscalers.

## Features

- **FSR 3.1**, built into the plugin. It works on all GPUs.
- **FSR 4**, through AMD's FSR DLL on D3D12. It needs a GPU and driver that support it.
- **XeSS**, through Intel's XeSS DLL on D3D12.
- Quality presets and Native AA.
- **Frame generation** with AMD FSR or NVIDIA DLSS (experimental). The game UI and nameplates stay out of the generated frames.
- A low-latency frame limiter. It replaces the game's 60/30 fps limit.

## Usage

Type `/upscalebuddy` in game to open the settings.

For native DLSS, select NVIDIA DLSS in the game's graphics settings and in UpscaleBuddy. Choose Native AA (DLAA) for full resolution or a DLSS quality preset for a fixed render size. Choose Game settings to use the game's DLSS quality and dynamic scaling.

For FSR or XeSS through UpscaleBuddy, select AMD FSR in the game's graphics settings.

On NVIDIA, turn off frame generation to switch **Frame generator**. FSR is the default. DLSS starts at 2x and presents on the game thread. If NGX can't start, the plugin switches to FSR and shows the reason. Turn frame generation off and back on to retry.

On supported GPUs, enable **Dynamic multi-frame generation** to increase the multiplier after two seconds under load. It drops back after five seconds of lighter work. The multiplier is limited by the GPU, **Maximum multiplier** and **Minimum rendered FPS**. With a target of 120 fps and the default minimum of 30, the limit is 4x. The minimum prevents choosing a higher multiplier that would cap game updates below 30 fps. A busy scene can still run slower.

## Building with DLSS frame generation

After building the shaders, copy `lib/Windows_x86_64/rel/nvngx_dlssg.dll` and `LICENSE.txt` from [DLSS SDK 310.9.16](https://github.com/NVIDIA/DLSS/tree/v310.9.16) into `Shaders/Compiled`. Rename the license to `LICENSE-NVIDIA.txt` before building. The experimental Windows x64 backend uses the installed NVIDIA driver for NGX. No C++ build step is needed.

## License

MIT. See [LICENSE](LICENSE). FidelityFX and XeSS have their own licenses in `Shaders/`. The NVIDIA components are covered by the [NVIDIA SDK license](https://github.com/NVIDIA/DLSS/blob/v310.9.16/LICENSE.txt) included with the build.
