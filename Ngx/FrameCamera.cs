using System;
using System.Numerics;

using UpscaleBuddy.FrameGeneration;

namespace UpscaleBuddy.Ngx;

internal struct FrameCamera
{
	private Matrix4x4 view, projection, inverse, lens, previous, current;

	public void Update(in FrameInputs f, float aspect, bool reset)
	{
		Vector3 x = f.CameraRight, y = f.CameraUp, z = -f.CameraForward;
		Vector3 pos = f.CameraPosition;
		Matrix4x4 nextView = new(
			x.X, y.X, z.X, 0,
			x.Y, y.Y, z.Y, 0,
			x.Z, y.Z, z.Z, 0,
			-Vector3.Dot(pos, x), -Vector3.Dot(pos, y), -Vector3.Dot(pos, z), 1);

		// Right-handed, reverse Z, no jitter.
		float scale = 1 / MathF.Tan(f.CameraFovY * 0.5f);
		float a = f.InfiniteFar ? 0 : f.CameraNear / (f.CameraFar - f.CameraNear);
		Matrix4x4 nextProjection = new(
			scale / aspect, 0, 0, 0,
			0, scale, 0, 0,
			0, 0, a, -1,
			0, 0, f.CameraNear * (1 + a), 0);
		if (!Matrix4x4.Invert(nextProjection, out this.inverse) || !Matrix4x4.Invert(nextView, out Matrix4x4 camera))
			throw new InvalidOperationException("Invalid DLSS camera");

		this.lens = Matrix4x4.Identity;
		this.previous = reset ? Matrix4x4.Identity : this.inverse * (camera * this.view) * this.projection;
		if (!Matrix4x4.Invert(this.previous, out this.current))
			throw new InvalidOperationException("Invalid DLSS camera history");
		this.view = nextView;
		this.projection = nextProjection;
	}

	public unsafe void Bind(NgxDevice ngx)
	{
		fixed (FrameCamera* p = &this)
		{
			ngx.Parameters->SetPointer("DLSSG.CameraViewToClip", &p->projection);
			ngx.Parameters->SetPointer("DLSSG.ClipToCameraView", &p->inverse);
			ngx.Parameters->SetPointer("DLSSG.ClipToLensClip", &p->lens);
			ngx.Parameters->SetPointer("DLSSG.ClipToPrevClip", &p->previous);
			ngx.Parameters->SetPointer("DLSSG.PrevClipToClip", &p->current);
		}
	}
}
