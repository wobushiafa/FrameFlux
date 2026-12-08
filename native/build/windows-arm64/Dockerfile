FROM public.ecr.aws/ubuntu/ubuntu:22.04 AS build

ARG DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
    build-essential ca-certificates curl pkg-config xz-utils make

# The same FFmpeg revision used by the Android, Linux and Windows 9.0.1 assets.
ARG FFMPEG_REVISION=bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa
ARG FFMPEG_SOURCE_SHA256=fb1931fd4eb29297ee1c1017a24f800c4d8fbea35b4f2aaeb28308a48a9149b4
ARG LLVM_MINGW_VERSION=20261202
ARG LLVM_MINGW_ARCHIVE=llvm-mingw-${LLVM_MINGW_VERSION}-ucrt-ubuntu-22.04-x86_64.tar.xz

COPY . /build-input/
RUN if [ -f "/build-input/${LLVM_MINGW_ARCHIVE}" ]; then \
        cp "/build-input/${LLVM_MINGW_ARCHIVE}" "/tmp/${LLVM_MINGW_ARCHIVE}"; \
    else \
        curl --fail --location --retry 3 --connect-timeout 15 --max-time 900 \
        "https://github.com/mstorsjo/llvm-mingw/releases/download/${LLVM_MINGW_VERSION}/${LLVM_MINGW_ARCHIVE}" \
        -o "/tmp/${LLVM_MINGW_ARCHIVE}"; \
    fi \
    && mkdir -p /opt/llvm-mingw \
    && tar -xJf "/tmp/${LLVM_MINGW_ARCHIVE}" --strip-components=1 -C /opt/llvm-mingw \
    && rm -f "/tmp/${LLVM_MINGW_ARCHIVE}"

ENV PATH="/opt/llvm-mingw/bin:${PATH}"

RUN if [ -f /build-input/ffmpeg-source.tar.gz ]; then \
        cp /build-input/ffmpeg-source.tar.gz /tmp/ffmpeg-source.tar.gz; \
    else \
        curl --fail --location --retry 3 --connect-timeout 15 --max-time 900 \
        "https://codeload.github.com/arthenica/FFmpeg/tar.gz/${FFMPEG_REVISION}" \
        -o /tmp/ffmpeg-source.tar.gz; \
    fi \
    && printf '%s  %s\n' "$FFMPEG_SOURCE_SHA256" /tmp/ffmpeg-source.tar.gz | sha256sum -c - \
    && mkdir -p /build/ffmpeg \
    && tar -xzf /tmp/ffmpeg-source.tar.gz --strip-components=1 -C /build/ffmpeg

WORKDIR /build/ffmpeg
RUN ./configure \
    --prefix=/out \
    --target-os=mingw32 --arch=aarch64 --enable-cross-compile \
    --cross-prefix=aarch64-w64-mingw32- \
    --cc=aarch64-w64-mingw32-clang \
    --ar=aarch64-w64-mingw32-ar \
    --ranlib=aarch64-w64-mingw32-ranlib \
    --strip=aarch64-w64-mingw32-strip \
    --nm=aarch64-w64-mingw32-nm \
    --enable-shared --disable-static --enable-version3 \
    --disable-programs --disable-doc --disable-debug --disable-avdevice \
    --disable-autodetect --disable-filter=gfxcapture \
    --enable-w32threads --enable-network \
    --enable-d3d11va --enable-dxva2 --enable-schannel \
    --extra-ldflags="-static-libgcc -static-libstdc++" \
    && mkdir -p /static-runtime \
    && cp /opt/llvm-mingw/aarch64-w64-mingw32/lib/libwinpthread.a /static-runtime/libwinpthread.a \
    && cp /static-runtime/libwinpthread.a /static-runtime/libpthread.a \
    && sed -i 's|^LDFLAGS=|LDFLAGS= -L/static-runtime |' ffbuild/config.mak \
    && make -j"$(nproc)" \
    && make install \
    && cp ffbuild/config.log /out/config.log \
    && cp config.h /out/config.h \
    && cp ffbuild/config.mak /out/config.mak \
    && cp COPYING.GPLv3 COPYING.LGPLv3 /out/ \
    && cp /opt/llvm-mingw/LICENSE.TXT /out/LLVM-MINGW-LICENSE.txt \
    && printf '%s\n' "$FFMPEG_REVISION" > /out/source-revision.txt \
    && sha256sum /tmp/ffmpeg-source.tar.gz > /out/source-archive-sha256.txt \
    && aarch64-w64-mingw32-clang --version > /out/compiler-version.txt \
    && for dll in /out/bin/*.dll; do \
         aarch64-w64-mingw32-objdump -p "$dll" > "$dll.pe.txt"; \
       done \
    && ! grep -iE 'DLL Name:.*(libc\+\+|libunwind|libwinpthread|libgcc)' /out/bin/*.dll.pe.txt

CMD ["/bin/true"]
