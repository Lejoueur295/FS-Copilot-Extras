@echo off
rem Builds fscopilot-names\modules\FsCopilotNames.wasm with the SDK of MSFS 2024. Visual Studio isn't needed.
rem   build.cmd ["folder of the SDK"]
setlocal
set SDK=%~1
if "%SDK%"=="" set SDK=%MSFS2024_SDK%
if "%SDK%"=="" set SDK=C:\MSFS 2024 SDK
set W=%SDK%\WASM
set L=%W%\wasi-sysroot\lib\wasm32-wasi
pushd "%~dp0"
"%W%\llvm\bin\clang-cl.exe" /nologo /c /O2 /std:c++17 /GS- --target=wasm32-unknown-wasi /clang:--sysroot="%W%\wasi-sysroot" /clang:-mbulk-memory /clang:-fstack-size-section /clang:-fvisibility=hidden /clang:-ffunction-sections /clang:-fdata-sections /clang:-fno-stack-protector /clang:-fno-exceptions /clang:-fms-extensions /clang:-fwritable-strings -Wno-unused-command-line-argument -Wno-everything /D__wasi__ /D_STRING_H_CPLUSPLUS_98_CONFORMANCE_ /D_WCHAR_H_CPLUSPLUS_98_CONFORMANCE_ /D_LIBCPP_HAS_NO_THREADS /D_WINDLL /I"%W%\wasi-sysroot\include\c++\v1" /I"%W%\wasi-sysroot\include" /I"%W%\include" /I"%SDK%\SimConnect SDK\include" names.cpp /Fonames.obj || goto end
"%W%\llvm\bin\wasm-ld.exe" --no-entry --stack-guard-page --allow-undefined --export-dynamic --export malloc --export free --export __wasm_call_ctors --export-table --export mallinfo --export mchunkit_begin --export mchunkit_next --export get_pages_state --export mark_decommit_pages --export GetSimConnectVersion --export GetExtensionVersion --export GetExtensionVersionBuffer --strip-debug --gc-sections -O3 -L "%L%" names.obj -lc++ -lc++abi -lc "%L%\libclang_rt.builtins-wasm32.a" "%W%\WasmVersions\MSFS_WasmVersions.a" -o fscopilot-names\modules\FsCopilotNames.wasm
if errorlevel 1 goto end
rem The simulator loads only what is listed here, with the right size.
powershell -NoProfile -Command "$r=(Resolve-Path 'fscopilot-names').Path; $c=@(Get-ChildItem $r -Recurse -File | Where-Object { $_.Name -notin 'layout.json','manifest.json' } | ForEach-Object { [ordered]@{ path=$_.FullName.Substring($r.Length+1).Replace('\','/'); size=$_.Length; date=$_.LastWriteTimeUtc.ToFileTimeUtc() } }); [IO.File]::WriteAllText(\"$r\layout.json\", (ConvertTo-Json @{ content=$c } -Depth 4))"
:end
set E=%ERRORLEVEL%
del names.obj 2>nul
popd
exit /b %E%
