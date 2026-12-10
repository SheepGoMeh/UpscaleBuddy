Texture2D<float> Source : register(t0);
RWTexture2D<float> Output : register(u0);

cbuffer Constants : register(b0)
{
	float2 Scale; // Render size divided by output size
	uint2 OutputSize;
};

[numthreads(8, 8, 1)]
void CS(uint2 id : SV_DispatchThreadID)
{
	if (any(id >= OutputSize))
		return;

	// Nearest sample. A blend of depths across an edge gives depths that no surface has
	Output[id] = Source.Load(int3((id + 0.5) * Scale, 0));
}
