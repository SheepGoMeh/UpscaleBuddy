# Run in a VS x64 developer shell with the NVIDIA DLSS SDK.
param([Parameter(Mandatory)][string]$Sdk)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path $Sdk).Path
$out = Join-Path $PSScriptRoot '..\Shaders\Compiled'
$lib = Join-Path $root 'lib\Windows_x86_64'
$runtime = Join-Path $lib 'rel\nvngx_dlssg.dll'
$signature = Get-AuthenticodeSignature -LiteralPath $runtime
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'CN=NVIDIA Corporation,') {
	throw 'Invalid NVIDIA signature on nvngx_dlssg.dll'
}

New-Item -ItemType Directory -Force -Path $out | Out-Null
$obj = Join-Path $PSScriptRoot '..\obj\Ngx'
New-Item -ItemType Directory -Force -Path $obj | Out-Null
& cl.exe /nologo /std:c++17 /EHsc /O2 /MT /W4 /LD "/I$root\include" "$PSScriptRoot\Dlssg.cpp" "/Fo:$obj\Dlssg.obj" "/Fe:$out\UpscaleBuddy.Dlssg.dll" /link "/IMPLIB:$obj\Dlssg.lib" "$lib\x64\nvsdk_ngx_s.lib" user32.lib advapi32.lib shell32.lib
if ($LASTEXITCODE) { throw 'DLSSG build failed' }
Copy-Item -LiteralPath $runtime -Destination $out
Copy-Item -LiteralPath "$root\LICENSE.txt" -Destination "$out\LICENSE-NVIDIA.txt"
