# Android FFmpeg 9.0.1 构建说明

`arm64-v8a`、`x86_64`、`armeabi-v7a`（NEON）与 `x86` 四套共享库均以 Android API 24 为目标平台，采用 Android NDK `27.3.13750724` 构建，并启用 **OpenSSL 3.5.7（静态链接）** 与 Android 系统 **`libz.so`（`android-zlib`）**，完整支持 `https`、`tls`、`rtmps`、`rtmpts`、`rtsps` 与 gzip 压缩 HTTP/HLS 响应。64 位 ELF LOAD 段（`arm64-v8a`、`x86_64`）均满足 16384 字节（16 KB）对齐；32 位 ABI（`armeabi-v7a`、`x86`）采用标准 4 KB 对齐。包内排除了非 NEON `armv7a`、FFmpegKit 封装库、`avdevice` 与 `libc++_shared.so`。

随包提供的 FFmpeg 源码归档对应提交 `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`（`n9.0.1`），FFmpegKitNext 构建脚本归档对应提交 `5e51b2da4c3593c0f2f9b49f53eeb497d93e39d3`，OpenSSL 源码归档对应 `arthenica/openssl` 标签 `openssl-3.5.7`（Apache 2.0 许可）。解压构建脚本并在包根目录通过 `git apply --unidiff-zero` 应用 `FFMPEG-KIT-NEXT-LOCAL.patch`，配置指向 API 24 与记录版本 NDK 的 `ANDROID_SDK_ROOT` / `ANDROID_NDK_ROOT` 后执行：

```sh
./android.sh --api-level=24 --disable-arch-arm-v7a --enable-lib-openssl --enable-lib-android-zlib --no-archive --skip=ffmpeg-kit
```

请将随包 FFmpeg、OpenSSL 与 `cpu_features` 源码分别放入构建器的 `src/ffmpeg`（建议在 `src/ffmpeg` 内初始化 git 仓库以便多 ABI 间自动还原源码树）、`src/openssl` 与 `src/cpu-features` 目录；构建过程同时使用随包的 `cpu_features` 0.11.0 源码（arthenica 镜像提交 `81d13c49649f0714dd41fb56bb246398b6584085`，Apache 2.0 许可）编译静态 `ndk_compat`。配置中禁用了 GPL、nonfree 与外部编解码库。`build-record.json` 记录了每个分发二进制的配置命令与 SHA-256；从各 API 24 输出目录复制 6 个 FFmpeg 库前请核验 64 位 ABI 的 16 KB LOAD 对齐及 `libavformat` 的 OpenSSL TLS 支持。
