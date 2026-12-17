# Linux ARM64 FFmpeg 9.0.1 构建说明

现有 ARM64 共享库基于随包提供的 FFmpeg 源码归档（提交 `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`），使用 `aarch64-linux-gnu-gcc` 15 及 Debian `libc6-arm64-cross` / `libc6-dev-arm64-cross` `2.36-8cross1` sysroot 构建，最高 glibc 符号版本为 **2.35**，采用软件解码配置（未启用硬件加速）。

复现构建时请安装上述交叉编译工具链与对应版本 sysroot，解压 FFmpeg 源码归档并在解压后的源码目录执行 `build.sh`（保持 sysroot 版本一致以复现 glibc 基线）。
