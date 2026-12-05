// The output is bit exact with LayerBlend followed by ToneAdjust (shader/sm5/posteffect/ToneAdjust.shcd).

cbuffer Finish : register(b0)
{
	float exponent; // ToneAdjust cb0[0].w
	float strength; // ToneAdjust cb0[0].z
	uint flags;
	uint pad;
};

static const uint ToneAdjust = 1;
static const uint UiDrawn = 2;

Texture2D<float4> scene : register(t0);
Texture2D<float4> ui : register(t1); // premultiplied
Texture3D<float4> lut : register(t2);
Texture3D<uint> blend : register(t3); // x = destination, y = source, z = source alpha
SamplerState lutSampler : register(s0);
RWTexture2D<uint4> output : register(u0); // R8G8B8A8_UINT view

// thresholds[k] is the smallest float that a render target of this device converts to k + 1 or more. FinishCalibration
// measures the table.
StructuredBuffer<float> thresholds : register(t4);

// The float -> UNORM8 conversion of a render target. D3D allows 0.6 ULP of error and requires a nondecreasing
// conversion. Thus the result is at most 1 from the rounded value, and the thresholds give the correction.
uint Unorm8(float value)
{
	value = saturate(value);
	uint k = (uint)floor(value * 255.0 + 0.5);
	// && evaluates both sides, and a root SRV has no bounds check. Thus the code clamps both indices to 0..254.
	float lower = thresholds[max(k, 1) - 1];
	float upper = thresholds[min(k, 254)];
	if (k > 0 && value < lower)
		return k - 1;
	if (k < 255 && value >= upper)
		return k + 1;
	return k;
}

uint4 Unorm8(float4 value)
{
	return uint4(Unorm8(value.r), Unorm8(value.g), Unorm8(value.b), Unorm8(value.a));
}

[numthreads(8, 8, 1)]
void CS(uint3 id : SV_DispatchThreadID)
{
	uint width, height;
	output.GetDimensions(width, height);
	if (id.x >= width || id.y >= height)
		return;

	uint4 d = (uint4)round(scene[id.xy] * 255.0);
	float4 c = d / 255.0;
	if (flags & UiDrawn)
	{
		// LayerBlend uses ONE / INV_SRC_ALPHA.
		uint4 s = (uint4)round(ui[id.xy] * 255.0);
		c = float4(blend[uint3(d.r, s.r, s.a)], blend[uint3(d.g, s.g, s.a)], blend[uint3(d.b, s.b, s.a)], blend[uint3(d.a, s.a, s.a)]) / 255.0;
	}

	if (flags & ToneAdjust)
	{
		c.rgb = saturate(c.rgb);
		c.rgb = exp2(log2(c.rgb) * exponent);
		if (0 < strength)
		{
			float3 graded = lut.SampleLevel(lutSampler, c.rgb * 0.9375 + 0.03125, 0).rgb;
			c.rgb = c.rgb + strength * (graded - c.rgb);
		}
	}

	output[id.xy] = Unorm8(c);
}
