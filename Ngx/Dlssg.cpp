// This software contains source code provided by NVIDIA Corporation.
#include <d3d12.h>
#include <DirectXMath.h>
#include <wrl/client.h>
#include <initializer_list>
#include <new>
#include <nvsdk_ngx_helpers_dlssg_d3d.h>

using namespace DirectX;
using Microsoft::WRL::ComPtr;

#define EXPORT extern "C" __declspec(dllexport)

struct Generator
{
	ID3D12Device* device = nullptr;
	NVSDK_NGX_Parameter* params = nullptr;
	NVSDK_NGX_Handle* feature = nullptr;
	ComPtr<ID3D12Resource> skip, predicate, zero;
	NVSDK_NGX_DLSSG_Opt_Eval_Params options{};
	XMFLOAT4X4 previousView{}, previousProjection{};
};

struct Frame
{
	unsigned width, height, reset, infiniteFar;
	float jitterX, jitterY, scaleX, scaleY, frameMs, nearPlane, farPlane, fov;
	XMFLOAT3 position, right, up, forward;
	unsigned count, index;
};

static_assert(sizeof(Frame) == 104);

EXPORT unsigned MaximumGenerated(Generator* g)
{
	unsigned count = 1;
	const auto result = g->params->Get(NVSDK_NGX_DLSSG_Parameter_MultiFrameCountMax, &count);
	return NVSDK_NGX_FAILED(result) || !count ? 1 : count;
}

EXPORT void Close(Generator* g)
{
	if (!g) return;
	if (g->feature) NVSDK_NGX_D3D12_ReleaseFeature(g->feature);
	if (g->params) NVSDK_NGX_D3D12_DestroyParameters(g->params);
	if (g->device) NVSDK_NGX_D3D12_Shutdown1(g->device);
	delete g;
}

static HRESULT Buffer(ID3D12Device* device, ID3D12Resource** out, D3D12_HEAP_TYPE type, D3D12_RESOURCE_STATES state)
{
	D3D12_HEAP_PROPERTIES heap{};
	heap.Type = type;
	heap.CreationNodeMask = heap.VisibleNodeMask = 1;
	D3D12_RESOURCE_DESC desc{};
	desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
	desc.Width = 8;
	desc.Height = desc.SampleDesc.Count = 1;
	desc.DepthOrArraySize = desc.MipLevels = 1;
	desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
	if (state == D3D12_RESOURCE_STATE_UNORDERED_ACCESS) desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
	return device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, nullptr, IID_PPV_ARGS(out));
}

EXPORT unsigned Open(Generator** out, ID3D12Device* device, const wchar_t* directory, const wchar_t* cache)
{
	auto g = *out = new (std::nothrow) Generator();
	if (!g) return unsigned(E_OUTOFMEMORY);

	NVSDK_NGX_FeatureCommonInfo info{};
	info.PathListInfo = { &directory, 1 };
	auto result = NVSDK_NGX_D3D12_Init_with_ProjectID("9db92642-1fa6-49d2-b8df-6fc7aca9aaf2",
		NVSDK_NGX_ENGINE_TYPE_CUSTOM, "1.0", cache, device, &info);
	if (NVSDK_NGX_FAILED(result)) return result;
	g->device = device;

	result = NVSDK_NGX_D3D12_GetCapabilityParameters(&g->params);
	if (NVSDK_NGX_FAILED(result)) return result;
	int available = 0;
	result = g->params->Get(NVSDK_NGX_Parameter_FrameGeneration_Available, &available);
	if (NVSDK_NGX_FAILED(result)) return result;
	if (!available)
	{
		int why = 0;
		g->params->Get(NVSDK_NGX_Parameter_FrameGeneration_FeatureInitResult, &why);
		return NVSDK_NGX_FAILED(why) ? unsigned(why) : unsigned(NVSDK_NGX_Result_FAIL_FeatureNotSupported);
	}

	HRESULT hr = Buffer(device, &g->skip, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
	if (FAILED(hr)) return hr;
	hr = Buffer(device, &g->predicate, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
	if (FAILED(hr)) return hr;
	hr = Buffer(device, &g->zero, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
	if (FAILED(hr)) return hr;
	void* data = nullptr;
	D3D12_RANGE empty{};
	hr = g->zero->Map(0, &empty, &data);
	if (FAILED(hr)) return hr;
	memset(data, 0, 8);
	g->zero->Unmap(0, nullptr);
	return 0;
}

EXPORT unsigned Create(Generator* g, ID3D12GraphicsCommandList* cmd, unsigned w, unsigned h, unsigned rw, unsigned rh)
{
	NVSDK_NGX_DLSSG_Create_Params p{ w, h, DXGI_FORMAT_B8G8R8A8_UNORM, rw, rh, true };
	cmd->CopyBufferRegion(g->predicate.Get(), 0, g->zero.Get(), 0, 8);
	auto result = NGX_D3D12_CREATE_DLSSG(cmd, 1, 1, &g->feature, g->params, &p);
	return NVSDK_NGX_FAILED(result) ? result : 0;
}

static void Matrix(float (&dst)[4][4], FXMMATRIX value)
{
	XMFLOAT4X4 m;
	XMStoreFloat4x4(&m, value);
	memcpy(dst, &m, sizeof(m));
}

static void Camera(Generator* g, const Frame& f, float aspect)
{
	auto& p = g->options;
	p.cameraNear = f.nearPlane;
	p.cameraFar = f.infiniteFar ? FLT_MAX : f.farPlane;
	p.cameraFOV = f.fov;
	p.cameraAspectRatio = aspect;
	memcpy(p.cameraPos, &f.position, sizeof(f.position));
	memcpy(p.cameraRight, &f.right, sizeof(f.right));
	memcpy(p.cameraUp, &f.up, sizeof(f.up));
	memcpy(p.cameraFwd, &f.forward, sizeof(f.forward));

	// Right-handed view, reverse Z, no jitter.
	const auto position = XMLoadFloat3(&f.position);
	const auto right = XMLoadFloat3(&f.right), up = XMLoadFloat3(&f.up), back = XMVectorNegate(XMLoadFloat3(&f.forward));
	auto axis = [&](FXMVECTOR v) { return XMVectorSetW(v, -XMVectorGetX(XMVector3Dot(position, v))); };
	const auto view = XMMatrixTranspose(XMMATRIX(axis(right), axis(up), axis(back), XMVectorSet(0, 0, 0, 1)));
	const float y = 1.f / tanf(f.fov * 0.5f);
	const float a = f.infiniteFar ? 0.f : f.nearPlane / (f.farPlane - f.nearPlane);
	const auto proj = XMMatrixSet(y / aspect, 0, 0, 0, 0, y, 0, 0, 0, 0, a, -1, 0, 0, f.nearPlane * (1.f + a), 0);
	const auto inverse = XMMatrixInverse(nullptr, proj);
	auto toPrevious = XMMatrixIdentity();
	if (!f.reset)
	{
		const auto relative = XMMatrixInverse(nullptr, view) * XMLoadFloat4x4(&g->previousView);
		toPrevious = inverse * relative * XMLoadFloat4x4(&g->previousProjection);
	}
	Matrix(p.cameraViewToClip, proj);
	Matrix(p.clipToCameraView, inverse);
	Matrix(p.clipToLensClip, XMMatrixIdentity());
	Matrix(p.clipToPrevClip, toPrevious);
	Matrix(p.prevClipToClip, XMMatrixInverse(nullptr, toPrevious));
	XMStoreFloat4x4(&g->previousView, view);
	XMStoreFloat4x4(&g->previousProjection, proj);
}

static void Transition(ID3D12GraphicsCommandList* cmd, ID3D12Resource* resource,
	D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
{
	D3D12_RESOURCE_BARRIER b{};
	b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
	b.Transition = { resource, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, before, after };
	cmd->ResourceBarrier(1, &b);
}

EXPORT unsigned EvaluateFrame(Generator* g, ID3D12GraphicsCommandList* cmd, ID3D12Resource* scene, ID3D12Resource* depth,
	ID3D12Resource* vectors, ID3D12Resource* output, uint64_t frameId, const Frame& f)
{
	NVSDK_NGX_D3D12_DLSSG_Eval_Params textures{};
	textures.pBackbuffer = scene;
	textures.pDepth = depth;
	textures.pMVecs = vectors;
	textures.pOutputInterpFrame = output;
	textures.pOutputDisableInterpolation = g->skip.Get();
	const auto size = scene->GetDesc();
	auto& p = g->options;
	p.backbufferSubrectSize = p.outputInterpSubrectSize = { unsigned(size.Width), size.Height };
	p.depthSubrectSize = p.mvecsSubrectSize = { f.width, f.height };
	p.jitterOffset[0] = f.jitterX;
	p.jitterOffset[1] = f.jitterY;
	// NGX uses the same pixel scale as the game's DLSS pass.
	p.mvecScale[0] = f.scaleX;
	p.mvecScale[1] = f.scaleY;
	p.cameraMotionIncluded = true;
	p.depthInverted = true;
	p.motionVectorsInvalidValue = -FLT_MAX;
	p.reset = f.reset != 0;
	p.multiFrameCount = f.count;
	p.multiFrameIndex = f.index;
	if (f.index == 1) Camera(g, f, float(size.Width) / size.Height);
	g->params->Set(NVSDK_NGX_DLSSG_Parameter_BackbufferFrameID, frameId);
	g->params->Set(NVSDK_NGX_Parameter_FrameTimeDeltaInMsec, f.frameMs);

	constexpr auto common = D3D12_RESOURCE_STATE_COMMON, srv = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
	constexpr auto uav = D3D12_RESOURCE_STATE_UNORDERED_ACCESS, src = D3D12_RESOURCE_STATE_COPY_SOURCE;
	constexpr auto dst = D3D12_RESOURCE_STATE_COPY_DEST, pred = D3D12_RESOURCE_STATE_PREDICATION;
	for (auto r : { scene, depth, vectors }) Transition(cmd, r, common, srv);
	Transition(cmd, output, common, uav);
	auto result = NGX_D3D12_EVALUATE_DLSSG(cmd, g->feature, g->params, &textures, &p);
	if (NVSDK_NGX_FAILED(result)) return result;

	// Repeat the real scene when NGX flags a cut. Only the first byte is defined.
	Transition(cmd, g->skip.Get(), uav, src);
	cmd->CopyBufferRegion(g->predicate.Get(), 0, g->skip.Get(), 0, 1);
	Transition(cmd, g->skip.Get(), src, uav);
	Transition(cmd, g->predicate.Get(), dst, pred);
	Transition(cmd, scene, srv, src);
	Transition(cmd, output, uav, dst);
	cmd->SetPredication(g->predicate.Get(), 0, D3D12_PREDICATION_OP_EQUAL_ZERO);
	cmd->CopyResource(output, scene);
	cmd->SetPredication(nullptr, 0, D3D12_PREDICATION_OP_EQUAL_ZERO);
	Transition(cmd, g->predicate.Get(), pred, dst);
	Transition(cmd, scene, src, common);
	Transition(cmd, output, dst, common);
	for (auto r : { depth, vectors }) Transition(cmd, r, srv, common);
	return 0;
}
