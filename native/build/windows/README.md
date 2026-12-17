# Windows x64 FFmpeg 9.0.1 构建说明

本 Dockerfile 交叉编译与 Android / Linux 资产一致的 `arthenica/FFmpeg` 源码版本：`bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`（`n9.0.1`），直接产出 6 个 FFmpeg 共享库（无需 FFmpegKit 封装库）。

构建启用了 D3D11VA、DXVA2、Windows 线程与 Schannel TLS（HTTPS），仅使用 FFmpeg 内置编解码器与滤镜，禁用外部库自动探测且不含 GPL / nonfree 组件；配合 `--enable-version3` 为 **LGPL-3.0-or-later** 许可。GCC 运行时与 winpthreads 均静态链接，避免依赖额外的 `libwinpthread-1.dll`。

在具备 Docker 的环境（Windows 下可在 WSL2 Linux 发行版中）从仓库根目录执行：

```sh
docker build -t frameflux-ffmpeg9-win-x64 native/build/windows
mkdir -p .verify/windows-ffmpeg9/output
docker run --rm \
  -v "$(pwd)/.verify/windows-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-win-x64 \
  sh -c 'cp -a /out/. /export/'
```

若容器内访问 GitHub 较慢，可预先下载源码归档并命名为 `ffmpeg-source.tar.gz` 放入临时构建上下文与 Dockerfile 同级目录，Dockerfile 会自动校验固定 SHA-256：`fb1931fd4eb29297ee1c1017a24f800c4d8fbea35b4f2aaeb28308a48a9149b4`。

产出的 DLL 位于 `output/bin`（同时记录配置日志、配置头文件、编译器版本、源码版本及 PE 导入导出表）。在 Windows 验证通过后，整套替换至 `native/artifacts/runtimes/win-x64/native`。

匹配 ABI 家族为：`avcodec 63`、`avformat 63`、`avutil 61`、`swscale 10`、`swresample 7`、`avfilter 12`，切勿混用不同构建的 DLL。
