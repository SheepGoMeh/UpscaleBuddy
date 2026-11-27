using System;
using System.IO;
using System.Threading;


using FFXIVClientStructs.FFXIV.Client.UI;

using TerraFX.Interop.DirectX;

using UpscaleBuddy.D3D12;
using UpscaleBuddy.Ffx;
using UpscaleBuddy.FrameGeneration;
using UpscaleBuddy.Ngx;

using Device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace UpscaleBuddy.Game;

/// <summary>
/// Render thread. Runs the generator for the current sizes with the upscaler's inputs of the same frame. When a
/// generator fails, the runner drops it. The runner does not try again until the user disables and enables frame
/// generation again.
/// </summary>
public unsafe class FrameGenerationRunner(UpscaleBuddyConfiguration configuration, DlssPath dlssPath): IDisposable
{
	private Bridge? bridge;
	private IFrameGenerator? generator;
	private uint width, height, maxRenderWidth, maxRenderHeight;
	private bool failed;
	private string? dlssFailure;
	private string? multiFrameFailure;
	private volatile int supportedMultiplier;
	private int skipped;

	// Status while a generator runs, built when the generator is created
	private string runningStatus = "", asyncRunningStatus = "";

	// Only the render thread uses these fields. Each device has one bridge, one calibration and one LUT set.
	private Bridge? asyncBridge;
	private FinishMeasurement? measurement;
	private FinishCalibrationResult? calibration;
	private ColorFilterLuts? luts;
	private AsyncGenerator? asyncGenerator;
	private readonly Lock ticketLock = new();
	private GenerationTicket? pendingTicket;

	// The render thread writes these fields. UpdateMode reads them.
	private volatile bool measured;
	private volatile bool calibrationFailed;
	private volatile bool lutsMissing;
	private volatile bool asyncFailed;

	public string Status { get; private set; } = "Off";

	/// <summary>UpdateMode sets this value. It is null when Async is true.</summary>
	public string? SynchronousReason { get; private set; }

	/// <summary>UpdateMode sets this value.</summary>
	public bool Async { get; private set; }

	/// <summary>
	/// UpdateMode sets this value. While it is true, Generate measures one time, makes no generator and returns false.
	/// </summary>
	public bool Deciding { get; private set; }

	/// <summary>The value is a running average. It is 0 when no async generator exists.</summary>
	public double AsyncQueueMs => this.asyncGenerator?.RecordedMs ?? 0;

	/// <summary>
	/// Main thread. True when the game sleeps 50 ms after each Present. Framework.Tick does this when
	/// UIModule.ShouldLimitFps is true (AFK with FPSDownAFK, or an inactive window with FPSInActive)
	/// </summary>
	public bool Paused
	{
		get
		{
			UIModule* uiModule = UIModule.Instance();
			return uiModule != null && uiModule->ShouldLimitFps();
		}
	}

	/// <summary>Main thread. True when frame generation is on and not paused</summary>
	public bool Enabled => configuration.FrameGeneration && !this.Paused;

	private bool UseDlss => configuration.FrameGenerator == FrameGenerator.Dlss && dlssPath.NvidiaAdapter;

	public int SupportedMultiplier => this.supportedMultiplier;
	public int Multiplier { get; internal set; } = 2;
	internal bool Dynamic => this.UseDlss && configuration.DynamicDlss && this.supportedMultiplier > 2;
	internal int Outputs => this.Dynamic ? Math.Max(1, Math.Min(this.Multiplier, this.supportedMultiplier) - 1) : 1;

	internal FrameGenerationQueue Queue => this.UseDlss ? FrameGenerationQueue.GameThread
		: ResolveQueue(configuration.FrameGenerationQueue, dlssPath.NvidiaAdapter);

	internal static FrameGenerationQueue ResolveQueue(FrameGenerationQueue queue, bool nvidia) =>
		queue == FrameGenerationQueue.Auto && nvidia ? FrameGenerationQueue.GameThread : queue;

	/// <summary>Main thread. Marks this frame as not generated, so the next Generate resets the history</summary>
	public void Skip() => Interlocked.Exchange(ref this.skipped, 1);

	// No render callback runs while frame generation is off.
	internal void OnDisabled()
	{
		this.Async = false;
		this.Deciding = false;
		this.failed = false;
		this.asyncFailed = false;
		this.dlssFailure = null;
		this.multiFrameFailure = null;
		this.supportedMultiplier = 0;
		this.Multiplier = 2;
		if (this.generator != null)
			this.Release("Off");
	}

	/// <summary>Call on the main thread, before the UI pass.</summary>
	public void UpdateMode(bool presenterUsable, bool presenterProbing)
	{
		FrameGenerationQueue queue = this.Queue;
		bool filterOn = UiLayer.ToneParameters().Strength > 0;
		this.Deciding = !this.asyncFailed && Undecided(queue, presenterProbing, presenterUsable, this.measured);
		string? reason = this.Deciding ? null
			: this.asyncFailed ? "async generation failed"
			: AsyncBlocker(queue, presenterUsable, !this.calibrationFailed, !this.lutsMissing, filterOn);
		this.SynchronousReason = reason;
		this.Async = !this.Deciding && reason == null;
	}

	/// <summary>
	/// True when the queue setting allows async generation and the presenter probe has no result. True also when the
	/// presenter is usable and the finish measurement has no result. While the value is true, the runner makes no
	/// generator. So it does not make a synchronous generator and bridge before it knows if async generation applies.
	/// </summary>
	public static bool Undecided(FrameGenerationQueue queue, bool presenterProbing, bool presenterUsable, bool measured) =>
		queue is not (FrameGenerationQueue.Synchronous or FrameGenerationQueue.GameThread) &&
		(presenterProbing || (presenterUsable && !measured));

	public static bool AsyncAllowed(FrameGenerationQueue queue, bool presenterUsable, bool calibrated, bool lutsReady, bool filterOn) =>
		AsyncBlocker(queue, presenterUsable, calibrated, lutsReady, filterOn) == null;

	/// <summary>Returns null when async generation can run.</summary>
	public static string? AsyncBlocker(FrameGenerationQueue queue, bool presenterUsable, bool calibrated, bool lutsReady, bool filterOn)
	{
		if (queue == FrameGenerationQueue.GameThread)
			return "both frames present on the game thread";
		if (queue == FrameGenerationQueue.Synchronous)
			return "set to synchronous";
		if (!presenterUsable)
			return "the presenter thread is unavailable";
		if (!calibrated)
			return "this GPU's rounding differs from the finish pass";
		if (filterOn && !lutsReady)
			return "the colour filter's LUTs did not load";
		return null;
	}

	/// <summary>
	/// Writes the intermediates in display order. A fallback can return fewer than requested.
	/// </summary>
	public int GenerateBatch(ID3D11DeviceContext* context, KernelTexture* scene, ReadOnlySpan<nint> outputs)
	{
#if DEBUG
		using PerfLog.Scope perf = PerfLog.Measure(PerfLog.Probe.FrameGenerationSync);
#endif
		if (outputs.IsEmpty || !this.TakeInputs(scene, out FrameInputs inputs))
			return 0;

		this.ReleaseAsyncGenerator();
		try
		{
			if (this.Deciding)
			{
				this.Measure(context);
				this.Status = "Starting";
				return 0;
			}

			if (this.UseDlss && this.dlssFailure == null)
			{
				try
				{
					return this.GenerateDlss(context, scene, inputs, outputs);
				}
				catch (Exception e) when (this.bridge is { DeviceLost: false })
				{
					this.dlssFailure = e.Message;
					Service.PluginLog.Warning(e, "DLSS frame generation failed, switching to FSR");
					this.Release(null);
				}
			}

			this.Fit(context, scene->ActualWidth, scene->ActualHeight, inputs, false);
			this.generator!.Generate(context, inputs, (ID3D11Texture2D*)outputs[0]);

			this.Status = this.runningStatus;
			return 1;
		}
		catch (Exception e)
		{
			this.Fail(e);
			return 0;
		}
	}

	private int GenerateDlss(ID3D11DeviceContext* context, KernelTexture* scene, in FrameInputs inputs, ReadOnlySpan<nint> outputs)
	{
		this.Fit(context, scene->ActualWidth, scene->ActualHeight, inputs, true);
		int count = Math.Min(outputs.Length, this.Outputs);
		try
		{
			((DlssFrameGenerator)this.generator!).GenerateBatch(context, inputs, outputs[..count]);
		}
		catch (Exception e) when (count > 1 && this.bridge is { DeviceLost: false })
		{
			this.multiFrameFailure = e.Message;
			Service.PluginLog.Warning(e, "Multi-frame generation failed, retrying at 2x");
			this.Release(null);
			this.Fit(context, scene->ActualWidth, scene->ActualHeight, inputs, true);
			this.generator!.Generate(context, inputs, (ID3D11Texture2D*)outputs[0]);
			count = 1;
		}

		this.Status = this.multiFrameFailure == null ? $"On, {this.generator!.Name}, {count + 1}x"
			: $"On, DLSS 2x. Multi-frame generation unavailable: {this.multiFrameFailure}";
		return count;
	}

	/// <summary>Returns null when nothing was queued. TakeTicket returns the ticket.</summary>
	public GenerationTicket? Submit(ID3D11DeviceContext* context, KernelTexture* scene, KernelTexture* ui, bool uiDrawn, in FinishConstants finish,
		int lutIndex)
	{
#if DEBUG
		using PerfLog.Scope perf = PerfLog.Measure(PerfLog.Probe.FrameGenerationSubmit);
#endif
		if (!this.TakeInputs(scene, out FrameInputs inputs))
			return null;

		this.Release(null);
		try
		{
			if (!this.FitAsync(context, scene->ActualWidth, scene->ActualHeight, inputs))
				return null;
		}
		catch (Exception e)
		{
			this.asyncFailed = true;
			this.ReleaseAsyncGenerator();
			this.Status = "Async generation did not start, synchronous from now on";
			Service.PluginLog.Error(e, "Async frame generation did not start, frame generation stays synchronous");
			return null;
		}

		try
		{
			AsyncGenerator generator = this.asyncGenerator!;
			GenerationTicket? ticket = generator.Submit(context, inputs, (ID3D11Texture2D*)ui->D3D11Texture2D, uiDrawn, finish, lutIndex);
			if (generator.Failed || generator.DeviceLost)
			{
				if (ticket is { } unused)
					unused.Owner.Release(unused);
				this.asyncFailed = true;
				this.Status = "Async generation failed, synchronous from now on";
				Service.PluginLog.Error(generator.Failure, generator.DeviceLost ? "The D3D12 device was removed" : "Async frame generation failed");
				return null;
			}

			lock (this.ticketLock)
			{
				if (this.pendingTicket is { } untaken)
					untaken.Owner.Release(untaken);
				this.pendingTicket = ticket;
			}

			this.Status = this.asyncRunningStatus;
			return ticket;
		}
		catch (Exception e)
		{
			this.Fail(e);
			return null;
		}
	}

	/// <summary>Call on the main thread, at Present. The caller releases the ticket.</summary>
	public GenerationTicket? TakeTicket()
	{
		lock (this.ticketLock)
		{
			GenerationTicket? ticket = this.pendingTicket;
			this.pendingTicket = null;
			return ticket;
		}
	}

	private bool TakeInputs(KernelTexture* scene, out FrameInputs inputs)
	{
		if (!configuration.FrameGeneration)
		{
			this.OnDisabled();
			this.ReleaseAsync();
			inputs = default;
			return false;
		}

		if (!dlssPath.TakeFrame(out inputs) || inputs.Depth == null || inputs.MotionVectors == null)
		{
			this.Skip();
			this.Status =
				"Waiting for the upscaler. Set the game's upscaling to AMD FSR, or to NVIDIA DLSS with the DLSS entry selected above.";
			return false;
		}

		if (this.failed)
			return false;

		inputs.Scene = (ID3D11Texture2D*)scene->D3D11Texture2D;
		inputs.Reset |= Interlocked.Exchange(ref this.skipped, 0) != 0;
		return true;
	}

	private void Fail(Exception e)
	{
		this.failed = true;
		this.Release($"Frame generation did not start: {e.Message}");
		this.ReleaseAsyncGenerator();
		Service.PluginLog.Error(e, "Frame generation failed, repeating frames until it's turned off and on again");
	}

	private void Fit(ID3D11DeviceContext* context, uint sceneWidth, uint sceneHeight, in FrameInputs inputs, bool dlss)
	{
		D3D11_TEXTURE2D_DESC depth = Dx.GetDesc(inputs.Depth);
		if (this.generator != null && (this.generator is DlssFrameGenerator) == dlss && sceneWidth == this.width && sceneHeight == this.height &&
		    depth.Width == this.maxRenderWidth && depth.Height == this.maxRenderHeight)
			return;

		this.Release("Starting");
		ID3D11Device* device;
		context->GetDevice(&device);
		try
		{
			this.bridge = new Bridge(device);
			this.generator = dlss
				? new DlssFrameGenerator(this.bridge, context, sceneWidth, sceneHeight, depth.Width, depth.Height,
					Service.PluginInterface.AssemblyLocation.DirectoryName!, Path.Combine(Service.PluginInterface.ConfigDirectory.FullName, "NGX"))
				: new FfxFrameGenerator(this.bridge, sceneWidth, sceneHeight, depth.Width, depth.Height, inputs.InfiniteFar);
			this.supportedMultiplier = this.generator is DlssFrameGenerator nvidia
				? this.multiFrameFailure == null ? nvidia.MaximumMultiplier : 2
				: 0;
			this.runningStatus = this.dlssFailure == null
				? $"On, {this.generator.Name}"
				: $"On, {this.generator.Name}. DLSS unavailable: {this.dlssFailure}";
			this.width = sceneWidth;
			this.height = sceneHeight;
			this.maxRenderWidth = depth.Width;
			this.maxRenderHeight = depth.Height;
		}
		finally
		{
			device->Release();
		}
	}

	/// <summary>Returns false when async generation can't run.</summary>
	private bool FitAsync(ID3D11DeviceContext* context, uint sceneWidth, uint sceneHeight, in FrameInputs inputs)
	{
		D3D11_TEXTURE2D_DESC depth = Dx.GetDesc(inputs.Depth);
		if (this.asyncGenerator != null && sceneWidth == this.width && sceneHeight == this.height &&
		    depth.Width == this.maxRenderWidth && depth.Height == this.maxRenderHeight)
			return true;

		this.ReleaseAsyncGenerator();
		this.Status = "Starting";
		ID3D11Device* device;
		context->GetDevice(&device);
		try
		{
			if (this.measurement == null)
				return false;

			this.asyncBridge ??= new Bridge(device, QueueKind.Compute);
			this.calibration ??= FinishCalibration.CreateResources(this.measurement, this.asyncBridge.Device12, this.asyncBridge.Queue);
			if (this.luts == null)
			{
				this.luts = new ColorFilterLuts(this.asyncBridge.Device12, this.asyncBridge.Queue, path => Service.DataManager.GetFile(path)?.Data);
				this.lutsMissing = !this.luts.Loaded;
				if (this.lutsMissing)
					Service.PluginLog.Warning("The colour filter's LUTs did not load, frame generation stays synchronous with the colour filter on");
			}

			this.asyncGenerator = new AsyncGenerator(this.asyncBridge, this.calibration, this.luts, sceneWidth, sceneHeight, depth.Width, depth.Height,
				inputs.InfiniteFar);
			this.asyncRunningStatus = $"On, {this.asyncGenerator.Name}, async on the compute queue";
			this.width = sceneWidth;
			this.height = sceneHeight;
			this.maxRenderWidth = depth.Width;
			this.maxRenderHeight = depth.Height;
			return true;
		}
		finally
		{
			device->Release();
		}
	}

	/// <summary>
	/// Measures the UI blend and the render target conversion of this device, one time for each start of frame
	/// generation. Makes no D3D12 object.
	/// </summary>
	private void Measure(ID3D11DeviceContext* context)
	{
		if (this.measured)
			return;

		ID3D11Device* device;
		context->GetDevice(&device);
		try
		{
			this.measurement = FinishCalibration.Measure(device, context, out string reason);
			this.calibrationFailed = this.measurement == null;
			if (this.calibrationFailed)
				Service.PluginLog.Warning($"Async frame generation is off: {reason}");
		}
		finally
		{
			device->Release();
		}

		this.measured = true;
	}

	private void Release(string? status)
	{
		this.supportedMultiplier = 0;
		this.generator?.Dispose();
		this.generator = null;
		this.bridge?.Dispose();
		this.bridge = null;
		if (status != null)
			this.Status = status;
	}

	/// <summary>Call on the render thread. Blocks until Release for every ticket, for a maximum of 1 s.</summary>
	private void ReleaseAsyncGenerator()
	{
		if (this.asyncGenerator == null)
			return;

		lock (this.ticketLock)
		{
			if (this.pendingTicket is { } untaken)
				untaken.Owner.Release(untaken);
			this.pendingTicket = null;
		}

		this.asyncGenerator.Dispose();
		this.asyncGenerator = null;
	}

	private void ReleaseAsync()
	{
		this.ReleaseAsyncGenerator();
		this.luts?.Dispose();
		this.luts = null;
		this.calibration?.Dispose();
		this.calibration = null;
		this.measurement = null;
		this.measured = false;
		this.asyncBridge?.Dispose();
		this.asyncBridge = null;
	}

	/// <summary>After the render thread is done with it (UiLayer.Stop, then the plugin's wait)</summary>
	public void Dispose()
	{
		this.Release("Off");
		this.ReleaseAsync();
		GC.SuppressFinalize(this);
	}
}
