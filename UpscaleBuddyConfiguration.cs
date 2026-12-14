using Dalamud.Configuration;

namespace UpscaleBuddy;

public enum UpscaleMode
{
	Off,
	NativeAa,
	Quality,
	Balanced,
	Performance,
	UltraPerformance,
	Supersample15,
	Supersample20,
	Supersample125,
	Supersample175,
	GameSettings,
}

public enum Upscaler
{
	BuiltInFsr3,
	AmdFsr,
	IntelXess,

	// The game's own NVIDIA DLSS (and DLAA), on GPUs the game reports as DLSS capable
	NvidiaDlss,
}

public enum FrameGenerator
{
	Fsr,
	Dlss,
}

public enum FrameGenerationQueue
{
	// Use the game thread on NVIDIA.
	Auto,

	// The game's queue waits for each generation.
	Synchronous,

	// Uses the D3D12 compute queue when AsyncBlocker returns null.
	Compute,

	// Synchronous generation, both presents on the game thread.
	GameThread,
}

// NVSDK_NGX_DLSS_Hint_Render_Preset values. Default is NVIDIA's choice for each quality mode.
public enum DlssPreset : uint
{
	Default = 0,
	J = 10,
	K = 11,
	L = 12,
	M = 13,
}

public class UpscaleBuddyConfiguration: IPluginConfiguration
{
	public int Version { get; set; }

	public UpscaleMode Mode = UpscaleMode.Quality;
	public UpscaleMode? NativeDlssMode;
	internal UpscaleMode EffectiveNativeDlssMode => this.NativeDlssMode ?? (this.Mode is UpscaleMode.Off or UpscaleMode.NativeAa
		? this.Mode : UpscaleMode.GameSettings);
	public bool Sharpening = true;
	public float Sharpness = 0.5f;
	public bool ShowTimings;
	public Upscaler Upscaler = Upscaler.BuiltInFsr3;

	// Rain and VFX alpha times this value gives the reactive mask of the upscalers (Game/EffectMask). Rain's alpha is
	// faint, about 0.1. 0 = off
	public float EffectResponsiveness = 4.0f;

	// The D3D12 upscalers open SceneInput/SceneOutput/velocity directly and do not copy them. Only Debug builds show
	// this option. It stays hidden until a measurement shows whether shared targets cost the game's passes more than
	// the copies
	public bool ZeroCopy = true;

	// Replaces the game's 60/30 fps limiter with one that waits before input is read
	public bool LowLatencyLimiter;

	// A generated frame before each real one, rendered at half the target
	public bool FrameGeneration;
	public FrameGenerator FrameGenerator = FrameGenerator.Fsr;
	public bool DynamicDlss;
	public int MaxMultiplier = 6;
	public int MinRenderedFps = 30;

	// Frames shown per second with frame generation, 0 = the display's refresh rate
	public int FrameGenerationTarget;

	// Only Debug builds show this option
	public FrameGenerationQueue FrameGenerationQueue = FrameGenerationQueue.Auto;

	// Sync interval 1 for frame generation's Presents, else 0
	public bool FrameGenerationVsync = true;

	// The render preset of the game's own DLSS, for every quality mode and DLAA. A create-time value.
	public DlssPreset DlssPreset = DlssPreset.Default;

	// Applies ReShade's effects to the scene before the UI, not to the finished frame (Game/ReShadeEffects)
	public bool ReShadeBeforeUi;

	// When the clipboard changes, skips the game's read of the clipboard text. The game does not use that text. The
	// read can stall the game for 2 s when a tool writes to the clipboard (see ClipboardGuard)
	public bool SkipClipboardRead = true;

	public void Save() => Service.PluginInterface.SavePluginConfig(this);
}
