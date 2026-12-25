FROM public.ecr.aws/ubuntu/ubuntu:16.04

ARG DEBIAN_FRONTEND=noninteractive
RUN dpkg --add-architecture i386 \
    && apt-get update && apt-get install -y --no-install-recommends \
    build-essential ca-certificates curl pkg-config python3 xz-utils bzip2 clang-10 \
    libc6-dev:i386 libgcc-5-dev:i386 libdrm-dev:i386 libgnutls-dev:i386 \
    && ln -sf /usr/bin/clang-10 /usr/local/bin/clang \
    && printf '#!/bin/sh\nexec /usr/local/bin/clang --target=i686-linux-gnu -m32 -fuse-ld=/usr/bin/x86_64-linux-gnu-ld.bfd -Wno-unused-command-line-argument "$@"\n' > /usr/local/bin/cc-i386 \
    && chmod +x /usr/local/bin/cc-i386

ARG NASM_VERSION=2.16.03
RUN curl --fail --location --retry 3 --connect-timeout 15 --max-time 300 \
        "https://www.nasm.us/pub/nasm/releasebuilds/${NASM_VERSION}/nasm-${NASM_VERSION}.tar.xz" \
        -o /tmp/nasm.tar.xz \
    && mkdir -p /build/nasm \
    && tar -xJf /tmp/nasm.tar.xz --strip-components=1 -C /build/nasm \
    && cd /build/nasm && CC=clang ./configure --prefix=/usr/local \
    && make -j"$(nproc)" nasm && install -m 755 nasm /usr/local/bin/nasm

ARG LIBVA_VERSION=2.14.0
RUN curl --fail --location --retry 3 --connect-timeout 15 --max-time 300 \
        "http://azure.archive.ubuntu.com/ubuntu/pool/universe/libv/libva/libva_${LIBVA_VERSION}.orig.tar.gz" \
        -o /tmp/libva.tar.gz \
    && mkdir -p /build/libva /opt/libva/include/va /opt/libva/lib/pkgconfig \
    && tar -xzf /tmp/libva.tar.gz --strip-components=1 -C /build/libva \
    && cd /build/libva \
    && sed -e 's/@VA_API_MAJOR_VERSION@/1/g' -e 's/@VA_API_MINOR_VERSION@/14/g' \
           -e 's/@VA_API_MICRO_VERSION@/0/g' -e 's/@VA_API_VERSION@/1.14.0/g' \
           va/va_version.h.in > va/va_version.h \
    && printf '#define HAVE_DLFCN_H 1\n#define HAVE_INTTYPES_H 1\n#define HAVE_MEMORY_H 1\n#define HAVE_SECURE_GETENV 1\n#define HAVE_STDINT_H 1\n#define HAVE_STDLIB_H 1\n#define HAVE_STRINGS_H 1\n#define HAVE_STRING_H 1\n#define HAVE_SYS_STAT_H 1\n#define HAVE_SYS_TYPES_H 1\n#define HAVE_UNISTD_H 1\n#define PACKAGE_VERSION "2.14.0"\n#define VA_DRIVERS_PATH "/usr/lib/i386-linux-gnu/dri"\n#define SYSCONFDIR "/etc"\n#define ENABLE_VA_MESSAGING 1\n' > config.h \
    && for c in va.c va_compat.c va_fool.c va_str.c va_trace.c; do \
         cc-i386 -O2 -fPIC -DHAVE_CONFIG_H -I. -Iva -c "va/$c" -o "${c%.c}.o"; \
       done \
    && cc-i386 -shared -Wl,-soname,libva.so.2 -Wl,--version-script,va/libva.syms \
         va.o va_compat.o va_fool.o va_str.o va_trace.o -ldl -lpthread -o /opt/libva/lib/libva.so.2.1400.0 \
    && ln -sf libva.so.2.1400.0 /opt/libva/lib/libva.so.2 \
    && ln -sf libva.so.2.1400.0 /opt/libva/lib/libva.so \
    && for c in va_drm.c va_drm_auth.c va_drm_utils.c; do \
         cc-i386 -O2 -fPIC -DHAVE_CONFIG_H -I. -Iva -Iva/drm -I/usr/include/libdrm -c "va/drm/$c" -o "${c%.c}.o"; \
       done \
    && cc-i386 -shared -Wl,-soname,libva-drm.so.2 \
         va_drm.o va_drm_auth.o va_drm_utils.o -L/opt/libva/lib -lva -ldrm -o /opt/libva/lib/libva-drm.so.2.1400.0 \
    && ln -sf libva-drm.so.2.1400.0 /opt/libva/lib/libva-drm.so.2 \
    && ln -sf libva-drm.so.2.1400.0 /opt/libva/lib/libva-drm.so \
    && cp -f va/*.h va/drm/va_drm.h /opt/libva/include/va/ \
    && sed -e 's|@prefix@|/opt/libva|g' -e 's|@exec_prefix@|${prefix}|g' -e 's|@libdir@|${exec_prefix}/lib|g' \
           -e 's|@includedir@|${prefix}/include|g' -e 's|@LIBVA_DRIVERS_PATH@|/usr/lib/i386-linux-gnu/dri|g' \
           -e 's|@LIBVA_VERSION@|2.14.0|g' -e 's|@VA_API_VERSION@|1.14.0|g' \
           pkgconfig/libva.pc.in > /opt/libva/lib/pkgconfig/libva.pc \
    && sed -e 's|@prefix@|/opt/libva|g' -e 's|@exec_prefix@|${prefix}|g' -e 's|@libdir@|${exec_prefix}/lib|g' \
           -e 's|@includedir@|${prefix}/include|g' -e 's|@VA_API_VERSION@|1.14.0|g' \
           pkgconfig/libva-drm.pc.in > /opt/libva/lib/pkgconfig/libva-drm.pc

ARG FFMPEG_REVISION=bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa
ARG FFMPEG_SOURCE_SHA256=fb1931fd4eb29297ee1c1017a24f800c4d8fbea35b4f2aaeb28308a48a9149b4
COPY . /build-input/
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
RUN PKG_CONFIG_LIBDIR=/opt/libva/lib/pkgconfig:/usr/lib/i386-linux-gnu/pkgconfig:/usr/share/pkgconfig \
    ./configure --prefix=/out --target-os=linux --arch=x86 --enable-cross-compile \
    --host-cc=clang --cc=/usr/local/bin/cc-i386 --cxx=/usr/local/bin/cc-i386 \
    --as=/usr/local/bin/cc-i386 --ld=/usr/local/bin/cc-i386 \
    --extra-cflags="-DGNUTLS_PK_ECDSA=GNUTLS_PK_EC" \
    --extra-ldflags="-Wl,-rpath-link,/opt/libva/lib" \
    --enable-shared --disable-static --enable-version3 \
    --disable-programs --disable-doc --disable-debug --disable-avdevice \
    --disable-autodetect --enable-pthreads --enable-network \
    --enable-vaapi --enable-libdrm --enable-gnutls \
    && make -j"$(nproc)" && make install \
    && cp ffbuild/config.log ffbuild/config.mak config.h /out/ \
    && cp COPYING.GPLv3 COPYING.LGPLv3 /out/ \
    && printf '%s\n' "$FFMPEG_REVISION" > /out/source-revision.txt \
    && clang --version > /out/compiler-version.txt \
    && for lib in /out/lib/*.so; do \
         readelf -d -V "$lib" > "$lib.elf.txt"; \
       done

CMD ["/bin/true"]
