# PhotinoX on Windows

Both platforms use PhotinoX.Blazor 5.6.0. Linux loads the upstream native library. Windows loads the x64 DLL in this directory, built from [PhotinoX.Native 5.6.0](https://github.com/ivanvoyager/PhotinoX.Native/tree/c2169e8a09d5c03f036de7e99850a0328027d87d) with [windows.patch](windows.patch). NuGet still supplies WebView2Loader.dll.

The patch sets WebView2's memory target to Low when the runtime supports it, keeps the minimize button on the fixed-size window and tells WebView2 when the window is minimized or restored. PhotinoX's managed API does not expose the WebView2 controller. All application behavior and UI stay in the shared .NET project.

## Updating PhotinoX

Keep both package references in FitOSC.csproj and this DLL at the same release. Rebuild the DLL only when updating the native dependency or patch. Use a fresh directory and a Visual Studio 2022 Developer PowerShell with the x64 C++ tools and Windows SDK installed. Run from the FitOSC repository root.

```powershell
$adapter = Resolve-Path FitOSC/PhotinoX
$source = Join-Path $env:TEMP ("PhotinoX-" + [guid]::NewGuid())
git clone https://github.com/ivanvoyager/PhotinoX.Native.git $source
git -C $source checkout --detach c2169e8a09d5c03f036de7e99850a0328027d87d
git -C $source apply "$adapter/windows.patch"
if ($LASTEXITCODE) { throw "Review the native patch before rebuilding." }
msbuild "$source/Photino.Native/Photino.Native.vcxproj" -restore -p:PlatformToolset=v143 -p:Platform=x64 -p:Configuration=Release -p:VerBuild=1
if ($LASTEXITCODE) { throw "Native build failed." }
Copy-Item -LiteralPath "$source/Photino.Native/x64/Release/PhotinoX.Native.dll" -Destination $adapter
Get-FileHash "$adapter/PhotinoX.Native.dll"
```

The checked-in DLL has SHA-256 `fe5db446a8e8cb211bea946f6a13c271543840b80b246ea0f376a7f9a229f188`. A rebuild can have a different hash. Update this record and check the published DLL matches the one here. Verify the dashboard, window controls and memory after warm-up with hardware acceleration enabled. Include all WebView2 child processes in private working set measurements.
