# Windows ARM64 FFmpeg 9.0.1 构建说明

本 Dockerfile 使用 `llvm-mingw` 20261202（UCRT，`aarch64-w64-mingw32-clang`）交叉编译与 Android / Linux / Windows x64/x86 资产一致的 `arthenica/FFmpeg` 源码版本：`bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`（`n9.0.1`），直接产出 6 个 FFmpeg 共享库。

构建启用了 D3D11VA、DXVA2、Windows 线程、Schannel TLS（HTTPS）与运行时 CPU 特性检测（NEON / DOTPROD / I8MM / PMULL / SVE / SME），禁用 `gfxcapture`（WinRT C++ 滤镜）与外部库自动探测，静态链接 `libgcc`、`libstdc++` 与 `libwinpthread`，确保产出的 DLL 仅依赖 Windows 系统库（UCRT/Win32）及同级 FFmpeg DLL。采用 `--enable-version3`（**LGPL-3.0-or-later**，不含 GPL / nonfree）。

在具备 Docker 的环境中从仓库根目录执行：

```sh
docker build -t frameflux-ffmpeg9-win-arm64 native/build/windows-arm64
mkdir -p .verify/windows-arm64-ffmpeg9/output
docker run --rm \
  -v "$(pwd)/.verify/windows-arm64-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-win-arm64 \
  sh -c 'cp -a /out/. /export/'
```

可选将缓存的 `ffmpeg-source.tar.gz` 与 `llvm-mingw-20261202-ucrt-ubuntu-22.04-x86_64.tar.xz` 放入构建上下文与 Dockerfile 同级目录。完成后将 `output/bin` 中的 6 个 DLL 复制至 `native/artifacts/runtimes/win-arm64/native`。

匹配 ABI 家族为：`avcodec 63`、`avformat 63`、`avutil 61`、`swscale 10`、`swresample 7`、`avfilter 12`，切勿混用不同构建的 DLL。
