using System;
using System.Linq;
using System.Runtime.InteropServices;

using TerraFX.Interop.DirectX;

using UpscaleBuddy.D3D12;

using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;

namespace UpscaleBuddy.Game;

/// <summary>
/// The output of FinishCalibration.Measure. BlendLut is 256^3 bytes (x = destination, y = source, z = source alpha).
/// Thresholds holds, for each k in 0..254, the smallest float that a render target converts to k + 1 or more, as
/// float bits.
/// </summary>
public sealed record FinishMeasurement(byte[] BlendLut, uint[] Thresholds);

/// <summary>
/// BlendLut is a 256^3 R8_UINT texture for the blend texture of Shaders/finish.hlsl. Thresholds is the float buffer
/// for Unorm8 in Shaders/finish.hlsl.
/// </summary>
public sealed unsafe class FinishCalibrationResult: IDisposable
{
	public ID3D12Resource* BlendLut;
	public ID3D12Resource* Thresholds;

	public void Dispose()
	{
		Dx.Release(this.BlendLut);
		Dx.Release(this.Thresholds);
		this.BlendLut = null;
		this.Thresholds = null;
	}
}

/// <summary>
/// Measures LayerBlend and the render target conversion of this device. Measure uses only D3D11 objects, so the plugin
/// can measure before it makes a D3D12 bridge. CreateResources then uploads the measurement to D3D12. Call Measure on
/// the render thread, with the game's immediate context.
/// </summary>
public static unsafe class FinishCalibration
{
	private const uint Size = 4096;
	private const uint Thresholds = 255;
	private const uint Candidates = 4096;
	private const uint OneBits = 0x3F800000;

	/// <summary>Returns null with a reason when the finish pass cannot match this device.</summary>
	public static FinishMeasurement? Measure(ID3D11Device* device, ID3D11DeviceContext* context, out string reason)
	{
		using LayerBlend blend = new();
		byte[]? lut = MeasureBlend(device, context, blend);
		if (lut == null)
		{
			reason = "the UI blend differs per channel";
			return null;
		}

		uint[]? thresholds = MeasureThresholds(device, context, blend, out reason);
		return thresholds == null ? null : new FinishMeasurement(lut, thresholds);
	}

	public static FinishCalibrationResult CreateResources(FinishMeasurement measurement, ID3D12Device* device12, ID3D12CommandQueue* queue) => new()
	{
		BlendLut = Upload.Texture3D(device12, queue, DXGI_FORMAT_R8_UINT, 256, measurement.BlendLut, 1),
		Thresholds = Upload.Buffer(device12, MemoryMarshal.AsBytes(measurement.Thresholds.AsSpan())),
	};

	/// <summary>
	/// For each k in 0..254, returns the smallest float that a render target converts to k + 1 or more, as float bits.
	/// Unorm8 in Shaders/finish.hlsl cannot represent some conversions. Returns null with a reason for these: a
	/// conversion that differs per channel or per format, that decreases, or that is more than 1 from rounding.
	/// </summary>
	public static uint[]? MeasureThresholds(ID3D11Device* device, ID3D11DeviceContext* context, LayerBlend blend, out string reason)
	{
		uint[]? measured = null;
		foreach (DXGI_FORMAT format in new[] { DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_FORMAT_B8G8R8A8_UNORM })
		{
			uint[]? thresholds = SearchThresholds(device, context, blend, format);
			if (thresholds == null)
			{
				reason = $"the render target conversion ({format}) differs per channel or decreases";
				return null;
			}

			if (measured != null && !thresholds.SequenceEqual(measured))
			{
				reason = "the render target conversion differs between formats";
				return null;
			}

			measured = thresholds;
		}

		if (!WithinOneOfRounding(measured!))
		{
			reason = "the render target conversion is more than 1 from rounding";
			return null;
		}

		reason = "";
		return measured;
	}

	/// <summary>
	/// Searches each threshold between low and high. Low converts to k or less, and high converts to k + 1 or more.
	/// Each draw tests Candidates floats for every k. Nonnegative floats order like their bits, so each draw divides
	/// each interval by Candidates + 1. Returns null when the channels differ or the conversion decreases.
	/// </summary>
	private static uint[]? SearchThresholds(ID3D11Device* device, ID3D11DeviceContext* context, LayerBlend blend, DXGI_FORMAT format)
	{
		uint[] low = new uint[Thresholds];
		uint[] high = new uint[Thresholds];
		Array.Fill(high, OneBits);
		float[] values = new float[Candidates * Thresholds * 4];
		while (Enumerable.Range(0, (int)Thresholds).Any(k => high[k] - low[k] > 1))
		{
			for (uint k = 0; k < Thresholds; k++)
			for (uint i = 0; i < Candidates; i++)
				values.AsSpan((int)(((k * Candidates) + i) * 4), 4).Fill(BitConverter.UInt32BitsToSingle(Candidate(low[k], high[k], i)));

			ID3D11Texture2D* source;
			fixed (float* data = values)
				source = Dx.CreateTexture(device, Candidates, Thresholds, DXGI_FORMAT_R32G32B32A32_FLOAT, 1, (uint)D3D11_BIND_SHADER_RESOURCE, data,
					Candidates * 16);
			byte[] bytes = DrawAndRead(device, context, blend, format, Candidates, Thresholds, source, null, false);
			source->Release();

			for (uint k = 0; k < Thresholds; k++)
			{
				uint below = low[k], above = high[k];
				bool reached = false;
				for (uint i = 0; i < Candidates; i++)
				{
					ReadOnlySpan<byte> texel = bytes.AsSpan((int)(((k * Candidates) + i) * 4), 4);
					if (texel[1] != texel[0] || texel[2] != texel[0] || texel[3] != texel[0])
						return null;

					uint bits = Candidate(low[k], high[k], i);
					if (texel[0] > k)
					{
						reached = true;
						above = Math.Min(above, bits);
					}
					else if (reached)
						return null;
					else
						below = bits;
				}

				low[k] = below;
				high[k] = above;
			}
		}

		return high;
	}

	/// <summary>
	/// The candidates do not decrease as i increases. When high - low is at most Candidates + 1, they include every bit
	/// pattern between low and high.
	/// </summary>
	private static uint Candidate(uint low, uint high, uint i) => low + (uint)((ulong)(high - low) * (i + 1) / (Candidates + 1));

	/// <summary>
	/// Unorm8 starts from floor(value * 255 + 0.5) and corrects it by at most 1. For each k, checks that the first float
	/// that converts to k rounds to k - 1 or more, and that the last such float rounds to k + 1 or less.
	/// </summary>
	private static bool WithinOneOfRounding(uint[] thresholds)
	{
		for (uint k = 0; k <= Thresholds; k++)
		{
			float first = k == 0 ? 0.0f : BitConverter.UInt32BitsToSingle(thresholds[k - 1]);
			float last = k == Thresholds ? 1.0f : BitConverter.UInt32BitsToSingle(thresholds[k] - 1);
			if (Rounded(first) + 1 < k || Rounded(last) > k + 1)
				return false;
		}

		return true;
	}

	private static float Rounded(float value) => MathF.Floor((value * 255.0f) + 0.5f);

	/// <summary>
	/// Draws every (destination d, source s, source alpha a) through LayerBlend into a B8G8R8A8 target. Texel x is
	/// d + 256 * (s % 16), and texel y is a + 256 * (s / 16). The destination has d in every channel. The source has s
	/// in R, G and B. Returns the LUT (x = d, y = s, z = a). Returns null when R, G and B differ, or when alpha differs
	/// from the colour result at s = a.
	/// </summary>
	private static byte[]? MeasureBlend(ID3D11Device* device, ID3D11DeviceContext* context, LayerBlend blend)
	{
		uint[] destination = new uint[Size * Size], source = new uint[Size * Size];
		for (uint y = 0; y < Size; y++)
		for (uint x = 0; x < Size; x++)
		{
			uint d = x & 255, s = (x >> 8) + (16 * (y >> 8)), a = y & 255;
			destination[(y * Size) + x] = d * 0x01010101u;
			source[(y * Size) + x] = (a << 24) | (s * 0x010101u);
		}

		ID3D11Texture2D* sourceTexture;
		fixed (uint* data = source)
			sourceTexture = Dx.CreateTexture(device, Size, Size, DXGI_FORMAT_B8G8R8A8_UNORM, 1, (uint)D3D11_BIND_SHADER_RESOURCE, data, Size * 4);
		byte[] bytes = DrawAndRead(device, context, blend, DXGI_FORMAT_B8G8R8A8_UNORM, Size, Size, sourceTexture, destination, true);
		sourceTexture->Release();

		byte[] lut = new byte[256 * 256 * 256];
		for (uint i = 0; i < Size * Size; i++)
		{
			uint x = i % Size, y = i / Size;
			uint d = x & 255, s = (x >> 8) + (16 * (y >> 8)), a = y & 255;
			byte b = bytes[i * 4], g = bytes[(i * 4) + 1], r = bytes[(i * 4) + 2];
			if (r != g || r != b)
				return null;
			lut[(((a * 256) + s) * 256) + d] = r;
		}

		// Alpha uses the same blend factors, so at s = a the alpha result must equal the colour result.
		for (uint i = 0; i < Size * Size; i++)
		{
			uint x = i % Size, y = i / Size;
			uint d = x & 255, a = y & 255;
			if (bytes[(i * 4) + 3] != lut[(((a * 256) + a) * 256) + d])
				return null;
		}

		return lut;
	}

	/// <summary>initial holds the texels of the target. When initial is null, the target has no initial data.</summary>
	private static byte[] DrawAndRead(ID3D11Device* device, ID3D11DeviceContext* context, LayerBlend blend, DXGI_FORMAT format, uint width,
		uint height, ID3D11Texture2D* source, uint[]? initial, bool blended)
	{
		uint bind = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE);
		ID3D11Texture2D* target;
		fixed (uint* data = initial)
			target = Dx.CreateTexture(device, width, height, format, 1, bind, data, width * 4);
		ID3D11RenderTargetView* targetView;
		ThrowIfFailed(device->CreateRenderTargetView((ID3D11Resource*)target, null, &targetView));
		ID3D11ShaderResourceView* sourceView = Dx.CreateSrv(device, source);
		ID3D11Texture2D* staging = null;
		try
		{
			blend.Draw(context, targetView, width, height, sourceView, blended);

			D3D11_TEXTURE2D_DESC desc = Dx.GetDesc(target);
			desc.Usage = D3D11_USAGE_STAGING;
			desc.BindFlags = 0;
			desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ;
			ThrowIfFailed(device->CreateTexture2D(&desc, null, &staging));
			context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)target);
			D3D11_MAPPED_SUBRESOURCE mapped;
			ThrowIfFailed(context->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &mapped));
			byte[] bytes = new byte[width * height * 4];
			for (uint y = 0; y < height; y++)
				new ReadOnlySpan<byte>((byte*)mapped.pData + (y * mapped.RowPitch), (int)width * 4).CopyTo(bytes.AsSpan((int)(y * width * 4)));
			context->Unmap((ID3D11Resource*)staging, 0);
			return bytes;
		}
		finally
		{
			Dx.Release(staging);
			sourceView->Release();
			targetView->Release();
			target->Release();
		}
	}
}
