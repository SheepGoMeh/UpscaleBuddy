using System;
using System.IO;
using System.Runtime.InteropServices;

using Microsoft.Win32;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace UpscaleBuddy.Ngx;

internal sealed unsafe class NgxDevice: IDisposable
{
	private const uint ApiVersion = 0x15;
	private const uint FrameGeneration = 11;

	[StructLayout(LayoutKind.Sequential)]
	private struct CommonInfo
	{
		public char** Paths;
		public uint PathCount;
		public nint Internal, Log;
		public uint LogLevel, DisableOtherSinks;
	}

	private readonly delegate* unmanaged<ID3D12Device*, uint> shutdown;
	private readonly delegate* unmanaged<nint, uint> destroy, release;
	private readonly delegate* unmanaged<ID3D12GraphicsCommandList*, uint, nint, nint*, uint> create;
	private readonly delegate* unmanaged<ID3D12GraphicsCommandList*, nint, nint, nint, uint> evaluate;
	private ID3D12Device* initialized;
	private nint library, parameters, feature;

	public int MaximumMultiplier { get; }
	public NgxParameter* Parameters => (NgxParameter*)this.parameters;

	private static string DriverFolder()
	{
		const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\NVIDIA Corporation\Global\NGXCore";
		string store = Path.Combine(Environment.SystemDirectory, @"DriverStore\FileRepository");
		if (Registry.GetValue(key, "FullPath", null) is not string path || !Path.IsPathFullyQualified(path))
			throw new NotSupportedException("NVIDIA NGX driver path is missing");

		string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
		if (!string.Equals(Path.GetDirectoryName(folder), store, StringComparison.OrdinalIgnoreCase) ||
			!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
			throw new NotSupportedException("NGX is outside the Windows driver store");
		return folder;
	}

	public NgxDevice(ID3D12Device* device, string directory, string cache)
	{
		try
		{
			string folder = DriverFolder();
			this.library = NativeLibrary.Load(Path.Combine(folder, "_nvngx.dll"), typeof(NgxDevice).Assembly,
				DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
			nint Export(string name) => NativeLibrary.GetExport(this.library, "NVSDK_NGX_D3D12_" + name);

			nint init = Export("Init_ProjectID");
			var capabilities = (delegate* unmanaged<nint*, uint>)Export("GetCapabilityParameters");
			this.shutdown = (delegate* unmanaged<ID3D12Device*, uint>)Export("Shutdown1");
			this.destroy = (delegate* unmanaged<nint, uint>)Export("DestroyParameters");
			this.release = (delegate* unmanaged<nint, uint>)Export("ReleaseFeature");
			this.create = (delegate* unmanaged<ID3D12GraphicsCommandList*, uint, nint, nint*, uint>)Export("CreateFeature");
			this.evaluate = (delegate* unmanaged<ID3D12GraphicsCommandList*, nint, nint, nint, uint>)Export("EvaluateFeature");

			Directory.CreateDirectory(cache);
			fixed (byte* project = "9db92642-1fa6-49d2-b8df-6fc7aca9aaf2"u8, version = "1.0"u8)
			fixed (char* data = cache, path = directory)
			{
				char* root = path;
				CommonInfo info = new() { Paths = &root, PathCount = 1 };
				Check(InvokeInit(init, project, version, data, device, &info), "NGX initialization");
			}
			this.initialized = device;
			fixed (nint* p = &this.parameters)
				Check(capabilities(p), "NGX capabilities");
			if (this.parameters == 0)
				throw new NotSupportedException("NGX returned no capabilities");

			if (!this.Parameters->TryGetInt("FrameGeneration.Available", out int available) || available == 0)
			{
				this.Parameters->TryGetInt("FrameGeneration.FeatureInitResult", out int why);
				throw new NotSupportedException($"DLSS frame generation unavailable (0x{why:X8})");
			}

			if (!this.Parameters->TryGetUInt("DLSSG.MultiFrameCountMax", out uint max))
				max = 1;
			this.MaximumMultiplier = 1 + (int)Math.Clamp(max, 1u, 5u);
		}
		catch
		{
			this.Dispose();
			throw;
		}
	}

	// A direct JIT call to Init_ProjectID crashes on driver 621.47.
	private static uint InvokeInit(nint init, byte* project, byte* version, char* cache, ID3D12Device* device, CommonInfo* info)
	{
		const ushort pointer = (ushort)VARENUM.VT_UI8, number = (ushort)VARENUM.VT_UI4;
		ushort* types = stackalloc ushort[] { pointer, number, pointer, pointer, pointer, number, pointer };
		nint* args = stackalloc nint[] { (nint)project, 0, (nint)version, (nint)cache, (nint)device, (nint)ApiVersion, (nint)info };
		VARIANT* values = stackalloc VARIANT[7];
		VARIANT** array = stackalloc VARIANT*[7];
		for (int i = 0; i < 7; ++i)
		{
			values[i] = default;
			values[i].vt = types[i];
			values[i].ullVal = (ulong)args[i];
			array[i] = &values[i];
		}
		VARIANT result = default;
		ThrowIfFailed(DispCallFunc(null, (nuint)init, CALLCONV.CC_STDCALL, number, 7, types, array, &result));
		return result.ulVal;
	}

	private static void Check(uint result, string operation)
	{
		if (result != 1)
			throw new InvalidOperationException($"{operation} failed (0x{result:X8})");
	}

	public void Create(ID3D12GraphicsCommandList* list)
	{
		fixed (nint* handle = &this.feature)
			Check(this.create(list, FrameGeneration, this.parameters, handle), "DLSSG creation");
	}

	public void Evaluate(ID3D12GraphicsCommandList* list, ulong frameId)
	{
		fixed (byte* key = "DLSSG.BackbufferFrameID"u8)
			this.Parameters->lpVtbl->SetULL(this.Parameters, key, frameId);
		Check(this.evaluate(list, this.feature, this.parameters, 0), "DLSSG evaluation");
	}

	public void Dispose()
	{
		if (this.library == 0)
			return;
		if (this.feature != 0)
			this.release(this.feature);
		if (this.parameters != 0)
			this.destroy(this.parameters);
		if (this.initialized != null)
			this.shutdown(this.initialized);
		NativeLibrary.Free(this.library);
		this.library = 0;
	}
}
