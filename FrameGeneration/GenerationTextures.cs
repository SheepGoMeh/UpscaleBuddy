using System;

using TerraFX.Interop.DirectX;

using UpscaleBuddy.D3D12;

using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace UpscaleBuddy.FrameGeneration;

// Shared by the synchronous generators.
internal sealed unsafe class GenerationTextures(Bridge bridge, uint width, uint height): IDisposable
{
	private Twin? scene, output, depth, motionVectors;
	private ulong frameId;

	public void Generate(IFrameGenerator generator, ID3D11DeviceContext* d3d11, in FrameInputs inputs, ID3D11Texture2D* result)
	{
		D3D11_TEXTURE2D_DESC depthDesc = Dx.GetDesc(inputs.Depth);
		D3D11_TEXTURE2D_DESC motionDesc = Dx.GetDesc(inputs.MotionVectors);
		Twin sceneTwin = this.scene ??= bridge.CreateTwin(DXGI_FORMAT_B8G8R8A8_UNORM, width, height);
		Twin outputTwin = this.output ??= bridge.CreateTwin(DXGI_FORMAT_B8G8R8A8_UNORM, width, height);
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
		GenerationResources resources = new(sceneTwin.Input, depthTwin.Input, motionTwin.Input, outputTwin.Input);
		bridge.Execute(d3d11, list => generator.Record(list, frame, resources, reset, id), false);

		Bridge.Copy(d3d11, result, outputTwin.Texture11, outputTwin.Input);
	}

	public void Dispose()
	{
		Bridge.Release(this.scene);
		Bridge.Release(this.output);
		Bridge.Release(this.depth);
		Bridge.Release(this.motionVectors);
		this.scene = this.output = this.depth = this.motionVectors = null;
	}
}
