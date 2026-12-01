@echo off

rem Outer wrapper: stream the inner build live while mirroring the transcript to build-output.txt.
rem PowerShell Tee-Object preserves live progress and a complete failure transcript at the same time.
rem The last transcript (success or failure) is kept at build-output.txt for post-mortems and warning baselines.
if /I "%~1"=="--glide-captured" (
  shift
  goto :captured_entry
)

setlocal EnableExtensions EnableDelayedExpansion
set "GLIDE_WRAPPER_NO_PAUSE=0"
for %%A in (%*) do if /I "%%~A"=="--no-pause" set "GLIDE_WRAPPER_NO_PAUSE=1"
set "GLIDE_BUILD_LOG=%~dp0build-output.txt"
if exist "%GLIDE_BUILD_LOG%" del /q "%GLIDE_BUILD_LOG%" >nul 2>nul

echo Glide build running. Output is live and mirrored to build-output.txt...
powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\build-live.ps1" -BuildScript "%~f0" -LogPath "%GLIDE_BUILD_LOG%" -ForwardArgsLine "%*"
set "GLIDE_WRAPPER_RC=%errorlevel%"
rem The transcript of the last build is always kept (overwritten by the next build); it is never copied to the clipboard.

if not "%GLIDE_WRAPPER_RC%"=="0" (
  if not exist "%GLIDE_BUILD_LOG%" (
    >"%GLIDE_BUILD_LOG%" echo Glide build wrapper failed before the normal transcript could be created.
    >>"%GLIDE_BUILD_LOG%" echo Exit code: %GLIDE_WRAPPER_RC%
    >>"%GLIDE_BUILD_LOG%" echo Command: powershell build-live.ps1
  )
  echo.
  echo ============================================================
  echo   FULL FAILURE TRANSCRIPT: build-output.txt
  echo ============================================================
  if not "%GLIDE_WRAPPER_NO_PAUSE%"=="1" pause
)
exit /b %GLIDE_WRAPPER_RC%

:captured_entry
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"
rem Single-source the product version from Directory.Build.props so build banners, deliverable
rem names and fixture identities can never drift from the assembly metadata again.
set "GLIDE_VERSION="
for /f "tokens=3 delims=<>" %%V in ('findstr /r /c:"^ *<Version>" "Directory.Build.props"') do set "GLIDE_VERSION=%%V"
title Glide %GLIDE_VERSION%

set "GLIDE_AOT=0"
if /I "%GLIDE_FORCE_FAST%"=="1" (set "GLIDE_FAST=1") else (set "GLIDE_FAST=0")
set "GLIDE_NO_PAUSE=0"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1"
set "NUGET_XMLDOC_MODE=skip"
set "GLIDE_BUILD_RC="

rem The solution is authored for Any CPU. Normalize these properties so an inherited
rem developer-shell Platform/Configuration value cannot select the invalid Debug|x64
rem solution configuration during restore, build or test.
set "Platform=Any CPU"
set "Configuration=Release"

:parse_args
if "%~1"=="" goto :args_done
if /I "%~1"=="aot" set "GLIDE_AOT=1"
if /I "%~1"=="fast" set "GLIDE_FAST=1"
if /I "%~1"=="--no-pause" set "GLIDE_NO_PAUSE=1"
shift
goto :parse_args

:args_done
rem Installer/diagnostic builds may force fast mode through the environment.
rem This avoids argument-forwarding quirks through the PowerShell live-log wrapper.
if /I "%GLIDE_FORCE_FAST%"=="1" set "GLIDE_FAST=1"
echo.
echo ============================================================
echo   Glide %GLIDE_VERSION%
echo ============================================================
echo.
if "%GLIDE_AOT%"=="1" (
  echo ERROR: The optional AOT build is currently disabled.
  echo Reason: the embedded Windows Explorer host uses built-in COM interop ^(ComImport/Activator/Marshal^) which Windows NativeAOT does not support.
  echo Use the ordinary non-AOT build while Explorer COM is migrated to an AOT-compatible ComWrappers path.
  set "GLIDE_BUILD_RC=2"
  goto :fail
)
if "%GLIDE_FAST%"=="1" echo   FAST DEV MODE: compile + publish; tests/fixture regeneration skipped when safe.
echo   Incremental caches: native\Glide.Native\build + managed bin/obj + NuGet global cache
echo.
echo Cleaning generated build outputs and caches...
for %%D in (".artifacts" "artifacts\diagnostic-fixtures" "native\Glide.Native\build" "dist" "dist-fixed" "dist-installer") do (
  if exist "%%~D" rmdir /s /q "%%~D"
  if exist "%%~D" (
    echo ERROR: Could not remove generated directory %%~D. Close any running Glide/build process and retry.
    set "GLIDE_BUILD_RC=1"
    goto :fail
  )
)
if exist "codecs\codecs.index.json" del /q "codecs\codecs.index.json"
rem Remove every prior portable deliverable (any version) so stale, mislabeled archives can
rem never accumulate next to the current release.
del /q "Glide-*.exe" >nul 2>nul
del /q "Glide-*-Portable.zip" >nul 2>nul
del /q "Glide-Zero-Context-Handover.zip" >nul 2>nul
call :progress 2 "Preflight"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo ERROR: .NET SDK not found. Install .NET 10 SDK x64, then rerun.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)
rem global.json pins the .NET 10 SDK band (rollForward latestFeature). Fail with a clear message
rem instead of the generic global.json resolver error when only older SDKs are installed.
dotnet --list-sdks 2>nul | findstr /b /c:"10." >nul
if errorlevel 1 (
  echo ERROR: No .NET 10 SDK found ^(dotnet --list-sdks^). Install .NET 10 SDK x64, then rerun.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)

rem Bundled optional codec provider (AVIF/HEIC/JXL/JPEG 2000). Built once from pinned, verified
rem upstream sources by tools\build-codecs.ps1 and cached under LOCALAPPDATA\Glide-build-cache;
rem source handover ZIPs carry no DLLs, so a fresh checkout builds it here.
if not exist "codecs\glidecodecs.dll" (
  echo Building bundled codec provider ^(first run fetches pinned sources; cached afterwards^)...
  powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\build-codecs.ps1"
  if errorlevel 1 (
    echo ERROR: Could not build the bundled codec provider ^(tools\build-codecs.ps1^).
    set "GLIDE_BUILD_RC=1"
    goto :fail
  )
)

rem Explorer thumbnail codec library (camera RAW, EXR, DICOM/NIfTI/FITS/PFM, ORA/KRA/PDN/XCF, GPU textures,
rem ZIP PSD): Glide's managed decoders as a NativeAOT DLL, src\Glide.ThumbnailCodecs. Rebuilt every run from
rem the current sources and published to codecs\glidemanaged.dll BEFORE the thumbnail provider is built,
rem because the provider pins the SHA-256 of both codec libraries at build time. It has no .glidecodec.json
rem manifest, so codecs.index.json never lists it and the viewer's decode routing is unchanged.
echo Building Explorer thumbnail codec library ^(NativeAOT^)...
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
if exist "artifacts\glidemanaged-publish" rmdir /s /q "artifacts\glidemanaged-publish"
dotnet publish src\Glide.ThumbnailCodecs\Glide.ThumbnailCodecs.csproj -c Release -r win-x64 -o "artifacts\glidemanaged-publish" -nologo
if errorlevel 1 (
  echo ERROR: Could not build the Explorer thumbnail codec library ^(src\Glide.ThumbnailCodecs^).
  set "GLIDE_BUILD_RC=1"
  goto :fail
)
if not exist codecs mkdir codecs
copy /y "artifacts\glidemanaged-publish\glidemanaged.dll" "codecs\glidemanaged.dll" >nul
if errorlevel 1 (
  echo ERROR: Could not stage codecs\glidemanaged.dll.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)

if exist codecs (
  echo Generating lazy codec routing index...
  powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\generate-codec-index.ps1" -CodecDirectory "codecs"
  if errorlevel 1 (
    set "GLIDE_BUILD_RC=!errorlevel!"
    goto :fail
  )
)

if exist native\Glide.Native\CMakeLists.txt (
  where cmake >nul 2>nul
  if errorlevel 1 (
    echo ERROR: CMake is required for the TIFF decoder bridge. The declared TIFF support cannot ship without Glide.Native.dll.
    set "GLIDE_BUILD_RC=1"
    goto :fail
  ) else (
    call :progress 8 "Native configure/toolchain validation"

    rem The Visual Studio generator is the normal Windows path. Some managed developer
    rem environments expose PATH and Path as duplicate case variants; MSBuild then refuses
    rem to launch CL.exe. Allow the caller to select the installed Ninja toolchain for that
    rem environment without changing the shipped native target or output layout.
    set "GLIDE_NATIVE_NINJA=0"
    if /I "%GLIDE_NATIVE_GENERATOR%"=="Ninja" set "GLIDE_NATIVE_NINJA=1"
    if "!GLIDE_NATIVE_NINJA!"=="1" (
      where ninja >nul 2>nul
      if errorlevel 1 (
        echo ERROR: GLIDE_NATIVE_GENERATOR=Ninja was requested but ninja.exe was not found on PATH.
        set "GLIDE_BUILD_RC=1"
        goto :fail
      )
    )

    rem Validate the reusable native cache by generator/platform, not by looking for
    rem CMAKE_CXX_COMPILER in CMakeCache.txt. Visual Studio generators do not reliably
    rem expose that variable there; compiler metadata is normally stored under CMakeFiles.
    rem A mismatched copied cache is reset, while a valid VS x64 cache stays incremental.
    set "GLIDE_NATIVE_CACHE=native\Glide.Native\build\CMakeCache.txt"
    if exist "!GLIDE_NATIVE_CACHE!" (
      set "GLIDE_CACHED_GENERATOR="
      set "GLIDE_CACHED_PLATFORM="
      for /f "tokens=1,* delims==" %%A in ('findstr /b /c:"CMAKE_GENERATOR:INTERNAL=" "!GLIDE_NATIVE_CACHE!" 2^>nul') do set "GLIDE_CACHED_GENERATOR=%%B"
      for /f "tokens=1,* delims==" %%A in ('findstr /b /c:"CMAKE_GENERATOR_PLATFORM:INTERNAL=" "!GLIDE_NATIVE_CACHE!" 2^>nul') do set "GLIDE_CACHED_PLATFORM=%%B"
      set "GLIDE_RESET_NATIVE_CACHE=0"
      if defined GLIDE_CACHED_GENERATOR (
        if "!GLIDE_NATIVE_NINJA!"=="1" (
          if /I not "!GLIDE_CACHED_GENERATOR!"=="Ninja" set "GLIDE_RESET_NATIVE_CACHE=1"
        ) else (
          echo !GLIDE_CACHED_GENERATOR! | findstr /i /c:"Visual Studio" >nul
          if errorlevel 1 set "GLIDE_RESET_NATIVE_CACHE=1"
        )
      )
      if "!GLIDE_NATIVE_NINJA!"=="0" if defined GLIDE_CACHED_PLATFORM if /I not "!GLIDE_CACHED_PLATFORM!"=="x64" set "GLIDE_RESET_NATIVE_CACHE=1"
      if "!GLIDE_RESET_NATIVE_CACHE!"=="1" (
        echo [1/8] Native CMake cache targets a different generator/platform; resetting it...
        rmdir /s /q "native\Glide.Native\build"
      )
    )

    echo [1/8] Configuring/refreshing native bridge for x64...
    if "!GLIDE_NATIVE_NINJA!"=="1" (
      cmake -G Ninja -S native\Glide.Native -B native\Glide.Native\build -DCMAKE_BUILD_TYPE=Release
    ) else (
      cmake -S native\Glide.Native -B native\Glide.Native\build -A x64
    )
    if errorlevel 1 (
      echo ERROR: Native configure failed. If Visual Studio Build Tools was recently upgraded, delete native\Glide.Native\build and rerun.
      set "GLIDE_BUILD_RC=!errorlevel!"
      goto :fail
    )

    rem A successful Visual Studio configure already proves that CMake resolved the
    rem requested x64 toolchain. The following build is the authoritative compiler/linker
    rem validation and gives the real MSVC diagnostic if that toolchain is incomplete.
    if "!GLIDE_NATIVE_NINJA!"=="1" (echo       CMake accepted the Ninja x64 native toolchain.) else (echo       CMake accepted the Visual Studio x64 native toolchain.)

    call :progress 18 "Native incremental build"
    echo [2/8] Building native bridge ^(parallel, incremental^)...
    cmake --build native\Glide.Native\build --config Release --parallel %NUMBER_OF_PROCESSORS%
    if errorlevel 1 (
      set "GLIDE_BUILD_RC=!errorlevel!"
      goto :fail
    )
    rem Resolve the native DLL from the actual CMake output directory. Different
    rem generators/toolchains may place Release output under build\Release or
    rem directly under build. Do not fail a successful link because of layout.
    set "GLIDE_NATIVE_DLL="
    if exist "native\Glide.Native\build\Release\Glide.Native.dll" set "GLIDE_NATIVE_DLL=%CD%\native\Glide.Native\build\Release\Glide.Native.dll"
    if not defined GLIDE_NATIVE_DLL if exist "native\Glide.Native\build\Glide.Native.dll" set "GLIDE_NATIVE_DLL=%CD%\native\Glide.Native\build\Glide.Native.dll"
    if not defined GLIDE_NATIVE_DLL (
      for /f "delims=" %%F in ('dir /b /s /a-d "native\Glide.Native\build\Glide.Native.dll" 2^>nul') do if not defined GLIDE_NATIVE_DLL set "GLIDE_NATIVE_DLL=%%~fF"
    )
    if not defined GLIDE_NATIVE_DLL (
      echo ERROR: Native build reported success but Glide.Native.dll could not be located under native\Glide.Native\build.
      set "GLIDE_BUILD_RC=1"
      goto :fail
    )
    echo       Native bridge: !GLIDE_NATIVE_DLL!
  )
)

if exist native\Glide.ShellThumbnail\CMakeLists.txt (
  where cmake >nul 2>nul
  if errorlevel 1 (
    echo ERROR: CMake is required for the Explorer thumbnail provider.
    set "GLIDE_BUILD_RC=1"
    goto :fail
  ) else (
    call :progress 24 "Explorer thumbnail provider"
    echo [2b/8] Building Explorer thumbnail provider ^(parallel, incremental^)...
    cmake -S native\Glide.ShellThumbnail -B native\Glide.ShellThumbnail\build -A x64
    if errorlevel 1 (
      echo ERROR: Explorer thumbnail provider configure failed.
      set "GLIDE_BUILD_RC=!errorlevel!"
      goto :fail
    )
    cmake --build native\Glide.ShellThumbnail\build --config Release --parallel %NUMBER_OF_PROCESSORS%
    if errorlevel 1 (
      echo ERROR: Explorer thumbnail provider build failed.
      set "GLIDE_BUILD_RC=!errorlevel!"
      goto :fail
    )
    if not exist "native\Glide.ShellThumbnail\build\Release\Glide.ShellThumbnail.dll" (
      echo ERROR: Explorer thumbnail provider reported success but Glide.ShellThumbnail.dll is missing.
      set "GLIDE_BUILD_RC=1"
      goto :fail
    )
    echo       Thumbnail provider: native\Glide.ShellThumbnail\build\Release\Glide.ShellThumbnail.dll
  )
)

call :progress 32 "Managed restore/build"
echo [3/8] Restoring and building managed solution ^(incremental / multiprocess^)...
dotnet restore Glide.sln
if errorlevel 1 (
  set "GLIDE_BUILD_RC=!errorlevel!"
  goto :fail
)
dotnet build Glide.sln -c Release --no-restore -m -p:BuildInParallel=true
if errorlevel 1 (
  set "GLIDE_BUILD_RC=!errorlevel!"
  goto :fail
)

if "%GLIDE_FAST%"=="1" (
  call :progress 52 "Fast mode: validation skipped"
  echo [4/8] Core tests skipped in fast mode.
  echo [5/8] Input tests skipped in fast mode.
  echo [6/8] Headless diagnostics skipped in fast mode.
) else (
  call :progress 48 "Core + Input + Explorer tests (parallel)"
  echo [4-5/8] Running Core, Input and Explorer test projects in parallel...
  rem Capture the exit code on the very next line: any command in between (even echo/call) can reset
  rem it, and a non-zero code from the parallel run must stop the build before .artifacts\stage\ is deleted.
  dotnet test Glide.sln -c Release --no-build -m -p:BuildInParallel=true
  set "GLIDE_TEST_RC=!errorlevel!"
  if not "!GLIDE_TEST_RC!"=="0" (
    echo ERROR: Core/Input/Explorer tests failed ^(exit code !GLIDE_TEST_RC!^). Publish skipped; .artifacts\stage\ left untouched.
    set "GLIDE_BUILD_RC=!GLIDE_TEST_RC!"
    goto :fail
  )

  call :progress 66 "Headless diagnostics"
  echo [6/8] Running headless diagnostics self-test...
  dotnet run --project src\Glide.App\Glide.App.csproj -c Release --no-build -- --diagnostics self-test
  if errorlevel 1 (
    set "GLIDE_BUILD_RC=!errorlevel!"
    goto :fail
  )
)

call :progress 78 "Publishing"
echo [7/8] Publishing...
if not "%GLIDE_FAST%"=="1" if exist ".artifacts\stage" rmdir /s /q ".artifacts\stage"
if "%GLIDE_FAST%"=="1" if not exist ".artifacts\stage" mkdir ".artifacts\stage"
rem NativeAOT: Glide.exe needs no installed .NET. The linker step locates MSVC through vswhere.
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
dotnet publish src\Glide.App\Glide.App.csproj -c Release -r win-x64 --self-contained true -p:PublishAot=true -o ".artifacts\stage"
set "GLIDE_PUBLISH_RC=!errorlevel!"
if not "!GLIDE_PUBLISH_RC!"=="0" (
  echo ERROR: dotnet publish failed ^(exit code !GLIDE_PUBLISH_RC!^).
  set "GLIDE_BUILD_RC=!GLIDE_PUBLISH_RC!"
  goto :fail
)
if not exist ".artifacts\stage\Glide.exe" (
  echo ERROR: dotnet publish reported success but .artifacts\stage\Glide.exe is missing.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)
rem 5.2.7: Glide.pdb (NativeAOT) stays in the stage until tools\archive-symbols.ps1 moves it to symbols\VERSION\ below.

rem Licence files ship in .artifacts\stage\ so the installer (built from .artifacts\stage\) carries them.
copy /y "LICENSE" ".artifacts\stage\LICENSE" >nul
if errorlevel 1 (
  echo ERROR: Could not stage LICENSE into the staging folder.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)
copy /y "THIRD-PARTY-NOTICES.md" ".artifacts\stage\THIRD-PARTY-NOTICES.md" >nul
if errorlevel 1 (
  echo ERROR: Could not stage THIRD-PARTY-NOTICES.md into the staging folder.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)
if exist "licenses" (
  xcopy /e /i /y /q "licenses" ".artifacts\stage\licenses" >nul
  if errorlevel 1 (
    echo ERROR: Could not stage licenses into the staging folder.
    set "GLIDE_BUILD_RC=1"
    goto :fail
  )
)

if not defined GLIDE_NATIVE_DLL (
  if exist "native\Glide.Native\build\Release\Glide.Native.dll" set "GLIDE_NATIVE_DLL=%CD%\native\Glide.Native\build\Release\Glide.Native.dll"
  if not defined GLIDE_NATIVE_DLL if exist "native\Glide.Native\build\Glide.Native.dll" set "GLIDE_NATIVE_DLL=%CD%\native\Glide.Native\build\Glide.Native.dll"
  if not defined GLIDE_NATIVE_DLL for /f "delims=" %%F in ('dir /b /s /a-d "native\Glide.Native\build\Glide.Native.dll" 2^>nul') do if not defined GLIDE_NATIVE_DLL set "GLIDE_NATIVE_DLL=%%~fF"
)
if not defined GLIDE_NATIVE_DLL (
  echo ERROR: Required native bridge missing; refusing to produce a TIFF-capable Glide release.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)
copy /y "!GLIDE_NATIVE_DLL!" ".artifacts\stage\Glide.Native.dll" >nul
if not exist ".artifacts\stage\Glide.Native.dll" (
  echo ERROR: Native bridge copy to the staging folder failed.
  set "GLIDE_BUILD_RC=1"
  goto :fail
)

rem Optional decoder providers (DLL + manifest + license NOTICE + generated index) ship in .artifacts\stage\codecs,
rem before the installer is made. No runtime download.
if exist ".artifacts\stage\codecs" rmdir /s /q ".artifacts\stage\codecs"
if exist "codecs\codecs.index.json" (
  mkdir ".artifacts\stage\codecs"
  copy /y "codecs\codecs.index.json" ".artifacts\stage\codecs\" >nul
  for %%F in ("codecs\*.glidecodec.json") do (
    copy /y "%%~fF" ".artifacts\stage\codecs\" >nul
    rem name.glidecodec.json pairs with name.dll and name.NOTICE.txt
    for %%G in ("%%~nF") do (
      if exist "codecs\%%~nG.dll" copy /y "codecs\%%~nG.dll" ".artifacts\stage\codecs\" >nul
      if exist "codecs\%%~nG.NOTICE.txt" copy /y "codecs\%%~nG.NOTICE.txt" ".artifacts\stage\codecs\" >nul
    )
  )
)
rem The thumbnail codec library has no manifest (the viewer does not route through it); the provider
rem loads it from <app>\codecs by its pinned hash, so it must ship next to the provider's other codecs.
if exist "codecs\glidemanaged.dll" (
  if not exist ".artifacts\stage\codecs" mkdir ".artifacts\stage\codecs"
  copy /y "codecs\glidemanaged.dll" ".artifacts\stage\codecs\" >nul
)

rem Explorer thumbnail provider ships alongside the native bridge. It is optional at runtime: the app
rem simply reports the provider as unavailable when the DLL is absent.
if exist "native\Glide.ShellThumbnail\build\Release\Glide.ShellThumbnail.dll" (
  copy /y "native\Glide.ShellThumbnail\build\Release\Glide.ShellThumbnail.dll" ".artifacts\stage\Glide.ShellThumbnail.dll" >nul
  echo       Thumbnail provider staged.
) else (
  echo WARNING: Glide.ShellThumbnail.dll was not built; Explorer thumbnails will be unavailable.
)

rem 5.2.7 (GitHub issue #7): keep the release symbols, never ship them. Every .pdb is MOVED out of the stage into
rem symbols\VERSION\BUILD\ (BUILD = the PE timestamps of Glide.exe and Glide.Native.dll, so a rebuild never replaces the PDBs
rem of a published build; with the native bridge's PDB and modules.txt: each binary's PE timestamp + SizeOfImage, matching
rem a crash.log "modules=" entry). No binary is kept there. The installer and the portable files are made from the stage.
set "GLIDE_NATIVE_PDB="
for %%P in ("!GLIDE_NATIVE_DLL!") do if exist "%%~dpnP.pdb" set "GLIDE_NATIVE_PDB=%%~dpnP.pdb"
if not defined GLIDE_NATIVE_PDB (
  echo ERROR: Glide.Native.pdb was not produced next to !GLIDE_NATIVE_DLL! ^(CMake Release must build with /Zi /DEBUG^).
  set "GLIDE_BUILD_RC=1"
  goto :fail
)
powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\archive-symbols.ps1" -Stage ".artifacts\stage" -Version "%GLIDE_VERSION%" -NativePdb "!GLIDE_NATIVE_PDB!"
if errorlevel 1 (
  echo ERROR: Could not archive the release symbols ^(tools\archive-symbols.ps1^).
  set "GLIDE_BUILD_RC=1"
  goto :fail
)

rem Optional code signing hook: runs only when a real certificate is configured through
rem GLIDE_SIGN_CERT_THUMBPRINT or GLIDE_SIGN_PFX (see docs\code-signing.md). Without them nothing changes.
set "GLIDE_SIGNING=0"
if defined GLIDE_SIGN_CERT_THUMBPRINT set "GLIDE_SIGNING=1"
if defined GLIDE_SIGN_PFX set "GLIDE_SIGNING=1"
if "!GLIDE_SIGNING!"=="1" (
  echo       Signing staged binaries...
  powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\sign-local.ps1" -Path ".artifacts\stage"
  if errorlevel 1 (
    set "GLIDE_BUILD_RC=!errorlevel!"
    goto :fail
  )
)

rem The only build deliverable is dist-installer\Glide Setup.exe. No portable ZIP and no runnable Glide.exe
rem are left behind: the publish output lives in .artifacts\stage (the installer's source) and is removed
rem at the end of a successful build.
if exist "Glide-%GLIDE_VERSION%.exe" del /q "Glide-%GLIDE_VERSION%.exe"
call :progress 90 "Diagnostic fixtures"
if "%GLIDE_FAST%"=="1" (
  powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\fixture-manifest.ps1" -Mode Validate -Directory "artifacts\diagnostic-fixtures" -Generator ".artifacts\stage\Glide.exe" -SourceIdentity "Glide-%GLIDE_VERSION%" >nul 2>&1
  if errorlevel 1 (
    echo [8/8] Fast fixture cache is absent/stale/partial; regenerating...
    call :generate_diagnostic_fixtures
    if errorlevel 1 goto :fail
  ) else (
    echo [8/8] Reusing manifest-validated diagnostic fixtures in fast mode...
  )
) else (
  echo [8/8] Normal build: regenerating diagnostic fixtures from this exact candidate...
  call :generate_diagnostic_fixtures
  if errorlevel 1 goto :fail
)

rem No symbol file may reach the installer or the portable files (both are made from .artifacts\stage).
dir /s /b ".artifacts\stage\*.pdb" >nul 2>nul
if not errorlevel 1 (
  echo ERROR: A .pdb is in .artifacts\stage; symbols must never ship ^(tools\archive-symbols.ps1 moves them to symbols\%GLIDE_VERSION%^).
  set "GLIDE_BUILD_RC=1"
  goto :fail
)

if /I "%GLIDE_SKIP_INSTALLER%"=="1" (
  call :progress 94 "Installer package skipped"
  echo [9/9] Installer build skipped for nested/portable build.
) else (
  call :progress 94 "Installer package"
  echo [9/9] Building Inno Setup installer...
  set "GLIDE_INSTALLER_PARENT=1"
  call "%~dp0tools\build-installer.cmd" --from-build
  set "GLIDE_INSTALLER_PARENT="
  if errorlevel 1 (
    set "GLIDE_BUILD_RC=!errorlevel!"
    goto :fail
  )
)

echo Packaging clean zero-context handover zip...
powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\package-source.ps1" -Output ".artifacts\Glide-Zero-Context-Handover.zip"
if errorlevel 1 (
  echo WARNING: tools\package-source.ps1 failed, continuing build completion.
)

rem Leave no runnable Glide.exe in the project: drop the staging publish and every Glide.exe the compile/test steps copied under .artifacts.
rem (.artifacts is wiped at the start of every build anyway, so nothing incremental is lost.)
if /I not "%GLIDE_SKIP_INSTALLER%"=="1" (
  if exist ".artifacts\stage" rmdir /s /q ".artifacts\stage"
  if exist ".artifacts\bin\Glide.App\release" rmdir /s /q ".artifacts\bin\Glide.App\release"
  for /r ".artifacts" %%F in (Glide.exe) do if exist "%%F" del /q "%%F" >nul 2>nul
)

call :progress 100 "Complete"
echo.
echo ============================================================
if /I "%GLIDE_SKIP_INSTALLER%"=="1" (
  echo   BUILD COMPLETE - staged publish: .artifacts\stage\ ^(installer skipped by caller^)
) else (
  echo   BUILD COMPLETE
  echo   INSTALLER: dist-installer\Glide Setup.exe
)
echo ============================================================
exit /b 0

:generate_diagnostic_fixtures
if not exist artifacts mkdir artifacts
if exist "artifacts\diagnostic-fixtures" rmdir /s /q "artifacts\diagnostic-fixtures"
.artifacts\stage\Glide.exe --write-diagnostic-fixtures "artifacts\diagnostic-fixtures"
if errorlevel 1 (
  set "GLIDE_BUILD_RC=!errorlevel!"
  exit /b !GLIDE_BUILD_RC!
)
if not exist "artifacts\diagnostic-fixtures" (
  echo ERROR: Diagnostic fixture generation returned success but produced no output directory.
  set "GLIDE_BUILD_RC=1"
  exit /b 1
)
powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\fixture-manifest.ps1" -Mode Write -Directory "artifacts\diagnostic-fixtures" -Generator ".artifacts\stage\Glide.exe" -SourceIdentity "Glide-%GLIDE_VERSION%"
if errorlevel 1 (
  echo ERROR: Diagnostic fixture identity manifest creation/validation failed.
  set "GLIDE_BUILD_RC=!errorlevel!"
  exit /b !GLIDE_BUILD_RC!
)
powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File "tools\fixture-manifest.ps1" -Mode Validate -Directory "artifacts\diagnostic-fixtures" -Generator ".artifacts\stage\Glide.exe" -SourceIdentity "Glide-%GLIDE_VERSION%"
if errorlevel 1 (
  echo ERROR: Generated diagnostic fixtures did not pass identity validation.
  set "GLIDE_BUILD_RC=!errorlevel!"
  exit /b !GLIDE_BUILD_RC!
)
exit /b 0

:progress
set "GLIDE_PROGRESS=%~1"
set "GLIDE_PROGRESS_LABEL=%~2"
title Glide %GLIDE_VERSION% Build - %GLIDE_PROGRESS%%% - %GLIDE_PROGRESS_LABEL%
echo [ %GLIDE_PROGRESS%%% ] %GLIDE_PROGRESS_LABEL%
exit /b 0

:clean_generated
echo Cleaning generated build outputs and caches...
for %%D in (".artifacts" "artifacts\diagnostic-fixtures" "native\Glide.Native\build" "dist" "dist-fixed" "dist-installer") do (
  if exist "%%~D" rmdir /s /q "%%~D"
  if exist "%%~D" (
    echo ERROR: Could not remove generated directory %%~D. Close any running Glide/build process and retry.
    exit /b 1
  )
)
if exist "codecs\codecs.index.json" del /q "codecs\codecs.index.json"
rem Remove every prior portable deliverable (any version) so stale, mislabeled archives can
rem never accumulate next to the current release.
del /q "Glide-*.exe" >nul 2>nul
del /q "Glide-*-Portable.zip" >nul 2>nul
del /q "Glide-Zero-Context-Handover.zip" >nul 2>nul
exit /b 0

:fail
if not defined GLIDE_BUILD_RC set "GLIDE_BUILD_RC=1"
echo.
echo ============================================================
echo   BUILD FAILED - error code %GLIDE_BUILD_RC%
echo ============================================================
echo.
echo The window will stay open so the error output can be copied.
echo Run build.cmd --no-pause from an existing terminal/CI to disable this pause.
if not "%GLIDE_NO_PAUSE%"=="1" pause
exit /b %GLIDE_BUILD_RC%
