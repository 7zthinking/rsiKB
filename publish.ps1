param([string]$Version = "")

$ErrorActionPreference = "Stop"

# 版本覆盖（CI 发版用）：传 -Version 0.5.1 会以 -p:Version 覆盖 Directory.Build.props 的默认版本
$VersionArgs = @()
if ($Version) { $VersionArgs = @("-p:Version=$Version") }

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Dotnet = Join-Path $Root ".dotnet/dotnet.exe"
if (-not (Test-Path $Dotnet)) { $Dotnet = "dotnet" }

$Proj   = Join-Path $Root "src/KBEA.App/KBEA.App.csproj"
$WorkerProj = Join-Path $Root "src/KBEA.Worker/KBEA.Worker.csproj"
$PortDir = Join-Path $Root "artifacts/KBEA-Portable"
$LightDir = Join-Path $Root "artifacts/KBEA-Light"

# ---- 品牌图标：branding/logo.png → artifacts/branding/branding-app.ico（构建前生成）----
# csproj 检测到该文件就以它作为 ApplicationIcon 嵌入 exe（文件资源管理器/任务栏默认图标）；
# 没有 branding/logo.png 或解析失败时删除生成物，exe 回落内置 Assets\app.ico。
$BrandLogo = Join-Path $Root "branding/logo.png"
$BrandIcoDir = Join-Path $Root "artifacts/branding"
$BrandIco = Join-Path $BrandIcoDir "branding-app.ico"
if (Test-Path $BrandIco) { Remove-Item $BrandIco -Force }
if (Test-Path $BrandLogo) {
    try {
        Add-Type -AssemblyName System.Drawing
        $src = [System.Drawing.Image]::FromFile($BrandLogo)
        # 从 logo 尺寸向下取整生成一组标准尺寸（PNG 帧，Vista+ 全支持）
        $min = [Math]::Min($src.Width, $src.Height)
        $sizes = @(256, 128, 64, 48, 32, 24, 16) | Where-Object { $_ -le $min }
        if ($sizes.Count -gt 0) {
            New-Item -ItemType Directory -Force -Path $BrandIcoDir | Out-Null
            $frames = @()
            foreach ($s in $sizes) {
                $bmp = New-Object System.Drawing.Bitmap($s, $s)
                $g = [System.Drawing.Graphics]::FromImage($bmp)
                $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $g.DrawImage($src, 0, 0, $s, $s)
                $g.Dispose()
                $ms = New-Object System.IO.MemoryStream
                $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
                $bmp.Dispose()
                $frames += ,@($s, $ms.ToArray())
                $ms.Dispose()
            }
            $src.Dispose()

            # 组装 ICO 容器：ICONDIR(6B) + ICONDIRENTRY(16B)*n + 各 PNG 帧
            $ico = New-Object System.IO.MemoryStream
            $bw = New-Object System.IO.BinaryWriter($ico)
            $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$frames.Count)
            $offset = 6 + 16 * $frames.Count
            foreach ($f in $frames) {
                $edge = if ($f[0] -ge 256) { 0 } else { $f[0] }
                $bw.Write([byte]$edge); $bw.Write([byte]$edge)
                $bw.Write([byte]0); $bw.Write([byte]0)
                $bw.Write([uint16]1); $bw.Write([uint16]32)
                $bw.Write([uint32]$f[1].Length)
                $bw.Write([uint32]$offset)
                $offset += $f[1].Length
            }
            foreach ($f in $frames) { $bw.Write($f[1]) }
            $bw.Flush()
            [System.IO.File]::WriteAllBytes($BrandIco, $ico.ToArray())
            $bw.Dispose(); $ico.Dispose()
            Write-Host "  => branding-app.ico (logo.png, $($frames.Count) 尺寸)" -ForegroundColor Green
        } else {
            $src.Dispose()
            Write-Host "  => branding/logo.png 过小，跳过 exe 图标生成" -ForegroundColor Yellow
        }
    } catch {
        Write-Host "  => exe 图标生成失败（回落内置图标）：$($_.Exception.Message)" -ForegroundColor Yellow
    }
}

# ---- Portable: 单文件 self-contained（给最终用户）----
Write-Host "`n[1/7] Publishing Portable (single-file self-contained)..." -ForegroundColor Cyan
& $Dotnet publish $Proj `
    --configuration Release --runtime win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false --output $PortDir @VersionArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

foreach ($File in @("LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.md")) {
    Copy-Item (Join-Path $Root $File) (Join-Path $PortDir $File) -Force
}
Copy-Item (Join-Path $Root "packaging/Portable-Readme.txt") (Join-Path $PortDir "使用说明.txt") -Force
Write-Host "  => $PortDir/KBEA.exe" -ForegroundColor Green

# ---- 品牌固化配置：branding/ 随两个产物分发（发行方改 branding.yaml + logo.png 即可换品牌）----
foreach ($Dir in @($PortDir, $LightDir)) {
    $BrandDir = Join-Path $Dir "branding"
    New-Item -ItemType Directory -Force -Path $BrandDir | Out-Null
    Copy-Item (Join-Path $Root "branding/*") $BrandDir -Force
}
Write-Host "  => branding/ (branding.yaml + logo.png)" -ForegroundColor Green

# ---- 发行方默认启用策略：plugins.defaults.json 随两个产物分发（决定开箱默认启用哪些插件）----
foreach ($Dir in @($PortDir, $LightDir)) {
    Copy-Item (Join-Path $Root "packaging/plugins.defaults.json") $Dir -Force
}
Write-Host "  => plugins.defaults.json (开箱默认启用的插件)" -ForegroundColor Green

# ---- Light: 多文件 self-contained（方便逐个签名 + 开发调试）----
Write-Host "`n[2/7] Publishing Light (multi-file self-contained)..." -ForegroundColor Cyan
& $Dotnet publish $Proj `
    --configuration Release --runtime win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -p:DebugType=None -p:DebugSymbols=false --output $LightDir @VersionArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "  => $LightDir ($((Get-ChildItem $LightDir -Recurse -File).Count) files)" -ForegroundColor Green

# ---- 语言包裁剪：只保留中英文，其余卫星程序集按需再打包 ----
# 卫星程序集（<culture>/<asm>.resources.dll）只影响 UI 文案，缺失时运行时自动回退到中性语言（英文）。
# 多语言目录每个 17 个文件，全留会让 Light 产物和签名文件数虚高约 40%。
# 需要更多语言时在 $KeepCultures 里加一项即可（目录名与 .NET culture 名一致）。
$KeepCultures = @('zh-Hans', 'zh-Hant')
$Pruned = @()
foreach ($CultureDir in Get-ChildItem $LightDir -Directory -ErrorAction SilentlyContinue) {
    if ($KeepCultures -contains $CultureDir.Name) { continue }
    # 只裁剪「纯卫星程序集目录」：目录里全是 *.resources.dll 才删，避免误伤 plugins/runtimes/Assets
    $Satellites = Get-ChildItem $CultureDir.FullName -Filter *.dll -File -ErrorAction SilentlyContinue
    if (-not $Satellites) { continue }
    if ($Satellites | Where-Object { $_.Name -notlike '*.resources.dll' }) { continue }
    Remove-Item $CultureDir.FullName -Recurse -Force
    $Pruned += $CultureDir.Name
}
if ($Pruned.Count -gt 0) {
    Write-Host "  => 裁剪语言包: $($Pruned -join ', ')（保留 $($KeepCultures -join ', ')）" -ForegroundColor Yellow
} else {
    Write-Host "  => 语言包无需裁剪（保留 $($KeepCultures -join ', ')）" -ForegroundColor DarkGray
}

# ---- Worker: 后台元数据服务（独立进程，单文件 self-contained）----
Write-Host "`n[3/7] Publishing Worker (single-file self-contained)..." -ForegroundColor Cyan
& $Dotnet publish $WorkerProj `
    --configuration Release --runtime win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false --output $PortDir @VersionArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "  => $PortDir/KBEA.Worker.exe" -ForegroundColor Green

# Light 版同样放一份 Worker，前端按相对路径拉起
& $Dotnet publish $WorkerProj `
    --configuration Release --runtime win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false --output $LightDir @VersionArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "  => $LightDir/KBEA.Worker.exe" -ForegroundColor Green

# ---- Git plugin: copy P2 Git plugin to both artifacts' plugins/kbea-plugin-git ----
# Host contract (KBEA.Core.dll) must NOT be copied (same rule as Sample plugin).
# GitService now uses system git CLI exclusively (no LibGit2Sharp / native git2
# dependency, supports SHA-256 object format); drop stale files from earlier builds.
Write-Host "`n[4/7] Copying git plugin..." -ForegroundColor Cyan
& $Dotnet build (Join-Path $Root "src/KBEA.Plugin.Git/KBEA.Plugin.Git.csproj") --configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$GitOut = Join-Path $Root "src/KBEA.Plugin.Git/bin/Release/net8.0"
foreach ($Dir in @($PortDir, $LightDir)) {
    $PluginDir = Join-Path $Dir "plugins/kbea-plugin-git"
    New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null
    Copy-Item (Join-Path $GitOut "plugin.json") $PluginDir -Force
    Copy-Item (Join-Path $GitOut "KBEA.Plugin.Git.dll") $PluginDir -Force
    # Clean up legacy LibGit2Sharp artifacts from incremental builds
    foreach ($Legacy in @("LibGit2Sharp.dll", "git2-3f4182d.dll")) {
        $LegacyPath = Join-Path $PluginDir $Legacy
        if (Test-Path $LegacyPath) { Remove-Item $LegacyPath -Force }
    }
    $LegacyNative = Join-Path $PluginDir "runtimes"
    if (Test-Path $LegacyNative) { Remove-Item $LegacyNative -Recurse -Force }
}
Write-Host "  => plugins/kbea-plugin-git" -ForegroundColor Green

# ---- Wiki plugin: P3 知识 WIKI 插件拷到两个 artifacts 的 plugins/kbea-plugin-wiki ----
# 插件只带自己的 plugin.json + 入口 DLL（无第三方依赖）：宿主契约（KBEA.Core）由宿主进程提供，不能拷。
Write-Host "`n[5/7] Copying wiki plugin..." -ForegroundColor Cyan
& $Dotnet build (Join-Path $Root "src/KBEA.Plugin.Wiki/KBEA.Plugin.Wiki.csproj") --configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$WikiOut = Join-Path $Root "src/KBEA.Plugin.Wiki/bin/Release/net8.0"
foreach ($Dir in @($PortDir, $LightDir)) {
    $PluginDir = Join-Path $Dir "plugins/kbea-plugin-wiki"
    New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null
    Copy-Item (Join-Path $WikiOut "plugin.json") $PluginDir -Force
    Copy-Item (Join-Path $WikiOut "KBEA.Plugin.Wiki.dll") $PluginDir -Force
}
Write-Host "  => plugins/kbea-plugin-wiki" -ForegroundColor Green

# ---- Sample plugin: 打样插件（P1 验收用）拷到两个 artifacts 的 plugins/kbea-plugin-sample ----
# 插件只带自己的 plugin.json + 入口 DLL：宿主契约（KBEA.Core）由宿主进程提供，
# 不能拷插件目录里的 KBEA.Core.dll 副本，否则 ALC 内会加载出第二份类型导致转换失败。
Write-Host "`n[6/7] Copying sample plugin..." -ForegroundColor Cyan
& $Dotnet build (Join-Path $Root "src/KBEA.Plugin.Sample/KBEA.Plugin.Sample.csproj") --configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$SampleOut = Join-Path $Root "src/KBEA.Plugin.Sample/bin/Release/net8.0"
foreach ($Dir in @($PortDir, $LightDir)) {
    $PluginDir = Join-Path $Dir "plugins/kbea-plugin-sample"
    New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null
    Copy-Item (Join-Path $SampleOut "plugin.json") $PluginDir -Force
    Copy-Item (Join-Path $SampleOut "KBEA.Plugin.Sample.dll") $PluginDir -Force
}
Write-Host "  => plugins/kbea-plugin-sample" -ForegroundColor Green

# ---- Tag plugin: 标签插件拷到两个 artifacts 的 plugins/kbea-plugin-tag ----
# 插件只带自己的 plugin.json + 入口 DLL（无第三方依赖）：宿主契约（KBEA.Core）由宿主进程提供，不能拷。
Write-Host "`n[7/7] Copying tag plugin..." -ForegroundColor Cyan
& $Dotnet build (Join-Path $Root "src/KBEA.Plugin.Tag/KBEA.Plugin.Tag.csproj") --configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$TagOut = Join-Path $Root "src/KBEA.Plugin.Tag/bin/Release/net8.0"
foreach ($Dir in @($PortDir, $LightDir)) {
    $PluginDir = Join-Path $Dir "plugins/kbea-plugin-tag"
    New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null
    Copy-Item (Join-Path $TagOut "plugin.json") $PluginDir -Force
    Copy-Item (Join-Path $TagOut "KBEA.Plugin.Tag.dll") $PluginDir -Force
}
Write-Host "  => plugins/kbea-plugin-tag" -ForegroundColor Green

# ---- 清理产物里已下线插件的残留目录（插件被移除后旧目录会留在产物中）----
foreach ($Dir in @($PortDir, $LightDir)) {
    $PluginsDir = Join-Path $Dir "plugins"
    if (-not (Test-Path $PluginsDir)) { continue }
    foreach ($Stale in @("kbea-plugin-rsync")) {
        $StaleDir = Join-Path $PluginsDir $Stale
        if (Test-Path $StaleDir) {
            Remove-Item $StaleDir -Recurse -Force
            Write-Host "  => 清理残留插件目录: $Stale" -ForegroundColor Yellow
        }
    }
}

# ---- 清理旧的 framework-dependent 遗留 ----
Write-Host "`nDone." -ForegroundColor Cyan
Write-Host "Portable: $PortDir ($([math]::Round((Get-Item "$PortDir\KBEA.exe").Length/1MB, 1)) MB single-file)"
Write-Host "Light   : $LightDir ($([math]::Round((Get-ChildItem $LightDir -Recurse -File | Measure-Object Length -Sum).Sum/1MB, 1)) MB multi-file)"
Write-Host ""
Write-Host "Next: run sign.bat to code-sign both artifacts."

