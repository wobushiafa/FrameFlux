# Linux ARM64 FFmpeg 9.0.1 构建说明

本构建基于 Ubuntu 16.04（glibc 2.23 sysroot：`libc6-dev-arm64-cross 2.23-0ubuntu3cross1`、`libgcc-5-dev-arm64-cross`、`binutils-aarch64-linux-gnu 2.26.1`）与 Clang 10.0.0 交叉编译 FFmpeg 9.0.1 源码归档（提交 `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`），**全部 6 个共享库最高 GLIBC 符号版本均为 2.17**（AArch64 Linux 最低原始符号基线），启用运行时 CPU 特性检测（NEON 等），采用纯软件解码构建且无外部硬件加速或 TLS 库依赖，许可为 **LGPL-3.0-or-later**（不含 GPL / nonfree）。

复现构建时请在 Ubuntu 16.04 环境准备 `clang-10` 与上述 ARM64 交叉 sysroot/binutils，解压 FFmpeg 源码归档后按 `build.sh` 执行交叉配置与编译。
