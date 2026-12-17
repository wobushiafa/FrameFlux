# Windows x86 FFmpeg 9.0.1 构建说明

本 Dockerfile 使用 MinGW-w64 i686（`i686-w64-mingw32-gcc-posix`）交叉编译与 Android / Linux / Windows x64 资产一致的 `arthenica/FFmpeg` 源码版本：`bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`（`n9.0.1`），直接产出 6 个 FFmpeg 共享库。

构建启用了 D3D11VA、DXVA2、Windows 线程与 Schannel TLS（HTTPS），仅使用 FFmpeg 内置编解码器与滤镜，禁用外部库自动探测且不含 GPL / nonfree 组件；采用 `--enable-version3`（**LGPL-3.0-or-later**）。静态链接 `libgcc` 与 `libwinpthread`，无额外 MinGW 运行时 DLL 依赖。

在具备 Docker 的环境中从仓库根目录执行：

```sh
docker build -t frameflux-ffmpeg9-win-x86 native/build/windows-x86
mkdir -p .verify/windows-x86-ffmpeg9/output
docker run --rm \
  -v "$(pwd)/.verify/windows-x86-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-win-x86 \
  sh -c 'cp -a /out/. /export/'
```

可选将缓存的 `ffmpeg-source.tar.gz`（SHA-256：`fb1931fd4eb29297ee1c1017a24f800c4d8fbea35b4f2aaeb28308a48a9149b4`）放入构建上下文与 Dockerfile 同级目录。完成后将 `output/bin` 中的 6 个 DLL 复制至 `native/artifacts/runtimes/win-x86/native`。

匹配 ABI 家族为：`avcodec 63`、`avformat 63`、`avutil 61`、`swscale 10`、`swresample 7`、`avfilter 12`，切勿混用不同构建的 DLL。
