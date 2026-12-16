using System;
using System.IO;

using TerraFX.Interop.DirectX;

using UpscaleBuddy.D3D12;
using UpscaleBuddy.FrameGeneration;

using static TerraFX.Interop.DirectX.D3D12_HEAP_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_HEAP_TYPE;
using static TerraFX.Interop.DirectX.D3D12_PREDICATION_OP;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;

namespace UpscaleBuddy.Ngx;

public sealed unsafe class DlssFrameGenerator: IFrameGenerator
{
	private readonly Bridge bridge;
	private readonly GenerationTextures textures;
	private readonly NgxDevice ngx;
	private readonly FrameCamera[] camera = GC.AllocateArray<FrameCamera>(1, pinned: true);
	private readonly ID3D12Resource* skip, predicate;
	private bool skipped, disposed;

	/// <summary>The arguments of the create recording</summary>
	private struct CreateState
	{
		public DlssFrameGenerator Generator;
		public ID3D12Resource* Zero;
	}

	public DlssFrameGenerator(Bridge bridge, ID3D11DeviceContext* context, uint width, uint height, uint maxWidth, uint maxHeight,
		string directory, string cache)
	{
		this.bridge = bridge;
		this.textures = new GenerationTextures(bridge, width, height);
		ID3D12Resource* zero = null;
		try
		{
			if (!File.Exists(Path.Combine(directory, "nvngx_dlssg.dll")))
				throw new FileNotFoundException("nvngx_dlssg.dll is missing");

			this.ngx = new NgxDevice(bridge.Device12, directory, cache);
			this.skip = Buffer(bridge.Device12, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
			this.predicate = Buffer(bridge.Device12, D3D12_RESOURCE_STATE_COPY_DEST);
			zero = Upload.Buffer(bridge.Device12, new byte[8]);
			this.ngx.Parameters->SetUInt("CreationNodeMask", 1);
			this.ngx.Parameters->SetUInt("VisibilityNodeMask", 1);
			this.ngx.Parameters->SetUInt("Width", width);
			this.ngx.Parameters->SetUInt("Height", height);
			this.ngx.Parameters->SetUInt("DLSSG.BackbufferFormat", (uint)DXGI_FORMAT_B8G8R8A8_UNORM);
			this.ngx.Parameters->SetUInt("DLSSG.InternalWidth", maxWidth);
			this.ngx.Parameters->SetUInt("DLSSG.InternalHeight", maxHeight);
			this.ngx.Parameters->SetUInt("DLSSG.DynamicResolution", 1);
			CreateState state = new() { Generator = this, Zero = zero };
			bridge.Execute(context, state, static (ID3D12GraphicsCommandList* list, in CreateState s) =>
			{
				list->CopyBufferRegion(s.Generator.predicate, 0, s.Zero, 0, 8);
				s.Generator.ngx.Create(list);
			}, false);
			bridge.WaitIdle();
		}
		catch
		{
			this.Dispose();
			throw;
		}
		finally
		{
			Dx.Release(zero);
		}
	}

	private static ID3D12Resource* Buffer(ID3D12Device* device, D3D12_RESOURCE_STATES initial)
	{
		D3D12_HEAP_PROPERTIES heap = new(D3D12_HEAP_TYPE_DEFAULT);
		var desc = D3D12_RESOURCE_DESC.Buffer(8);
		if (initial == D3D12_RESOURCE_STATE_UNORDERED_ACCESS)
			desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
		ID3D12Resource* resource;
		ThrowIfFailed(device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, initial, null,
			__uuidof<ID3D12Resource>(), (void**)&resource));
		return resource;
	}

	public int MaximumMultiplier => this.ngx.MaximumMultiplier;
	public string Name => "DLSS frame generation (NVIDIA)";

	public void Generate(ID3D11DeviceContext* context, in FrameInputs inputs, ID3D11Texture2D* output) =>
		this.GenerateBatch(context, inputs, [(nint)output]);

	public void GenerateBatch(ID3D11DeviceContext* context, in FrameInputs inputs, ReadOnlySpan<nint> outputs)
	{
		if (outputs.Length < 1 || outputs.Length >= this.MaximumMultiplier)
			throw new ArgumentOutOfRangeException(nameof(outputs));

		// The camera can be missing on the title screen.
		if (!(inputs.CameraNear > 0 && (inputs.InfiniteFar || inputs.CameraFar > inputs.CameraNear) &&
			inputs.CameraFovY is > 0 and < MathF.PI && inputs.CameraRight.LengthSquared() > 0 &&
			inputs.CameraUp.LengthSquared() > 0 && inputs.CameraForward.LengthSquared() > 0))
		{
			foreach (nint output in outputs)
				context->CopyResource((ID3D11Resource*)output, (ID3D11Resource*)inputs.Scene);
			this.skipped = true;
			return;
		}

		this.textures.Generate(this, context, inputs, outputs);
	}

	public void Record(ID3D12GraphicsCommandList* list, in FrameInputs inputs, in GenerationResources resources, bool reset, ulong frameId)
	{
		if (inputs.RenderWidth == 0 || inputs.RenderHeight == 0 ||
			inputs.RenderWidth > Math.Min(resources.Depth.Width, resources.MotionVectors.Width) ||
			inputs.RenderHeight > Math.Min(resources.Depth.Height, resources.MotionVectors.Height))
			throw new InvalidOperationException("Invalid DLSSG input size");

		bool cut = reset || this.skipped;
		if (resources.Index == 1)
			this.SetInputs(inputs, resources, cut);

		var scene = resources.Scene.Resource;
		var depth = resources.Depth.Resource;
		var motion = resources.MotionVectors.Resource;
		var output = resources.Output.Resource;
		this.ngx.Parameters->SetUInt("DLSSG.MultiFrameCount", (uint)resources.Count);
		this.ngx.Parameters->SetUInt("DLSSG.MultiFrameIndex", (uint)resources.Index);
		this.ngx.Parameters->SetResource("DLSSG.OutputInterpolated", output);

		const D3D12_RESOURCE_STATES common = D3D12_RESOURCE_STATE_COMMON, srv = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
			uav = D3D12_RESOURCE_STATE_UNORDERED_ACCESS, src = D3D12_RESOURCE_STATE_COPY_SOURCE,
			dst = D3D12_RESOURCE_STATE_COPY_DEST, pred = D3D12_RESOURCE_STATE_PREDICATION;

		Transition(list, scene, common, srv);
		Transition(list, motion, common, srv);
		Transition(list, depth, common, srv);
		Transition(list, output, common, uav);
		this.ngx.Evaluate(list, frameId);

		// Copy the real scene on cuts. NGX only writes one byte.
		Transition(list, this.skip, uav, src);
		list->CopyBufferRegion(this.predicate, 0, this.skip, 0, 1);
		Transition(list, this.skip, src, uav);
		Transition(list, this.predicate, dst, pred);
		Transition(list, scene, srv, src);
		Transition(list, output, uav, dst);
		list->SetPredication(this.predicate, 0, D3D12_PREDICATION_OP_EQUAL_ZERO);
		list->CopyResource(output, scene);
		list->SetPredication(null, 0, D3D12_PREDICATION_OP_EQUAL_ZERO);
		Transition(list, this.predicate, pred, dst);
		Transition(list, scene, src, common);
		Transition(list, output, dst, common);
		Transition(list, motion, srv, common);
		Transition(list, depth, srv, common);
		if (resources.Index == resources.Count)
			this.skipped = false;
	}

	private void SetInputs(in FrameInputs f, in GenerationResources r, bool reset)
	{
		float aspect = (float)r.Scene.Width / r.Scene.Height;
		this.camera[0].Update(f, aspect, reset);
		this.camera[0].Bind(this.ngx);
		NgxParameter* p = this.ngx.Parameters;
		p->SetResource("DLSSG.Backbuffer", r.Scene.Resource);
		p->SetResource("DLSSG.Depth", r.Depth.Resource);
		p->SetResource("DLSSG.MVecs", r.MotionVectors.Resource);
		p->SetResource("DLSSG.OutputDisableInterpolation", this.skip);
		p->SetUInt("DLSSG.InputBackbufferSubrectWidth", r.Scene.Width);
		p->SetUInt("DLSSG.InputBackbufferSubrectHeight", r.Scene.Height);
		p->SetUInt("DLSSG.OutputInterpolatedSubrectWidth", r.Output.Width);
		p->SetUInt("DLSSG.OutputInterpolatedSubrectHeight", r.Output.Height);
		p->SetUInt("DLSSG.DepthSubrectWidth", f.RenderWidth);
		p->SetUInt("DLSSG.DepthSubrectHeight", f.RenderHeight);
		p->SetUInt("DLSSG.MVecsSubrectWidth", f.RenderWidth);
		p->SetUInt("DLSSG.MVecsSubrectHeight", f.RenderHeight);
		p->SetUInt("DLSSG.DepthInverted", 1);
		p->SetUInt("DLSSG.CameraMotionIncluded", 1);
		p->SetUInt("DLSSG.Reset", reset ? 1u : 0u);
		p->SetFloat("DLSSG.JitterOffsetX", f.JitterX);
		p->SetFloat("DLSSG.JitterOffsetY", f.JitterY);
		p->SetFloat("DLSSG.MvecScaleX", f.MotionVectorScaleX);
		p->SetFloat("DLSSG.MvecScaleY", f.MotionVectorScaleY);
		p->SetFloat("DLSSG.MvecInvalidValue", -float.MaxValue);
		p->SetFloat("DLSSG.MinRelativeLinearDepthObjectSeparation", 40);
		p->SetFloat("FrameTimeDeltaInMsec", f.FrameTimeMs);
		p->SetFloat("DLSSG.CameraNear", f.CameraNear);
		p->SetFloat("DLSSG.CameraFar", f.InfiniteFar ? float.MaxValue : f.CameraFar);
		p->SetFloat("DLSSG.CameraFOV", f.CameraFovY);
		p->SetFloat("DLSSG.CameraAspectRatio", aspect);
		p->SetFloat("DLSSG.CameraPosX", f.CameraPosition.X);
		p->SetFloat("DLSSG.CameraPosY", f.CameraPosition.Y);
		p->SetFloat("DLSSG.CameraPosZ", f.CameraPosition.Z);
		p->SetFloat("DLSSG.CameraRightX", f.CameraRight.X);
		p->SetFloat("DLSSG.CameraRightY", f.CameraRight.Y);
		p->SetFloat("DLSSG.CameraRightZ", f.CameraRight.Z);
		p->SetFloat("DLSSG.CameraUpX", f.CameraUp.X);
		p->SetFloat("DLSSG.CameraUpY", f.CameraUp.Y);
		p->SetFloat("DLSSG.CameraUpZ", f.CameraUp.Z);
		p->SetFloat("DLSSG.CameraFwdX", f.CameraForward.X);
		p->SetFloat("DLSSG.CameraFwdY", f.CameraForward.Y);
		p->SetFloat("DLSSG.CameraFwdZ", f.CameraForward.Z);
	}

	private static void Transition(ID3D12GraphicsCommandList* list, ID3D12Resource* resource,
		D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
	{
		var barrier = D3D12_RESOURCE_BARRIER.InitTransition(resource, before, after);
		list->ResourceBarrier(1, &barrier);
	}

	public void Dispose()
	{
		if (this.disposed)
			return;
		this.disposed = true;
		this.bridge.WaitIdle();
		this.ngx?.Dispose();
		Dx.Release(this.skip);
		Dx.Release(this.predicate);
		this.textures.Dispose();
	}
}
