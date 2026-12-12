using System;

using TerraFX.Interop.DirectX;

using UpscaleBuddy.D3D12;

using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace UpscaleBuddy.FrameGeneration;

// Shared by the synchronous generators.
internal sealed unsafe class GenerationTextures(Bridge bridge, uint width, uint height): IDisposable
{
	private Twin? scene, depth, motionVectors;
	private readonly Twin?[] outputs = new Twin?[5];
	private ulong frameId;

	public void Generate(IFrameGenerator generator, ID3D11DeviceContext* d3d11, in FrameInputs inputs, ReadOnlySpan<nint> results)
	{
		D3D11_TEXTURE2D_DESC depthDesc = Dx.GetDesc(inputs.Depth);
		D3D11_TEXTURE2D_DESC motionDesc = Dx.GetDesc(inputs.MotionVectors);
		Twin sceneTwin = this.scene ??= bridge.CreateTwin(DXGI_FORMAT_B8G8R8A8_UNORM, width, height);
		int count = results.Length;
		if (count < this.outputs.Length && this.outputs[count] != null)
		{
			bridge.WaitIdle();
			this.ReleaseOutputs(count);
		}
		for (int i = 0; i < count; ++i)
			this.outputs[i] ??= bridge.CreateTwin(DXGI_FORMAT_B8G8R8A8_UNORM, width, height);
		Twin depthTwin = this.depth ??= bridge.CreateTwin(DXGI_FORMAT_R32_FLOAT, depthDesc.Width, depthDesc.Height);
		Twin? directMotion = bridge.Direct(inputs.MotionVectors);
		if (directMotion == null && this.motionVectors is { } old &&
			(old.Input.Width != motionDesc.Width || old.Input.Height != motionDesc.Height || old.Input.Format != motionDesc.Format))
		{
			bridge.WaitIdle();
			Bridge.Release(old);
			this.motionVectors = null;
		}

		Twin motionTwin = directMotion ?? (this.motionVectors ??= bridge.CreateTwin(motionDesc.Format, motionDesc.Width, motionDesc.Height));

		// D3D11 copies the inputs into the twins, unless D3D12 reads them directly
		Bridge.Copy(d3d11, sceneTwin.Texture11, inputs.Scene, sceneTwin.Input);
		if (directMotion == null)
			Bridge.Copy(d3d11, motionTwin.Texture11, inputs.MotionVectors, motionTwin.Input);
		bridge.CopyDepth(d3d11, inputs.Depth, depthTwin, inputs.RenderWidth, inputs.RenderHeight);

		FrameInputs frame = inputs;
		bool reset = inputs.Reset || this.frameId == 0;
		ulong id = ++this.frameId;
		bridge.Execute(d3d11, list =>
		{
			for (int i = 0; i < count; ++i)
			{
				GenerationResources resources = new(sceneTwin.Input, depthTwin.Input, motionTwin.Input, this.outputs[i]!.Input, count, i + 1);
				generator.Record(list, frame, resources, reset, id);
			}
		}, false);

		for (int i = 0; i < count; ++i)
		{
			Twin output = this.outputs[i]!;
			Bridge.Copy(d3d11, (ID3D11Texture2D*)results[i], output.Texture11, output.Input);
		}
	}

	private void ReleaseOutputs(int from)
	{
		for (int i = from; i < this.outputs.Length; ++i)
		{
			Bridge.Release(this.outputs[i]);
			this.outputs[i] = null;
		}
	}

	public void Dispose()
	{
		Bridge.Release(this.scene);
		this.ReleaseOutputs(0);
		Bridge.Release(this.depth);
		Bridge.Release(this.motionVectors);
		this.scene = this.depth = this.motionVectors = null;
	}
}
