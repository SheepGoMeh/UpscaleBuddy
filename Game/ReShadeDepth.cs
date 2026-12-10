using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

using TerraFX.Interop.DirectX;

using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;

namespace UpscaleBuddy.Game;

/// <summary>Binds a copy of the game depth's render sub-rect, at the output size, to ReShade's DEPTH</summary>
public unsafe class ReShadeDepth : IDisposable
{
	// effect_runtime vtable slots. They are the same in ReShade 6.0 (API version 10) to 6.8
	private const int EnumerateTextureVariablesSlot = 36;
	private const int GetTextureBindingSlot = 45;
	private const int UpdateTextureBindingsSlot = 46;

	private static readonly long StaleTicks = Stopwatch.Frequency / 4;
	private static readonly long SearchIntervalTicks = Stopwatch.Frequency;
	private static readonly byte[] DepthSemantic = "DEPTH\0"u8.ToArray();

	private readonly Action<Exception> onFailure;
	private volatile bool stopped;

	// Render thread
	private ID3D11Device* device;
	private ID3D11ComputeShader* shader;
	private ID3D11Buffer* constants;
	private ID3D11Texture2D* source;
	private ID3D11ShaderResourceView* sourceView;
	private bool failed;

	// The render thread writes these. The effects thread reads them
	private volatile Target? current;
	private volatile SourceShape? shape;
	private long lastStretch;
	private readonly ConcurrentQueue<Target> retired = new();

	// Effects thread
	private nint appliedRuntime;
	private nint depthVariable;
	private long nextSearch;
	private nint engineView, engineViewSrgb;
	private SourceShape? engineShape;
	private bool engineMatches;

	public ReShadeDepth(Action<Exception> onFailure) => this.onFailure = onFailure;

	/// <summary>True while ReShade has the runtime of the game window</summary>
	public bool Enabled { get; set; }

	/// <summary>Framework thread, before the unload waits for the render thread</summary>
	public void Stop() => this.stopped = true;

	private sealed record SourceShape(uint Width, uint Height, DXGI_FORMAT Format);

	private struct Constants
	{
		public float ScaleX, ScaleY;
		public uint OutputWidth, OutputHeight;
	}

	private sealed class Target : IDisposable
	{
		public ID3D11Texture2D* Texture;
		public ID3D11ShaderResourceView* View;
		public ID3D11UnorderedAccessView* Uav;
		public uint Width, Height;

		public void Dispose()
		{
			Dx.Release(this.Uav);
			Dx.Release(this.View);
			Dx.Release(this.Texture);
			this.Uav = null;
			this.View = null;
			this.Texture = null;
		}
	}

	/// <summary>Render thread, after the upscale</summary>
	public void Stretch(ID3D11DeviceContext* context, ID3D11Texture2D* depth, uint renderWidth, uint renderHeight, uint outputWidth,
		uint outputHeight)
	{
		if (!this.Enabled || this.stopped || this.failed || depth == null || renderWidth == 0 || renderHeight == 0 || outputWidth == 0 || outputHeight == 0)
			return;

		try
		{
			if (this.device == null)
			{
				ID3D11Device* created;
				context->GetDevice(&created);
				this.device = created;
				this.shader = Dx.CreateComputeShader(created, "Shaders.depth_stretch.cso");
				this.constants = Dx.CreateConstantBuffer(created, (uint)sizeof(Constants));
			}

			Target target = this.Fit(outputWidth, outputHeight);

			// The view keeps the texture alive. Thus a new depth texture cannot get this address
			if (depth != this.source)
			{
				Dx.Release(this.sourceView);
				this.sourceView = null;
				this.source = depth;
				D3D11_TEXTURE2D_DESC desc = Dx.GetDesc(depth);
				this.sourceView = Dx.CreateSrv(this.device, depth, Dx.ReadableFormat(desc.Format));
				this.shape = new SourceShape(desc.Width, desc.Height, desc.Format);
			}

			Dx.Upload(context, this.constants, new Constants
			{
				ScaleX = renderWidth / (float)outputWidth, ScaleY = renderHeight / (float)outputHeight, OutputWidth = outputWidth,
				OutputHeight = outputHeight,
			});

			ID3D11ShaderResourceView* srv = this.sourceView;
			ID3D11UnorderedAccessView* uav = target.Uav;
			ID3D11Buffer* buffer = this.constants;
			ID3D11ShaderResourceView* noSrv = null;
			ID3D11UnorderedAccessView* noUav = null;
			ID3D11Buffer* noBuffer = null;
			context->CSSetShaderResources(0, 1, &srv);
			context->CSSetUnorderedAccessViews(0, 1, &uav, null);
			context->CSSetConstantBuffers(0, 1, &buffer);
			context->CSSetShader(this.shader, null, 0);
			context->Dispatch((outputWidth + 7) / 8, (outputHeight + 7) / 8, 1);
			context->CSSetUnorderedAccessViews(0, 1, &noUav, null);
			context->CSSetShaderResources(0, 1, &noSrv);
			context->CSSetConstantBuffers(0, 1, &noBuffer);
			context->CSSetShader(null, null, 0);
			Volatile.Write(ref this.lastStretch, Stopwatch.GetTimestamp());
		}
		catch (Exception e)
		{
			this.failed = true;
			this.onFailure(e);
		}
	}

	/// <summary>Render thread. A replaced target stays alive until Apply, because DEPTH can still hold its view</summary>
	private Target Fit(uint width, uint height)
	{
		Target? target = this.current;
		if (target != null && target.Width == width && target.Height == height)
			return target;

		Target created = new() { Width = width, Height = height };
		try
		{
			created.Texture = Dx.CreateTexture(this.device, width, height, DXGI_FORMAT_R32_FLOAT, 1, Dx.BindShaderResourceAndUav);
			created.View = Dx.CreateSrv(this.device, created.Texture);
			created.Uav = Dx.CreateUav(this.device, created.Texture, DXGI_FORMAT_R32_FLOAT);
		}
		catch
		{
			created.Dispose();
			throw;
		}

		if (target != null)
			this.retired.Enqueue(target);
		this.current = created;
		return created;
	}

	/// <summary>
	/// Effects thread, in reshade_begin_effects after the handler of generic depth. Replaces only a binding whose texture
	/// has the size and format of the game depth
	/// </summary>
	public void Apply(nint runtime)
	{
		if (runtime != this.appliedRuntime)
		{
			this.appliedRuntime = runtime;
			this.ForgetVariables();
			this.engineView = this.engineViewSrgb = 0;
			this.engineShape = null;
			this.engineMatches = false;
		}

		Target? target = this.current;
		SourceShape? sourceShape = this.shape;
		nint variable = this.DepthVariable(runtime, sourceShape);
		if (variable == 0)
			return;

		nint bound, boundSrgb;
		((delegate* unmanaged<nint, nint, nint*, nint*, void>)(*(nint**)runtime)[GetTextureBindingSlot])(runtime, variable, &bound, &boundSrgb);
		if (!this.IsOurs(bound))
		{
			if (bound != this.engineView || sourceShape != this.engineShape)
			{
				this.engineMatches = bound != 0 && sourceShape != null && Shape(bound) == sourceShape;
				this.engineShape = sourceShape;
			}

			this.engineView = bound;
			this.engineViewSrgb = boundSrgb;
		}

		bool fresh = target != null && Stopwatch.GetTimestamp() - Volatile.Read(ref this.lastStretch) < StaleTicks;
		bool replace = fresh && this.engineMatches;
		nint wanted = replace ? (nint)target!.View : this.engineView;
		nint wantedSrgb = replace ? (nint)target!.View : this.engineViewSrgb;
		if (bound != wanted)
			UpdateBinding(runtime, wanted, wantedSrgb);

		// No retired target is bound to DEPTH here
		while (this.retired.TryDequeue(out Target? old))
			old.Dispose();
	}

	/// <summary>Effects thread, in reshade_reloaded_effects. A reload makes the texture variable handles invalid</summary>
	public void ForgetVariables()
	{
		this.depthVariable = 0;
		this.nextSearch = 0;
	}

	/// <summary>Effects thread, or before Dispose when no thread renders effects</summary>
	public void Restore(nint runtime)
	{
		if (runtime == 0 || runtime != this.appliedRuntime || this.depthVariable == 0)
			return;

		nint bound, boundSrgb;
		((delegate* unmanaged<nint, nint, nint*, nint*, void>)(*(nint**)runtime)[GetTextureBindingSlot])(runtime, this.depthVariable, &bound, &boundSrgb);
		if (this.IsOurs(bound))
			UpdateBinding(runtime, this.engineView, this.engineViewSrgb);
	}

	private bool IsOurs(nint view)
	{
		if (view == 0)
			return false;
		if (this.current is { } target && (nint)target.View == view)
			return true;

		foreach (Target old in this.retired)
		{
			if ((nint)old.View == view)
				return true;
		}

		return false;
	}

	private static void UpdateBinding(nint runtime, nint view, nint viewSrgb)
	{
		fixed (byte* semantic = DepthSemantic)
			((delegate* unmanaged<nint, byte*, nint, nint, void>)(*(nint**)runtime)[UpdateTextureBindingsSlot])(runtime, semantic, view, viewSrgb);
	}

	/// <summary>No variable has a binding before generic depth selects a depth buffer</summary>
	private nint DepthVariable(nint runtime, SourceShape? sourceShape)
	{
		if (this.depthVariable != 0 || sourceShape == null)
			return this.depthVariable;

		long now = Stopwatch.GetTimestamp();
		if (now < this.nextSearch)
			return 0;
		this.nextSearch = now + SearchIntervalTicks;

		Search search = new(this, sourceShape);
		GCHandle handle = GCHandle.Alloc(search);
		try
		{
			((delegate* unmanaged<nint, byte*, delegate* unmanaged<nint, nint, nint, void>, nint, void>)(*(nint**)runtime)[EnumerateTextureVariablesSlot])(
				runtime, null, &OnTextureVariable, GCHandle.ToIntPtr(handle));
		}
		finally
		{
			handle.Free();
		}

		this.depthVariable = search.Found;
		return search.Found;
	}

	private sealed class Search(ReShadeDepth owner, SourceShape shape)
	{
		public readonly ReShadeDepth Owner = owner;
		public readonly SourceShape Shape = shape;
		public nint Found;
	}

	[UnmanagedCallersOnly]
	private static void OnTextureVariable(nint runtime, nint variable, nint userData)
	{
		Search search = (Search)GCHandle.FromIntPtr(userData).Target!;
		if (search.Found != 0)
			return;

		nint bound, boundSrgb;
		((delegate* unmanaged<nint, nint, nint*, nint*, void>)(*(nint**)runtime)[GetTextureBindingSlot])(runtime, variable, &bound, &boundSrgb);
		if (bound != 0 && (search.Owner.IsOurs(bound) || Shape(bound) == search.Shape))
			search.Found = variable;
	}

	/// <returns>Null for a texture that is not depth-stencil, D24S8 or D32S8. No effect texture is one of these</returns>
	private static SourceShape? Shape(nint view)
	{
		ID3D11Resource* resource;
		((ID3D11View*)view)->GetResource(&resource);
		ID3D11Texture2D* texture;
		bool isTexture = resource->QueryInterface(__uuidof<ID3D11Texture2D>(), (void**)&texture) >= 0;
		resource->Release();
		if (!isTexture)
			return null;

		D3D11_TEXTURE2D_DESC desc = Dx.GetDesc(texture);
		texture->Release();
		return (desc.BindFlags & (uint)D3D11_BIND_DEPTH_STENCIL) != 0 || desc.Format is DXGI_FORMAT_R24G8_TYPELESS or DXGI_FORMAT_R32G8X24_TYPELESS
			? new SourceShape(desc.Width, desc.Height, desc.Format)
			: null;
	}

	/// <summary>Framework thread, after Restore and after the render thread stops calling Stretch</summary>
	public void Dispose()
	{
		this.current?.Dispose();
		this.current = null;
		while (this.retired.TryDequeue(out Target? old))
			old.Dispose();
		Dx.Release(this.sourceView);
		Dx.Release(this.constants);
		Dx.Release(this.shader);
		Dx.Release(this.device);
		this.sourceView = null;
		this.constants = null;
		this.shader = null;
		this.device = null;
		GC.SuppressFinalize(this);
	}
}
