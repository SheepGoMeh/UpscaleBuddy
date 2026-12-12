using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

using TerraFX.Interop.DirectX;

using UpscaleBuddy.D3D12;
using UpscaleBuddy.FrameGeneration;

namespace UpscaleBuddy.Ngx;

public sealed unsafe class DlssFrameGenerator: IFrameGenerator
{
	[StructLayout(LayoutKind.Sequential)]
	private struct Frame
	{
		public uint Width, Height, Reset, InfiniteFar;
		public float JitterX, JitterY, ScaleX, ScaleY, FrameMs, NearPlane, FarPlane, Fov;
		public Vector3 Position, Right, Up, Forward;
		public uint Count, Index;
	}

	private readonly Bridge bridge;
	private readonly GenerationTextures textures;
	private readonly delegate* unmanaged<nint, void> close;
	private readonly delegate* unmanaged<nint, ID3D12GraphicsCommandList*, ID3D12Resource*, ID3D12Resource*, ID3D12Resource*, ID3D12Resource*, ulong, Frame*, uint> evaluate;
	private nint library, generator;
	private bool skipped;

	public DlssFrameGenerator(Bridge bridge, ID3D11DeviceContext* context, uint width, uint height, uint maxWidth, uint maxHeight,
		string directory, string cache)
	{
		this.bridge = bridge;
		this.textures = new GenerationTextures(bridge, width, height);
		try
		{
			if (!File.Exists(Path.Combine(directory, "nvngx_dlssg.dll")))
				throw new FileNotFoundException("nvngx_dlssg.dll is missing");

			this.library = NativeLibrary.Load(Path.Combine(directory, "UpscaleBuddy.Dlssg.dll"));
			nint Export(string name) => NativeLibrary.GetExport(this.library, name);
			var open = (delegate* unmanaged<nint*, ID3D12Device*, char*, char*, uint>)Export("Open");
			var create = (delegate* unmanaged<nint, ID3D12GraphicsCommandList*, uint, uint, uint, uint, uint>)Export("Create");
			var maximumGenerated = (delegate* unmanaged<nint, uint>)Export("MaximumGenerated");
			this.close = (delegate* unmanaged<nint, void>)Export("Close");
			this.evaluate = (delegate* unmanaged<nint, ID3D12GraphicsCommandList*, ID3D12Resource*, ID3D12Resource*, ID3D12Resource*, ID3D12Resource*, ulong, Frame*, uint>)Export("EvaluateFrame");

			Directory.CreateDirectory(cache);
			fixed (char* path = directory, data = cache)
			fixed (nint* handle = &this.generator)
				Check(open(handle, bridge.Device12, path, data), "NGX initialization");

			this.MaximumMultiplier = 1 + (int)Math.Clamp(maximumGenerated(this.generator), 1u, 5u);
			bridge.Execute(context, list => Check(create(this.generator, list, width, height, maxWidth, maxHeight), "DLSSG creation"), false);
			bridge.WaitIdle();
		}
		catch
		{
			this.Dispose();
			throw;
		}
	}

	public int MaximumMultiplier { get; }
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

		Frame frame = new()
		{
			Width = inputs.RenderWidth, Height = inputs.RenderHeight,
			Reset = reset || this.skipped ? 1u : 0u, InfiniteFar = inputs.InfiniteFar ? 1u : 0u,
			JitterX = inputs.JitterX, JitterY = inputs.JitterY,
			ScaleX = inputs.MotionVectorScaleX, ScaleY = inputs.MotionVectorScaleY, FrameMs = inputs.FrameTimeMs,
			NearPlane = inputs.CameraNear, FarPlane = inputs.CameraFar, Fov = inputs.CameraFovY,
			Position = inputs.CameraPosition, Right = inputs.CameraRight, Up = inputs.CameraUp, Forward = inputs.CameraForward,
			Count = (uint)resources.Count, Index = (uint)resources.Index,
		};
		Check(this.evaluate(this.generator, list, resources.Scene.Resource, resources.Depth.Resource, resources.MotionVectors.Resource,
			resources.Output.Resource, frameId, &frame), "DLSSG evaluation");
		if (resources.Index == resources.Count)
			this.skipped = false;
	}

	private static void Check(uint result, string operation)
	{
		if (result == 0xBAD00001)
			throw new NotSupportedException("NGX reports DLSS frame generation is unavailable");
		if (result != 0)
			throw new InvalidOperationException($"{operation} failed (0x{result:X8})");
	}

	public void Dispose()
	{
		if (this.library == 0)
			return;

		this.bridge.WaitIdle();
		if (this.generator != 0)
			this.close(this.generator);
		this.generator = 0;
		this.textures.Dispose();
		NativeLibrary.Free(this.library);
		this.library = 0;
	}
}
