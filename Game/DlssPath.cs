using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

using Dalamud.Game.Config;
using Dalamud.Hooking;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using UpscaleBuddy.D3D12;
using UpscaleBuddy.Ffx;
using UpscaleBuddy.FrameGeneration;
using UpscaleBuddy.Fsr3;
using UpscaleBuddy.Ngx;
using UpscaleBuddy.Xess;

using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;

namespace UpscaleBuddy.Game;

/// <summary>
/// Runs FSR through the game's DLSS path. It replaces the statically linked NGX calls.
/// Native DLSS keeps the game's NGX session.
/// </summary>
public unsafe class DlssPath: IDisposable
{
	private const string InitSignature = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 41 57";
	private const string CapabilitiesSignature = "E8 ?? ?? ?? ?? 25 ?? ?? ?? ?? 3D ?? ?? ?? ?? 0F 84";
	private const string CreateSignature = "E8 ?? ?? ?? ?? 4D 8B 46 ?? 33 D2";
	private const string EvaluateSignature = "48 83 EC ?? 48 8B C1 48 8B 0D ?? ?? ?? ?? 48 85 C9 75";
	private const string ReleaseSignature = "E8 ?? ?? ?? ?? 0F B6 83 ?? ?? ?? ?? 48 89 AB";
	private const string DestroyParametersSignature = "E8 ?? ?? ?? ?? 33 C9 E8 ?? ?? ?? ?? 80 A7";
	private const string ShutdownSignature = "E8 ?? ?? ?? ?? 80 A3 ?? ?? ?? ?? ?? 48 8B 8B";

	// FUN_1402db4f0 gives the render target size. The game allocates the render resolution targets (FUN_1402dc1a0)
	// and sizes them (FUN_1402dac20) from its result. The game clamps that result to the display height.
	private const string RenderSizeSignature = "E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? B9";

	// The PostEffectManager setup (FUN_1403528a0) runs only on DLSS capable GPUs. It does these steps:
	// - It calls MemAlloc(0x188) and the ctor.
	// - It stores the object at PostEffectManager+0x4220.
	// - It sets RenderTargetManager+0x730 to the render size callback.
	private const string MemAllocSignature = "E8 ?? ?? ?? ?? 48 8B D8 41 B8";
	private const string DlssObjectCtorSignature = "E8 ?? ?? ?? ?? EB ?? 49 8B C7 48 89 87 ?? ?? ?? ?? 48 8D 0D";
	private const string RenderSizeCallbackSignature = "48 89 5C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC ?? 48 8B 05 ?? ?? ?? ?? 49 8B F9"; // FUN_140352350
	private const int DlssObjectSize = 0x188;
	private const int DlssObjectOffset = 0x4220;
	private const int RenderSizeCallbackOffset = 0x730;
	private const int RenderHeightOffset = 0x704; // RenderTargetManager, maximum render height
	private const int DlssRenderHeightOffset = 0xE8; // DLSS object, height the render size callback returns
	private const int CachedOutputSizeOffset = 0x150; // -1 makes the game query the render size again
	private const int DeviceResizePendingOffset = 0x7A; // PostTick: release callbacks, swapchain resize, recreate callbacks
	private const int StateFlagsOffset = 0x181; // bit 0 NGX initialized, bit 1 feature created
	private const DlssFlags FlagNeedsCreate = (DlssFlags)0x10;
	private const int FeatureSuperSampling = 1; // NVSDK_NGX_Feature_SuperSampling
	private const int NgxQualityDlaa = 5;
	private const int ParametersOffset = 0x158;
	private const int FeatureOffset = 0x160;

	private const byte UpscaleTypeFsr = 1;
	private const byte UpscaleTypeDlss = 2;
	private const uint SettingAmdFsr = 0; // GraphicsRezoUpscaleType: 0 AMD FSR, 1 NVIDIA DLSS
	private const uint SettingNvidiaDlss = 1;
	private const uint NvidiaVendorId = 0x10DE;
	private const int NgxFeatureFlagDepthInverted = 0x8;
	private const int ResetFramesAfterStart = 3;
	private const int MaxRestarts = 3;
	private const double RestartWindowSeconds = 60;
	private const int MaxRejections = 10;
	private const int ReleaseFrames = 3;

	private delegate int InitDelegate(ulong applicationId, nint path, nint device, nint featureInfo, int version);
	private delegate int CapabilitiesDelegate(nint* parameters);
	private delegate int CreateDelegate(ID3D11DeviceContext* context, int feature, nint parameters, nint* handle);
	private delegate int EvaluateDelegate(ID3D11DeviceContext* context, nint handle, nint parameters, nint progress);
	private delegate int HandleDelegate(nint handle);
	private delegate int OptimalSettingsDelegate(nint parameters);
	private delegate void RenderSizeDelegate(nint renderTargetManager, uint* size, byte allocate);

	private enum State
	{
		Idle,
		Active,
		Releasing,
	}

	/// <summary>What a created upscaler was built for</summary>
	private readonly record struct UpscalerKey(nint Device, Upscaler Upscaler, uint RenderWidth, uint RenderHeight, uint OutputWidth,
		uint OutputHeight, bool InfiniteFar);

	private readonly UpscaleBuddyConfiguration configuration;
	private readonly EffectMask effectMask;
	private readonly ReShadeDepth reShadeDepth;
	private readonly NgxParameters parameters = new();
	private readonly Hook<InitDelegate>? initHook;
	private readonly Hook<CapabilitiesDelegate>? capabilitiesHook;
	private readonly Hook<CreateDelegate>? createHook;
	private readonly Hook<EvaluateDelegate>? evaluateHook;
	private readonly Hook<HandleDelegate>? releaseHook;
	private readonly Hook<HandleDelegate>? destroyParametersHook;
	private readonly Hook<HandleDelegate>? shutdownHook;
	private readonly Hook<RenderSizeDelegate>? renderSizeHook;
	private readonly Hook<Dlss.Delegates.UpdateSettings>? nativeSettingsHook;
	private readonly SharedTargets? sharedTargets;
	private readonly delegate* unmanaged<ulong, ulong, ulong, nint> memAlloc;
	private readonly delegate* unmanaged<nint, nint> dlssObjectCtor;
	private readonly nint renderSizeCallback;
	private readonly nint featureHandle = System.Runtime.InteropServices.Marshal.AllocHGlobal(16);

	// The framework thread writes these. The render thread reads them.
	private volatile float scale = 1.0f;
	private volatile float supersample = 1.0f;
	private float allocatedSupersample = 1.0f;
	private int requestedRenderHeight;
	private volatile bool sharpen;
	private volatile float sharpness;
	private volatile bool measure;
	private volatile int resetFrames;
	private volatile float cameraNear = 0.1f;
	private volatile float cameraFar = 1000.0f;
	private volatile float cameraFov = 1.0f;
	private volatile bool infiniteFar;
	private volatile Upscaler selectedUpscaler;

	// The framework thread writes these. The render thread reads them.
	// Tearing for one frame does not matter to frame generation.
	private Vector3 cameraPosition, cameraUp, cameraRight, cameraForward;

	// Render thread
	private IUpscaler? upscaler;
	private Downsampler? downsampler;
	private readonly List<IDisposable> retired = [];
	private UpscalerKey? createdKey;
	private readonly object upscalerLock = new();
	private long lastEvaluate;
	private bool loggedEvaluateError;
	private (uint Width, uint Height, string? Text) supersamplingStatus; // Render thread
	private FrameInputs frame;
	private volatile bool frameReady;

	// The render thread sets it when the upscaler cannot start or dispatch. The framework thread then releases.
	private volatile string? failure;

	// Framework thread. The settings that failed. The plugin does not retry them until they change.
	private (Upscaler, UpscaleMode)? failedSettings;

	// Framework thread. The times when the upscaler restarted after a failure.
	private readonly Queue<long> restarts = new();

	// Framework thread
	private volatile State state = State.Idle;
	private bool hooksEnabled;

	// The game's own NGX runs. The create hook sets the DLSS preset. The evaluate hook reads the frame's inputs for frame
	// generation.
	private volatile bool nativeHooked;
	private GraphicsConfig* nativeQualityOwner;
	private DlssQualityPreset savedNativeQuality;
	private DlssQualityPreset ownedNativeQuality;
	private volatile int fixedNgxMode = -1;
	private ulong reportedNativeSize;

	// The DLSS preset of the game's current feature
	private DlssPreset appliedPreset;
	private bool supportChecked;
	// NGX state of the DLSS object and the render size callback before activation
	private byte savedFlags;
	private nint savedParameters;
	private nint savedFeature;
	private nint savedRenderSizeCallback;
	private int releaseFramesLeft;
	private int rejections;

	public DlssPath(UpscaleBuddyConfiguration configuration, EffectMask effectMask, ReShadeDepth reShadeDepth)
	{
		this.configuration = configuration;
		this.effectMask = effectMask;
		this.reShadeDepth = reShadeDepth;
		this.parameters.SetNumber("SuperSampling.Available", 1);
		this.parameters.SetNumber("SuperSampling.NeedsUpdatedDriver", 0);
		this.parameters.SetNumber("SuperSampling.MinDriverVersionMajor", 0);
		this.parameters.SetNumber("SuperSampling.MinDriverVersionMinor", 0);
		this.parameters.SetNumber("SuperSampling.FeatureInitResult", 1);
		this.parameters.SetPointer("DLSSOptimalSettingsCallback", this.parameters.Callback<OptimalSettingsDelegate>(this.OptimalSettings));

		try
		{
			this.initHook = Service.GameInteropProvider.HookFromAddress<InitDelegate>(
				Service.SigScanner.ScanText(InitSignature), (_, _, _, _, _) => NgxParameters.Success);
			this.capabilitiesHook = Service.GameInteropProvider.HookFromAddress<CapabilitiesDelegate>(
				Service.SigScanner.ScanText(CapabilitiesSignature), this.CapabilitiesDetour);
			this.createHook = Service.GameInteropProvider.HookFromAddress<CreateDelegate>(
				Service.SigScanner.ScanText(CreateSignature), this.CreateDetour);
			this.evaluateHook = Service.GameInteropProvider.HookFromAddress<EvaluateDelegate>(
				Service.SigScanner.ScanText(EvaluateSignature), this.EvaluateDetour);
			this.releaseHook = Service.GameInteropProvider.HookFromAddress<HandleDelegate>(
				Service.SigScanner.ScanText(ReleaseSignature), this.ReleaseDetour);
			this.destroyParametersHook = Service.GameInteropProvider.HookFromAddress<HandleDelegate>(
				Service.SigScanner.ScanText(DestroyParametersSignature), _ => NgxParameters.Success);
			this.shutdownHook = Service.GameInteropProvider.HookFromAddress<HandleDelegate>(
				Service.SigScanner.ScanText(ShutdownSignature), _ => NgxParameters.Success);
			this.renderSizeHook = Service.GameInteropProvider.HookFromAddress<RenderSizeDelegate>(
				Service.SigScanner.ScanText(RenderSizeSignature), this.RenderSizeDetour);

			this.memAlloc = (delegate* unmanaged<ulong, ulong, ulong, nint>)Service.SigScanner.ScanText(MemAllocSignature);
			this.dlssObjectCtor = (delegate* unmanaged<nint, nint>)Service.SigScanner.ScanText(DlssObjectCtorSignature);
			this.renderSizeCallback = Service.SigScanner.ScanText(RenderSizeCallbackSignature);

			this.Available = true;
		}
		catch (Exception e)
		{
			this.Status = "Not available for this game version. Wait for a plugin update.";
			Service.PluginLog.Warning(e, "DlssPath unavailable");
		}

		// Optional. Without it, the AMD DLL path copies its inputs.
		if (this.Available)
		{
			try
			{
				if (Dlss.MemberFunctionPointers.UpdateSettings != null && Dlss.MemberFunctionPointers.QueryRenderSettings != null)
					this.nativeSettingsHook = Service.GameInteropProvider.HookFromAddress<Dlss.Delegates.UpdateSettings>(
						(nint)Dlss.MemberFunctionPointers.UpdateSettings, this.UpdateNativeSettings);
			}
			catch (Exception e)
			{
				Service.PluginLog.Warning(e, "Native DLSS size override unavailable");
			}

			try
			{
				this.sharedTargets = new SharedTargets();
			}
			catch (Exception e)
			{
				Service.PluginLog.Warning(e, "Zero copy unavailable, the AMD DLL path copies its inputs");
			}
		}
	}

	/// <summary>Render thread. True when this frame resets the upscaler history after a start.</summary>
	private bool TakeResetFrame()
	{
		int left = this.resetFrames;
		if (left <= 0)
			return false;

		this.resetFrames = left - 1;
		return true;
	}

	public bool Available { get; }

	public string Status { get; private set; } = "Off";

	public uint RenderWidth { get; private set; }

	public uint RenderHeight { get; private set; }

	public uint OutputWidth { get; private set; }

	public uint OutputHeight { get; private set; }

	public bool Running => (this.state == State.Active || this.nativeHooked) && this.OutputWidth != 0;

	/// <summary>
	/// True on an NVIDIA GPU that the game itself made its DLSS object for. On that GPU, the game's NGX works.
	/// The DLSS entry is only offered then. The value is known after the renderer starts.
	/// </summary>
	public bool NativeDlssSupported { get; private set; }

	internal bool NvidiaAdapter { get; private set; }

	/// <summary>The upscaler that the shim uses. DLSS is not one of its backends.</summary>
	private Upscaler ShimUpscaler => this.configuration.Upscaler == Upscaler.NvidiaDlss ? Upscaler.BuiltInFsr3 : this.configuration.Upscaler;

	public double CpuMs { get; private set; }

	public string GpuTimings => this.upscaler?.Timings ?? "";

	public static float Scale(UpscaleMode mode) => mode switch
	{
		UpscaleMode.NativeAa => 1.0f,
		UpscaleMode.Quality => 1.5f,
		UpscaleMode.Balanced => 1.7f,
		UpscaleMode.Performance => 2.0f,
		UpscaleMode.UltraPerformance => 3.0f,
		UpscaleMode.Supersample125 => 1.0f / 1.25f,
		UpscaleMode.Supersample15 => 1.0f / 1.5f,
		UpscaleMode.Supersample175 => 1.0f / 1.75f,
		UpscaleMode.Supersample20 => 0.5f,
		_ => 1.0f,
	};

	/// <summary>
	/// Game setting for 3D resolution scaling
	/// </summary>
	private static bool GameSettingIsFsr() =>
		Service.GameConfig.TryGet(SystemConfigOption.GraphicsRezoUpscaleType, out uint value) && value == SettingAmdFsr;

	private static bool GameSettingIsDlss() =>
		Service.GameConfig.TryGet(SystemConfigOption.GraphicsRezoUpscaleType, out uint value) && value == SettingNvidiaDlss;

	/// <summary>
	/// The game makes its DLSS object only for a GPU that it finds DLSS capable.
	/// Thus native support is the object's existence before the shim allocates its own, on an NVIDIA adapter.
	/// A leftover shim object on another vendor's GPU does not count.
	/// </summary>
	private void CheckNativeSupport()
	{
		byte* postEffectManager = (byte*)PostEffectManager.Instance();
		Device* device = Device.Instance();
		if (postEffectManager == null || device == null || device->D3D11DeviceContext == null)
			return;

		this.supportChecked = true;
		bool gameObject = *(nint*)(postEffectManager + DlssObjectOffset) != 0;
		this.NvidiaAdapter = AdapterVendor((ID3D11DeviceContext*)device->D3D11DeviceContext) == NvidiaVendorId;
		this.NativeDlssSupported = gameObject && this.NvidiaAdapter;
	}

	private static uint AdapterVendor(ID3D11DeviceContext* context)
	{
		ID3D11Device* device;
		context->GetDevice(&device);
		try
		{
			IDXGIDevice* dxgiDevice = Dx.Query<IDXGIDevice>(device);
			IDXGIAdapter* adapter;
			HRESULT result = dxgiDevice->GetAdapter(&adapter);
			dxgiDevice->Release();
			if (result.FAILED)
				return 0;

			DXGI_ADAPTER_DESC desc;
			result = adapter->GetDesc(&desc);
			adapter->Release();
			return result.FAILED ? 0 : desc.VendorId;
		}
		finally
		{
			device->Release();
		}
	}

	/// <summary>
	/// Framework thread. Native DLSS uses the game's quality selector and feature lifetime.
	/// </summary>
	private void UpdateNative(bool selected)
	{
		UpscaleMode mode = this.configuration.EffectiveNativeDlssMode;
		bool run = selected && mode != UpscaleMode.Off && this.state == State.Idle && GameSettingIsDlss();
		bool started = run && !this.nativeHooked;
		if (run != this.nativeHooked)
		{
			// Use native NGX while either hook is enabled.
			if (run)
				this.nativeHooked = true;
			Toggle(this.createHook, run);
			Toggle(this.evaluateHook, run);
			if (!run)
				this.nativeHooked = false;
			this.frameReady = false;
			this.OutputWidth = 0;
		}

		var quality = run ? NativeQuality(mode) : null;
		bool qualityChanged = this.SelectNativeQuality(quality?.Selector);
		bool sizeChanged = this.SetNativeSizing(quality?.NgxMode ?? -1);
		if (qualityChanged || sizeChanged)
			RequestNativeReallocation();

		if (!run)
			return;

		this.SampleCamera();
		if (started || qualityChanged || sizeChanged)
		{
			this.frameReady = false;
			this.OutputWidth = 0;
			this.lastEvaluate = 0;
			this.resetFrames = ResetFramesAfterStart;
			this.Status = "Waiting for the game's DLSS evaluation";
		}
		if (!qualityChanged && !sizeChanged && this.appliedPreset != this.configuration.DlssPreset)
			this.RecreateNativeFeature();
	}

	private bool SetNativeSizing(int ngxMode)
	{
		if (this.nativeSettingsHook is not { } hook || this.fixedNgxMode == ngxMode)
			return false;

		this.fixedNgxMode = ngxMode;
		this.reportedNativeSize = 0;
		if (hook.IsEnabled != (ngxMode >= 0))
			Toggle(hook, ngxMode >= 0);
		return true;
	}

	private bool UpdateNativeSettings(Dlss* dlss, uint* outputSize, bool update)
	{
		var original = this.nativeSettingsHook!.Original;
		GraphicsConfig* graphics = GraphicsConfig.Instance();
		PostEffectManager* manager = PostEffectManager.Instance();
		Device* device = Device.Instance();
		int ngxMode = this.fixedNgxMode;
		if (!this.nativeHooked || ngxMode < 0 || dlss == null || manager == null || dlss != manager->Dlss || graphics == null ||
			graphics->GraphicsRezoUpscaleType != UpscaleTypeDlss || device == null || outputSize == null ||
			outputSize[0] == 0 || outputSize[1] == 0 || outputSize[0] != device->Width || outputSize[1] != device->Height ||
			(dlss->Flags & DlssFlags.NgxInitialized) == 0 || (ngxMode != NgxQualityDlaa && !graphics->DynamicRezoActive))
			return original(dlss, outputSize, update);

		uint outputWidth = outputSize[0], outputHeight = outputSize[1];
		if (dlss->QueriedOutputWidth != outputWidth || dlss->QueriedOutputHeight != outputHeight)
			dlss->QueryRenderSettings(outputSize);
		if ((dlss->QualityModes[ngxMode].Flags & Dlss.QualityModeFlags.Supported) == 0 ||
			!dlss->RenderSettingsByMode.TryGetValuePointer(ngxMode, out Dlss.RenderSettings* sizes))
			return original(dlss, outputSize, update);

		Dlss.RenderSettings saved = *sizes;
		uint height = ngxMode == NgxQualityDlaa ? outputHeight : saved.OptimalHeight;
		if (height == 0 || height > outputHeight)
			return original(dlss, outputSize, update);

		// The game derives render width from height and the display aspect ratio.
		uint width = (uint)((ulong)height * outputWidth / outputHeight);
		if (width == 0)
			return original(dlss, outputSize, update);

		float scale = graphics->GraphicsRezoScale;
		sizes->OptimalWidth = sizes->MinWidth = sizes->MaxWidth = width;
		sizes->OptimalHeight = sizes->MinHeight = sizes->MaxHeight = height;
		graphics->GraphicsRezoScale = (float)height / outputHeight;
		bool succeeded;
		try
		{
			succeeded = original(dlss, outputSize, update);
		}
		finally
		{
			graphics->GraphicsRezoScale = scale;
			*sizes = saved;
		}

		ulong size = ((ulong)width << 32) | height;
		if (succeeded && dlss->Applied.Mode == ngxMode && this.reportedNativeSize != size)
		{
			this.reportedNativeSize = size;
			Service.PluginLog.Information($"Native DLSS mode {ngxMode}: fixed render size {width}x{height} at {outputWidth}x{outputHeight} output " +
				$"(NVIDIA optimal {saved.OptimalWidth}x{saved.OptimalHeight}).");
		}
		return succeeded;
	}

	private static (DlssQualityPreset Selector, int NgxMode)? NativeQuality(UpscaleMode mode) => mode switch
	{
		UpscaleMode.NativeAa => (DlssQualityPreset.DLAA, NgxQualityDlaa),
		UpscaleMode.Quality => (DlssQualityPreset.Quality, 2),
		UpscaleMode.Balanced => (DlssQualityPreset.Balanced, 1),
		UpscaleMode.Performance => (DlssQualityPreset.Performance, 0),
		UpscaleMode.UltraPerformance => (DlssQualityPreset.UltraPerformance, 3),
		_ => null,
	};

	private bool SelectNativeQuality(DlssQualityPreset? quality)
	{
		GraphicsConfig* graphics = GraphicsConfig.Instance();
		if (this.nativeQualityOwner != graphics)
			this.nativeQualityOwner = null;
		if (graphics == null)
			return false;

		if (quality is { } requested && graphics->GraphicsRezoUpscaleType == UpscaleTypeDlss)
		{
			if (graphics->DlssQuality == requested)
				return false;

			if (this.nativeQualityOwner == null || graphics->DlssQuality != this.ownedNativeQuality)
				this.savedNativeQuality = graphics->DlssQuality;
			graphics->DlssQuality = this.ownedNativeQuality = requested;
			this.nativeQualityOwner = graphics;
		}
		else
		{
			bool restore = this.nativeQualityOwner != null && graphics->DlssQuality == this.ownedNativeQuality;
			this.nativeQualityOwner = null;
			if (!restore)
				return false;

			graphics->DlssQuality = this.savedNativeQuality;
		}

		return true;
	}

	// Use the game's normal resize callbacks to rebuild the render targets.
	private static void RequestNativeReallocation()
	{
		GraphicsConfig* graphics = GraphicsConfig.Instance();
		Device* device = Device.Instance();
		if (graphics != null && graphics->GraphicsRezoUpscaleType == UpscaleTypeDlss && device != null && device->RequestResolutionChange == 0)
			device->RequestResolutionChange = 1;
	}

	/// <summary>
	/// Framework thread
	/// </summary>
	public void Update()
	{
		if (!this.Available)
			return;

		if (!this.supportChecked)
			this.CheckNativeSupport();

		this.effectMask.Configure(this.Running, this.configuration.EffectResponsiveness);
		bool native = this.NativeDlssSupported && this.configuration.Upscaler == Upscaler.NvidiaDlss;
		this.UpdateNative(native);
		bool off = (native ? this.configuration.EffectiveNativeDlssMode : this.configuration.Mode) == UpscaleMode.Off;
		bool wanted = !native && !off && GameSettingIsFsr();

		// After a failed start or dispatch:
		// - First, the plugin restarts the upscaler with a new D3D12 device and context.
		// - When that continues to fail, the game gets its own upscaler back until the settings change.
		//   The game then does not show its render size picture.
		string? failed = this.failure;
		if (failed != null && this.state == State.Active)
		{
			this.failure = null;
			if (this.Restart(failed))
				return;

			this.failedSettings = (this.configuration.Upscaler, this.configuration.Mode);
			this.BeginRelease($"{failed}. The game's own upscaler is back on. Change the upscaler or mode to try again.");
			return;
		}

		if (this.failedSettings is { } settings && settings != (this.configuration.Upscaler, this.configuration.Mode))
			this.failedSettings = null;

		switch (this.state)
		{
			case State.Idle when wanted && this.failedSettings != null:
				break;
			case State.Idle when wanted:
				this.Activate();
				break;
			case State.Active when !wanted:
				this.BeginRelease(off ? "Off" : "Off. Set the game's upscaling to AMD FSR to use it.");
				break;
			case State.Active:
				this.KeepActive();
				break;
			case State.Releasing when --this.releaseFramesLeft <= 0:
				this.FinishRelease();
				break;
		}

		if (this.state == State.Idle && !wanted && !this.nativeHooked)
		{
			this.Status = off ? "Off" :
				native ? "Off. Set the game's upscaling to NVIDIA DLSS to use it." : "Off. Set the game's upscaling to AMD FSR to use it.";
		}
	}

	/// <summary>
	/// Framework thread. Retires the failed upscaler and makes the game create the feature again.
	/// The game then builds a new upscaler. Resets the history for the first frames.
	/// Returns false after MaxRestarts restarts within RestartWindowSeconds. The failure is then persistent.
	/// </summary>
	private bool Restart(string reason)
	{
		long now = Stopwatch.GetTimestamp();
		while (this.restarts.Count > 0 && Stopwatch.GetElapsedTime(this.restarts.Peek(), now).TotalSeconds > RestartWindowSeconds)
			this.restarts.Dequeue();

		if (this.restarts.Count >= MaxRestarts)
		{
			Service.PluginLog.Error($"The upscaler failed again ({reason}) after {MaxRestarts} restarts in {RestartWindowSeconds} s, giving up");
			return false;
		}

		this.restarts.Enqueue(now);
		this.RetireUpscaler();
		this.frameReady = false;
		this.resetFrames = ResetFramesAfterStart;
		this.InvalidateFeature();
		this.Status = $"Restarting after an error ({reason})";
		Service.PluginLog.Warning($"Restarting the upscaler ({this.restarts.Count} of {MaxRestarts}): {reason}");
		return true;
	}

	private void Activate()
	{
		byte* postEffectManager = (byte*)PostEffectManager.Instance();
		byte* renderTargetManager = (byte*)RenderTargetManager.Instance();
		if (postEffectManager == null || renderTargetManager == null)
		{
			this.Status = "Waiting for the renderer";
			return;
		}

		nint dlssObject = *(nint*)(postEffectManager + DlssObjectOffset);
		if (dlssObject == 0)
		{
			dlssObject = this.memAlloc(DlssObjectSize, 0, 0);
			if (dlssObject == 0)
				return;

			*(nint*)(postEffectManager + DlssObjectOffset) = this.dlssObjectCtor(dlssObject);
		}

		// The game runs NGX init again through the hooks. The release puts the previous state back.
		this.savedFlags = (byte)(*(byte*)(dlssObject + StateFlagsOffset) & 3);
		this.savedParameters = *(nint*)(dlssObject + ParametersOffset);
		this.savedFeature = *(nint*)(dlssObject + FeatureOffset);
		*(byte*)(dlssObject + StateFlagsOffset) &= 0xFE;
		// The cached settings survive a plugin reload. Without this, the game never creates the feature.
		this.InvalidateFeature();

		this.savedRenderSizeCallback = *(nint*)(renderTargetManager + RenderSizeCallbackOffset);
		*(nint*)(renderTargetManager + RenderSizeCallbackOffset) = this.renderSizeCallback;

		this.failure = null;
		this.loggedEvaluateError = false;
		this.EnableHooks(true);
		this.rejections = 0;
		this.scale = 0; // Forces a render size update
		this.state = State.Active;
		this.Status = "Starting";
		this.KeepActive();
	}

	private void KeepActive()
	{
		GraphicsConfig* graphicsConfig = GraphicsConfig.Instance();

		// The game switches back to FSR when the DLSS path fails
		if (graphicsConfig->GraphicsRezoUpscaleType == UpscaleTypeDlss)
		{
			this.rejections = 0;
		}
		else if (++this.rejections >= MaxRejections)
		{
			this.configuration.Mode = UpscaleMode.Off;
			this.configuration.Save();
			this.BeginRelease("The game did not accept the plugin's upscaler. The plugin is off.");
			return;
		}

		graphicsConfig->GraphicsRezoUpscaleType = UpscaleTypeDlss;
		this.SampleCamera();
		this.sharpen = this.configuration.Sharpening;
		this.sharpness = this.configuration.Sharpness;
		this.measure = this.configuration.ShowTimings;
		if (this.selectedUpscaler != this.ShimUpscaler)
		{
			// Next frame creates the feature with the other upscaler
			this.selectedUpscaler = this.ShimUpscaler;
			this.InvalidateFeature();
		}

		// Reallocate the targets that D3D12 reads. The game then creates them shared, or plain again.
		bool share = this.selectedUpscaler != Upscaler.BuiltInFsr3 && this.configuration.ZeroCopy;
		if (this.sharedTargets != null && this.sharedTargets.Enabled != share)
		{
			this.sharedTargets.Enabled = share;
			this.allocatedSupersample = -1;
		}

		this.supersample = Math.Max(1.0f, 1.0f / Scale(this.configuration.Mode));
		this.RequestReallocation();

		float wanted = Scale(this.configuration.Mode);
		if (wanted != this.scale)
		{
			// Game recreates the feature with the new render size
			this.scale = wanted;
			nint dlssObject = *(nint*)((byte*)PostEffectManager.Instance() + DlssObjectOffset);
			if (dlssObject != 0)
				*(long*)(dlssObject + CachedOutputSizeOffset) = -1;
		}
	}

	/// <summary>
	/// Restores the game's upscaler. FinishRelease restores the DLSS object state a few frames later.
	/// </summary>
	private void BeginRelease(string status)
	{
		GraphicsConfig.Instance()->GraphicsRezoUpscaleType = GameSettingIsFsr() ? UpscaleTypeFsr : UpscaleTypeDlss;
		this.supersample = 1.0f;
		this.allocatedSupersample = 0; // Back to the game's render size. The targets are unshared.
		if (this.sharedTargets != null)
			this.sharedTargets.Enabled = false;
		this.selectedUpscaler = Upscaler.BuiltInFsr3;
		this.requestedRenderHeight = 0;
		this.RequestReallocation();
		this.state = State.Releasing;
		this.frameReady = false;
		this.releaseFramesLeft = ReleaseFrames;
		this.Status = status;
		this.OutputWidth = 0;
	}

	private void FinishRelease()
	{
		byte* postEffectManager = (byte*)PostEffectManager.Instance();
		byte* renderTargetManager = (byte*)RenderTargetManager.Instance();
		nint dlssObject = postEffectManager == null ? 0 : *(nint*)(postEffectManager + DlssObjectOffset);

		// The textures stay with the game. RenderTargetManager can still use the DLSS output as its final target.
		if (dlssObject != 0)
		{
			*(byte*)(dlssObject + StateFlagsOffset) = (byte)((*(byte*)(dlssObject + StateFlagsOffset) & 0xFC) | this.savedFlags);
			*(nint*)(dlssObject + ParametersOffset) = this.savedParameters;
			*(nint*)(dlssObject + FeatureOffset) = this.savedFeature;
			*(long*)(dlssObject + CachedOutputSizeOffset) = -1;
		}

		if (renderTargetManager != null)
			*(nint*)(renderTargetManager + RenderSizeCallbackOffset) = this.savedRenderSizeCallback;

		this.EnableHooks(false);

		// After the release frames, no evaluate is in the queue.
		lock (this.upscalerLock)
		{
			this.upscaler?.Dispose();
			this.upscaler = null;
			this.downsampler?.Dispose();
			this.downsampler = null;
		}

		this.DisposeRetired();
		this.state = State.Idle;
	}

	/// <summary>
	/// Resets the same fields that the game resets after it releases the feature (FUN_140373d10).
	/// The next frame then creates the feature again.
	/// </summary>
	private void InvalidateFeature()
	{
		nint dlssObject = *(nint*)((byte*)PostEffectManager.Instance() + DlssObjectOffset);
		if (dlssObject == 0)
			return;

		*(byte*)(dlssObject + StateFlagsOffset) &= 0xFD;
		*(long*)(dlssObject + 0xCC) = -1;
		*(long*)(dlssObject + 0xD4) = -1;
		*(int*)(dlssObject + 0xEC) = 1;
		*(long*)(dlssObject + 0xF0) = 3;
		*(long*)(dlssObject + CachedOutputSizeOffset) = -1;
	}

	/// <summary>
	/// The game allocates the render resolution targets only on a device resize.
	/// This requests a resize at the same size.
	/// </summary>
	private void RequestReallocation()
	{
		// RenderTargetManager only reads the DLSS render size on a resize
		nint dlssObject = *(nint*)((byte*)PostEffectManager.Instance() + DlssObjectOffset);
		int renderHeight = dlssObject == 0 || this.supersample > 1.0f ? 0 : *(int*)(dlssObject + DlssRenderHeightOffset);
		ushort usedHeight = *(ushort*)((byte*)RenderTargetManager.Instance() + RenderHeightOffset);
		bool renderSizeStale = renderHeight > 0 && renderHeight != usedHeight && renderHeight != this.requestedRenderHeight;

		if (this.supersample == this.allocatedSupersample && !renderSizeStale)
			return;

		this.allocatedSupersample = this.supersample;
		this.requestedRenderHeight = renderHeight;
		*((byte*)Device.Instance() + DeviceResizePendingOffset) = 1;
	}

	private void SampleCamera()
	{
		CameraManager* cameraManager = CameraManager.Instance();
		SceneCamera* camera = cameraManager == null ? null : cameraManager->CurrentCamera;
		RenderCamera* renderCamera = camera == null ? null : camera->RenderCamera;
		if (renderCamera == null)
			return;

		this.cameraFov = renderCamera->FoV;
		this.cameraNear = renderCamera->NearPlane;
		this.cameraFar = renderCamera->FarPlane;
		this.infiniteFar = !renderCamera->FiniteFarPlane;

		// The basis comes from the view matrix columns. The sign of forward comes from where the camera looks.
		// The code does not assume the handedness.
		Matrix4x4 view = renderCamera->ViewMatrix;
		Vector3 position = renderCamera->Origin;
		Vector3 forward = Vector3.Normalize(new Vector3(view.M13, view.M23, view.M33));
		if (Vector3.Dot(forward, (Vector3)camera->LookAtVector - position) < 0)
			forward = -forward;
		this.cameraPosition = position;
		this.cameraRight = Vector3.Normalize(new Vector3(view.M11, view.M21, view.M31));
		this.cameraUp = Vector3.Normalize(new Vector3(view.M12, view.M22, view.M32));
		this.cameraForward = forward;
	}

	/// <summary>
	/// Render thread. Gives this frame's upscaler inputs for frame generation, once.
	/// Returns false when the upscaler did not run.
	/// </summary>
	public bool TakeFrame(out FrameInputs frame)
	{
		frame = this.frame;
		bool ready = this.frameReady && (this.state == State.Active || this.nativeHooked);
		this.frameReady = false;
		return ready;
	}

	private void EnableHooks(bool enable)
	{
		if (enable == this.hooksEnabled)
			return;

		Toggle(this.initHook, enable);
		Toggle(this.capabilitiesHook, enable);
		Toggle(this.createHook, enable);
		Toggle(this.evaluateHook, enable);
		Toggle(this.releaseHook, enable);
		Toggle(this.destroyParametersHook, enable);
		Toggle(this.shutdownHook, enable);
		Toggle(this.renderSizeHook, enable);
		this.hooksEnabled = enable;
	}

	private static void Toggle<T>(Hook<T>? hook, bool enable) where T : Delegate
	{
		if (hook == null)
			return;

		if (enable)
			hook.Enable();
		else
			hook.Disable();
	}

	private int CapabilitiesDetour(nint* outParameters)
	{
		*outParameters = this.parameters.Address;
		return NgxParameters.Success;
	}

	/// <summary>
	/// Sets the size to the display size times the supersampling factor.
	/// This applies to the allocation size and to the per frame size.
	/// </summary>
	private void RenderSizeDetour(nint renderTargetManager, uint* size, byte allocate)
	{
		this.renderSizeHook!.Original(renderTargetManager, size, allocate);
		float factor = this.supersample;
		if (factor <= 1.0f)
			return;

		Device* device = Device.Instance();
		size[0] = (uint)(device->Width * factor);
		size[1] = (uint)(device->Height * factor);
	}

	/// <summary>
	/// Sets the render size for the configured mode. The DLSS quality has no effect on it.
	/// </summary>
	private int OptimalSettings(nint _)
	{
		float currentScale = this.scale > 0 ? this.scale : 1.0f;
		double width = Math.Max(1, Math.Floor(this.parameters.Number("Width") / currentScale));
		double height = Math.Max(1, Math.Floor(this.parameters.Number("Height") / currentScale));
		this.parameters.SetNumber("OutWidth", width);
		this.parameters.SetNumber("OutHeight", height);
		this.parameters.SetNumber("DLSS.Get.Dynamic.Max.Render.Width", width);
		this.parameters.SetNumber("DLSS.Get.Dynamic.Max.Render.Height", height);
		this.parameters.SetNumber("DLSS.Get.Dynamic.Min.Render.Width", width);
		this.parameters.SetNumber("DLSS.Get.Dynamic.Min.Render.Height", height);
		this.parameters.SetNumber("Sharpness", 0.0);
		return NgxParameters.Success;
	}

	/// <summary>
	/// A D3D12 library on the shim. It uses the device that the shim makes.
	/// When reactive is true, every dispatch has a reactive mask.
	/// </summary>
	private static IUpscaler CreateD3D12(ID3D11Device* device, Upscaler selected, uint renderWidth, uint renderHeight, uint upscaleWidth,
		uint upscaleHeight, bool infiniteFar, bool reactive) => selected switch
	{
		Upscaler.AmdFsr => new D3D12Upscaler(device, renderWidth, renderHeight, upscaleWidth, upscaleHeight,
			d3d12 => new FfxBackend(d3d12, renderWidth, renderHeight, upscaleWidth, upscaleHeight, infiniteFar)),
		Upscaler.IntelXess => new D3D12Upscaler(device, renderWidth, renderHeight, upscaleWidth, upscaleHeight,
			d3d12 => new XessBackend(d3d12, renderWidth, upscaleWidth, upscaleHeight, reactive)),
		_ => throw new ArgumentOutOfRangeException(nameof(selected), selected, null),
	};

	/// <summary>Render thread. The game's own NGX creates the feature, with the configured DLSS preset.</summary>
	private int CreateNative(ID3D11DeviceContext* context, int feature, nint parameterObject, nint* handle)
	{
		if (feature == FeatureSuperSampling)
		{
			DlssPreset preset = this.configuration.DlssPreset;
			DlssPresets.Apply((NgxParameter*)parameterObject, preset);
			this.appliedPreset = preset;
		}

		return this.createHook!.Original(context, feature, parameterObject, handle);
	}

	/// <summary>Framework thread. The game creates its DLSS feature again on a later frame.</summary>
	private void RecreateNativeFeature()
	{
		PostEffectManager* manager = PostEffectManager.Instance();
		Dlss* dlss = manager != null ? manager->Dlss : null;
		if (dlss == null || (dlss->Flags & DlssFlags.FeatureCreated) == 0)
			return;

		this.appliedPreset = this.configuration.DlssPreset;
		dlss->Flags |= FlagNeedsCreate;
	}

	/// <summary>
	/// Render thread. The command comes from FUN_140374a60.
	/// </summary>
	private int CreateDetour(ID3D11DeviceContext* context, int feature, nint parameterObject, nint* handle)
	{
		if (this.nativeHooked)
			return this.CreateNative(context, feature, parameterObject, handle);

		*handle = this.featureHandle;
		this.DisposeRetired();

		uint renderWidth = (uint)this.parameters.Number("Width");
		uint renderHeight = (uint)this.parameters.Number("Height");
		uint outputWidth = (uint)this.parameters.Number("OutWidth");
		uint outputHeight = (uint)this.parameters.Number("OutHeight");
		int flags = (int)this.parameters.Number("DLSS.Feature.Create.Flags");

		ID3D11Device* device;
		context->GetDevice(&device);
		try
		{
			Upscaler selected = this.selectedUpscaler;
			UpscalerKey key = new((nint)device, selected, renderWidth, renderHeight, outputWidth, outputHeight, this.infiniteFar);

			// The game also releases and creates the feature on a window resize or an alt+tab.
			// A running upscaler of the same kind and sizes stays as it is.
			lock (this.upscalerLock)
			{
				if (this.upscaler != null && this.createdKey == key)
					return NgxParameters.Success;

				this.upscaler?.Dispose();
				this.upscaler = null;
				this.downsampler?.Dispose();
				this.downsampler = null;
			}

			// Supersampling runs FSR at the render size, then scales down to the output.
			bool supersampling = renderWidth > outputWidth;
			uint upscaleWidth = supersampling ? renderWidth : outputWidth;
			uint upscaleHeight = supersampling ? renderHeight : outputHeight;
			string? fallback = null;
			IUpscaler? created = null;
			if (selected != Upscaler.BuiltInFsr3)
			{
				try
				{
					created = CreateD3D12(device, selected, renderWidth, renderHeight, upscaleWidth, upscaleHeight, this.infiniteFar,
						this.effectMask.Available);
				}
				catch (Exception e)
				{
					fallback = $". {(selected == Upscaler.IntelXess ? "Intel XeSS" : "AMD FSR")} did not start: {e.Message}";
					Service.PluginLog.Error(e, $"{selected} context creation failed, using the built-in FSR 3.1");
				}
			}

			created ??= new Fsr3Upscaler(device, renderWidth, renderHeight, upscaleWidth, upscaleHeight);
			Downsampler? createdDownsampler = supersampling ? new Downsampler(device, renderWidth, renderHeight) : null;
			lock (this.upscalerLock)
			{
				this.upscaler = created;
				this.downsampler = createdDownsampler;
				this.createdKey = fallback == null ? key : null;
			}

			this.RenderWidth = renderWidth;
			this.RenderHeight = renderHeight;
			this.OutputWidth = outputWidth;
			this.OutputHeight = outputHeight;
			this.Status = $"On, {created.Name}{fallback}" +
			              ((flags & NgxFeatureFlagDepthInverted) == 0 ? ". Expect visual errors, because the game reports an unusual depth format." : "");
			this.loggedEvaluateError = false;
		}
		catch (Exception e)
		{
			// Else evaluate fails every frame and the game shows its render size picture.
			// The framework thread gives the game its own upscaler back.
			this.failure = $"Failed to start: {e.Message}";
			Service.PluginLog.Error(e, "FSR context creation failed");
		}
		finally
		{
			device->Release();
		}

		return NgxParameters.Success;
	}

	/// <summary>Render thread. Builds the text only when the size changes</summary>
	private string SupersamplingStatus(uint width, uint height)
	{
		if (this.supersamplingStatus.Text == null || this.supersamplingStatus.Width != width || this.supersamplingStatus.Height != height)
			this.supersamplingStatus = (width, height, $"On, supersampling to {width}x{height}");

		return this.supersamplingStatus.Text!;
	}

	/// <summary>
	/// Render thread. The command comes from PostEffectManager.Submit.
	/// </summary>
	private int EvaluateDetour(ID3D11DeviceContext* context, nint handle, nint parameterObject, nint progress)
	{
#if DEBUG
		using PerfLog.Scope perf = PerfLog.Measure(PerfLog.Probe.Upscale);
#endif
		if (this.nativeHooked)
			return this.EvaluateNative(context, handle, parameterObject, progress);

		this.DisposeRetired();

		long now = Stopwatch.GetTimestamp();
		float frameTime = this.lastEvaluate == 0 ? 16.6f : (float)((now - this.lastEvaluate) * 1000.0 / Stopwatch.Frequency);
		this.lastEvaluate = now;

		IUpscaler? current;
		Downsampler? currentDownsampler;
		lock (this.upscalerLock)
		{
			current = this.upscaler;
			currentDownsampler = this.downsampler;
		}

		// The NGX resources here are all 2D textures.
		Fsr3Upscaler.DispatchParams dispatch = new()
		{
			Color = (ID3D11Texture2D*)this.parameters.Pointer("Color"),
			Depth = (ID3D11Texture2D*)this.parameters.Pointer("Depth"),
			MotionVectors = (ID3D11Texture2D*)this.parameters.Pointer("MotionVectors"),
			Output = (ID3D11Texture2D*)this.parameters.Pointer("Output"),
			RenderWidth = (uint)this.parameters.Number("DLSS.Render.Subrect.Dimensions.Width"),
			RenderHeight = (uint)this.parameters.Number("DLSS.Render.Subrect.Dimensions.Height"),
			JitterX = (float)this.parameters.Number("Jitter.Offset.X"),
			JitterY = (float)this.parameters.Number("Jitter.Offset.Y"),
			MotionVectorScaleX = (float)this.parameters.Number("MV.Scale.X"),
			MotionVectorScaleY = (float)this.parameters.Number("MV.Scale.Y"),
			PreExposure = (float)this.parameters.Number("DLSS.Pre.Exposure"),
			FrameTimeMs = frameTime,
			CameraNear = this.cameraNear,
			CameraFar = this.cameraFar,
			CameraFovY = this.cameraFov,
			InfiniteFar = this.infiniteFar,
			Reset = this.parameters.Number("Reset") != 0 || this.TakeResetFrame(),
			Sharpen = this.sharpen,
			Sharpness = this.sharpness,
			Measure = this.measure,
		};

		if (current == null || dispatch.Color == null || dispatch.Depth == null || dispatch.MotionVectors == null || dispatch.Output == null)
			return NgxParameters.Fail;

		if (dispatch.RenderWidth == 0 || dispatch.RenderHeight == 0)
		{
			dispatch.RenderWidth = current.MaxRenderWidth;
			dispatch.RenderHeight = current.MaxRenderHeight;
		}

		ID3D11Texture2D* gameOutput = dispatch.Output;
		if (currentDownsampler != null)
		{
			// Until the requested resize runs, the game still renders at the display size.
			D3D11_TEXTURE2D_DESC colorDesc = Dx.GetDesc(dispatch.Color);
			if (colorDesc.Width < current.MaxRenderWidth || colorDesc.Height < current.MaxRenderHeight)
			{
				this.Status = "Waiting for the game to resize its render targets";
				return NgxParameters.Fail;
			}

			D3D11_TEXTURE2D_DESC outputDesc = Dx.GetDesc(gameOutput);
			dispatch.Output = currentDownsampler.Intermediate;
			this.Status = this.SupersamplingStatus(outputDesc.Width, outputDesc.Height);
		}

		try
		{
			long start = Stopwatch.GetTimestamp();
			dispatch.Reactive = this.effectMask.Resolve(context, dispatch.Color);
			current.Dispatch(context, dispatch);
			currentDownsampler?.Dispatch(context, dispatch.Output, current.UpscaleWidth, current.UpscaleHeight, gameOutput, this.OutputWidth,
				this.OutputHeight);
			if (currentDownsampler == null)
				CopyOutputToColor(context, gameOutput, dispatch.Color);
			this.reShadeDepth.Stretch(context, dispatch.Depth, dispatch.RenderWidth, dispatch.RenderHeight, this.OutputWidth, this.OutputHeight);

			if (dispatch.Measure)
			{
				double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
				this.CpuMs = (this.CpuMs * 0.9) + (ms * 0.1);
			}

			// These stay valid at the end of the frame, after ToneAdjust. Frame generation reads them there.
			this.frame = new FrameInputs
			{
				Depth = dispatch.Depth,
				MotionVectors = dispatch.MotionVectors,
				RenderWidth = dispatch.RenderWidth,
				RenderHeight = dispatch.RenderHeight,
				JitterX = dispatch.JitterX,
				JitterY = dispatch.JitterY,
				MotionVectorScaleX = dispatch.MotionVectorScaleX,
				MotionVectorScaleY = dispatch.MotionVectorScaleY,
				FrameTimeMs = dispatch.FrameTimeMs,
				CameraNear = dispatch.CameraNear,
				CameraFar = dispatch.CameraFar,
				CameraFovY = dispatch.CameraFovY,
				InfiniteFar = dispatch.InfiniteFar,
				Reset = dispatch.Reset,
				CameraPosition = this.cameraPosition,
				CameraUp = this.cameraUp,
				CameraRight = this.cameraRight,
				CameraForward = this.cameraForward,
			};
			this.frameReady = true;
		}
		catch (Exception e)
		{
			if (!this.loggedEvaluateError)
			{
				this.loggedEvaluateError = true;
				this.failure = $"Error: {e.Message}";
				Service.PluginLog.Error(e, "FSR dispatch failed");
			}

			return NgxParameters.Fail;
		}

		return NgxParameters.Success;
	}

	/// <summary>
	/// Render thread. After the upscale, the game's effects sample SceneInput (via RTM+0x100) as a full frame image.
	/// </summary>
	private static void CopyOutputToColor(ID3D11DeviceContext* context, ID3D11Texture2D* output, ID3D11Texture2D* color)
	{
		D3D11_TEXTURE2D_DESC outputDesc = Dx.GetDesc(output);
		D3D11_TEXTURE2D_DESC colorDesc = Dx.GetDesc(color);
		if (outputDesc.Format != colorDesc.Format || outputDesc.Width > colorDesc.Width || outputDesc.Height > colorDesc.Height)
			return;

		D3D11_BOX box = new() { right = outputDesc.Width, bottom = outputDesc.Height, back = 1 };
		context->CopySubresourceRegion((ID3D11Resource*)color, 0, 0, 0, 0, (ID3D11Resource*)output, 0, &box);
	}

	/// <summary>
	/// Render thread. The game's own DLSS runs as it is.
	/// The effects' reactive mask is its bias towards the current color.
	/// This keeps the inputs of the game's DLSS for frame generation.
	/// These are the same parameters that the shim reads, from the game's real NGX parameter object.
	/// </summary>
	private int EvaluateNative(ID3D11DeviceContext* context, nint handle, nint parameterObject, nint progress)
	{
		if (parameterObject != 0)
		{
			ID3D11Texture2D* reactive = this.effectMask.Resolve(context, (ID3D11Texture2D*)NgxParameterReader.Pointer(parameterObject, "Color"));
			NgxParameterReader.Resource(parameterObject, "DLSS.Input.Bias.Current.Color.Mask", reactive);
		}

		int result = this.evaluateHook!.Original(context, handle, parameterObject, progress);
		if (result != NgxParameters.Success || parameterObject == 0)
		{
			this.frameReady = false;
			this.OutputWidth = 0;
			this.Status = result != NgxParameters.Success ? $"NVIDIA DLSS evaluation failed (0x{result:X8})" :
				"Waiting for the game's DLSS parameters";
			return result;
		}

		long now = Stopwatch.GetTimestamp();
		float frameTime = this.lastEvaluate == 0 ? 16.6f : (float)((now - this.lastEvaluate) * 1000.0 / Stopwatch.Frequency);
		this.lastEvaluate = now;

		ID3D11Texture2D* depth = (ID3D11Texture2D*)NgxParameterReader.Pointer(parameterObject, "Depth");
		ID3D11Texture2D* motionVectors = (ID3D11Texture2D*)NgxParameterReader.Pointer(parameterObject, "MotionVectors");
		ID3D11Texture2D* output = (ID3D11Texture2D*)NgxParameterReader.Pointer(parameterObject, "Output");
		uint renderWidth = (uint)NgxParameterReader.Number(parameterObject, "DLSS.Render.Subrect.Dimensions.Width");
		uint renderHeight = (uint)NgxParameterReader.Number(parameterObject, "DLSS.Render.Subrect.Dimensions.Height");
		if (depth == null || motionVectors == null || output == null || renderWidth == 0 || renderHeight == 0)
			return result;

		D3D11_TEXTURE2D_DESC outputDesc = Dx.GetDesc(output);
		this.RenderWidth = renderWidth;
		this.RenderHeight = renderHeight;
		this.OutputWidth = outputDesc.Width;
		this.OutputHeight = outputDesc.Height;
		this.reShadeDepth.Stretch(context, depth, renderWidth, renderHeight, outputDesc.Width, outputDesc.Height);
		PostEffectManager* manager = PostEffectManager.Instance();
		Dlss* dlss = manager != null ? manager->Dlss : null;
		int applied = dlss != null ? dlss->Applied.Mode : -1;
		bool dlaa = applied == NgxQualityDlaa &&
			renderWidth == outputDesc.Width && renderHeight == outputDesc.Height;
		var quality = NativeQuality(this.configuration.EffectiveNativeDlssMode);
		bool fixedSize = dlss != null && renderWidth == dlss->Applied.MinWidth && renderWidth == dlss->Applied.MaxWidth &&
			renderHeight == dlss->Applied.MinHeight && renderHeight == dlss->Applied.MaxHeight;
		if (quality is { } expected && (expected.NgxMode != applied || (applied == NgxQualityDlaa ? !dlaa : !fixedSize)))
			this.Status = "NVIDIA DLSS is running. Waiting for the selected render size.";
		else
			this.Status = dlaa ? "On, NVIDIA DLAA" : "On, NVIDIA DLSS (the game's own)";
		this.frame = new FrameInputs
		{
			Depth = depth,
			MotionVectors = motionVectors,
			RenderWidth = renderWidth,
			RenderHeight = renderHeight,
			JitterX = (float)NgxParameterReader.Number(parameterObject, "Jitter.Offset.X"),
			JitterY = (float)NgxParameterReader.Number(parameterObject, "Jitter.Offset.Y"),
			MotionVectorScaleX = (float)NgxParameterReader.Number(parameterObject, "MV.Scale.X"),
			MotionVectorScaleY = (float)NgxParameterReader.Number(parameterObject, "MV.Scale.Y"),
			FrameTimeMs = frameTime,
			CameraNear = this.cameraNear,
			CameraFar = this.cameraFar,
			CameraFovY = this.cameraFov,
			InfiniteFar = this.infiniteFar,
			Reset = NgxParameterReader.Number(parameterObject, "Reset") != 0 || this.TakeResetFrame(),
			CameraPosition = this.cameraPosition,
			CameraUp = this.cameraUp,
			CameraRight = this.cameraRight,
			CameraForward = this.cameraForward,
		};
		this.frameReady = true;
		return result;
	}

	/// <summary>
	/// Framework thread. The render thread frees the upscaler.
	/// </summary>
	private int ReleaseDetour(nint handle) => NgxParameters.Success;

	/// <summary>Gives the upscaler and downsampler to the render thread. The render thread disposes them.</summary>
	private void RetireUpscaler()
	{
		lock (this.upscalerLock)
		{
			if (this.upscaler != null)
				this.retired.Add(this.upscaler);
			if (this.downsampler != null)
				this.retired.Add(this.downsampler);
			this.upscaler = null;
			this.downsampler = null;
		}
	}

	private void DisposeRetired()
	{
		lock (this.upscalerLock)
		{
			foreach (IDisposable old in this.retired)
				old.Dispose();
			this.retired.Clear();
		}
	}

	/// <summary>
	/// Unload. Restores the game's upscaler.
	/// </summary>
	public void Stop()
	{
		bool sizeChanged = this.SetNativeSizing(-1);
		if (this.SelectNativeQuality(null) || sizeChanged)
			RequestNativeReallocation();
		if (this.state == State.Active)
			this.BeginRelease("Off");
	}

	/// <summary>
	/// Unload. Restores the DLSS object state.
	/// </summary>
	public void Finish()
	{
		if (this.state == State.Releasing)
			this.FinishRelease();
		this.EnableHooks(false);
	}

	public void Dispose()
	{
		this.parameters.Dispose();
		this.initHook?.Dispose();
		this.capabilitiesHook?.Dispose();
		this.createHook?.Dispose();
		this.evaluateHook?.Dispose();
		this.releaseHook?.Dispose();
		this.destroyParametersHook?.Dispose();
		this.shutdownHook?.Dispose();
		this.renderSizeHook?.Dispose();
		this.nativeSettingsHook?.Dispose();
		this.sharedTargets?.Dispose();

		lock (this.upscalerLock)
		{
			this.downsampler?.Dispose();
			this.downsampler = null;
			this.upscaler?.Dispose();
			this.upscaler = null;
		}

		this.DisposeRetired();
		GC.SuppressFinalize(this);
	}
}
