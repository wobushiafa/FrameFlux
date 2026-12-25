"""Validate release package identities, dependencies, sources and native layouts."""
import argparse
import hashlib
import re
import struct
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

parser = argparse.ArgumentParser(description="Validate FrameFlux NuGet release packages.")
parser.add_argument("directory", type=Path, help="Directory containing .nupkg/.snupkg files.")
parser.add_argument(
    "--mode",
    choices=("managed", "native", "all"),
    default="all",
    help="Package set to validate: managed (13), native (3), or all (16).",
)
args = parser.parse_args()
directory = args.directory
mode = args.mode

managed = {
    "FrameFlux.Abstractions", "FrameFlux.Presentation", "FrameFlux.Capture",
    "FrameFlux.FFmpeg", "FrameFlux.FFmpeg.Android", "FrameFlux.WebRtc",
    "FrameFlux.Rendering.Windows", "FrameFlux.Wpf", "FrameFlux.Avalonia",
    "FrameFlux.Avalonia.Windows", "FrameFlux.Avalonia.Linux", "FrameFlux.Avalonia.Android",
    "FrameFlux.AwAUI",
}
native_rids = {
    "FrameFlux.FFmpeg.NativeAssets.Windows": ["win-x64", "win-x86", "win-arm64"],
    "FrameFlux.FFmpeg.NativeAssets.Linux": ["linux-x64", "linux-arm64", "linux-x86", "linux-arm"],
    "FrameFlux.FFmpeg.NativeAssets.Android": ["android-arm64", "android-x64", "android-arm", "android-x86"],
}
win_machines = {
    "win-x64": 0x8664,
    "win-x86": 0x014C,
    "win-arm64": 0xAA64,
}
elf_specs = {
    "linux-x64": (2, 62),
    "linux-arm64": (2, 183),
    "linux-x86": (1, 3),
    "linux-arm": (1, 40),
    "android-arm64": (2, 183),
    "android-x64": (2, 62),
    "android-arm": (1, 40),
    "android-x86": (1, 3),
}
source_hashes = {
    "source/ffmpeg-9.0.1.tar.gz": "fb1931fd4eb29297ee1c1017a24f800c4d8fbea35b4f2aaeb28308a48a9149b4",
    "source/ffmpeg-kit-next-9.0.0.tar.gz": "4eb50b840334b22e72b3d02fa72c9b39cf014372bae163896e8bdab9cc0e4b7d",
    "source/cpu-features-0.11.0.tar.gz": "ab2463f2d38fcaff1ce806be8e4c91333449931f5e02009d543b2569a3fa471a",
    "source/openssl-3.5.7.tar.gz": "d71a811bfbd9153d7b30cbe476263302ee4b04a9a47ffea6e6a782326805c93f",
}
components = {"avcodec": 63, "avfilter": 12, "avformat": 63, "avutil": 61, "swresample": 7, "swscale": 10}

expected_identities = (
    managed
    if mode == "managed"
    else set(native_rids.keys())
    if mode == "native"
    else managed | native_rids.keys()
)
expected_snupkg_count = len(managed) if mode in ("managed", "all") else 0

identities = set()
versions = set()
for path in sorted(directory.glob("*.nupkg")):
    with zipfile.ZipFile(path) as package:
        names = package.namelist()
        root = ET.fromstring(package.read(next(name for name in names if name.endswith(".nuspec"))))
        # NuGet has emitted multiple namespace versions; local element names suffice.
        for node in root.iter():
            node.tag = node.tag.split("}")[-1]
        metadata = root.find("metadata")
        identity = metadata.findtext("id")
        version = metadata.findtext("version")
        assert identity not in identities, f"Duplicate package: {identity}"
        assert identity in expected_identities, f"Unexpected package for mode '{mode}': {identity}"
        identities.add(identity)
        versions.add(version)
        assert metadata.findtext("readme") in names, f"Missing README: {identity}"
        assert metadata.find("repository").get("url") == "https://github.com/wobushiafa/FrameFlux"
        for dependency in metadata.iter("dependency"):
            if dependency.get("id").startswith("FrameFlux."):
                assert dependency.get("version") == f"[{version}]", f"Unpinned dependency: {identity}"
        binaries = [name for name in names if name.startswith("runtimes/")]
        license_node = metadata.find("license")
        if identity in managed:
            assert not binaries, f"Native binary leaked into managed package: {identity}"
            assert license_node.get("type") == "expression" and license_node.text == "MIT"
        else:
            assert identity in native_rids, f"Unexpected package: {identity}"
            assert license_node.get("type") == "file" and license_node.text in names
            assert "FFMPEG-GPL-3.0.txt" in names and "FFMPEG-SOURCE.txt" in names
            if identity.endswith("Android"):
                assert "OPENSSL-LICENSE.txt" in names, f"Missing OpenSSL license: {identity}"
                assert "CPU-FEATURES-LICENSE.txt" in names, f"Missing cpu_features license: {identity}"
            for source, expected_hash in source_hashes.items():
                if "ffmpeg-9.0.1" not in source and not identity.endswith("Android"):
                    continue
                assert hashlib.sha256(package.read(source)).hexdigest() == expected_hash
            expected = set()
            for rid in native_rids[identity]:
                for component, major in components.items():
                    if rid.startswith("win"):
                        filename = f"{component}-{major}.dll"
                    elif rid == "android-arm":
                        filename = f"lib{component}_neon.so"
                    elif rid.startswith("android"):
                        filename = f"lib{component}.so"
                    else:
                        filename = f"lib{component}.so.{major}"
                    name = f"runtimes/{rid}/native/{filename}"
                    expected.add(name)
                    data = package.read(name)
                    assert len(data) > 1024, f"Missing binary/LFS pointer: {name}"
                    if rid.startswith("win"):
                        pe_offset = struct.unpack_from("<I", data, 60)[0]
                        assert data[pe_offset:pe_offset + 4] == b"PE\0\0"
                        assert struct.unpack_from("<H", data, pe_offset + 4)[0] == win_machines[rid], (
                            f"Wrong PE machine for {name}"
                        )
                        if component == "avformat":
                            assert b"--enable-schannel" in data, f"Missing Schannel TLS support: {name}"
                    else:
                        expected_class, expected_machine = elf_specs[rid]
                        assert data[:4] == b"\x7fELF" and data[4] == expected_class and data[5] == 1, (
                            f"Unexpected ELF class/endianness: {name}"
                        )
                        assert struct.unpack_from("<H", data, 18)[0] == expected_machine, (
                            f"Unexpected ELF machine for {name}"
                        )
                        if rid.startswith("linux"):
                            versions_required = [(int(a), int(b)) for a, b in re.findall(rb"GLIBC_(\d+)\.(\d+)", data)]
                            max_glibc = (2, 17) if rid == "linux-x64" else (2, 35)
                            assert not versions_required or max(versions_required) <= max_glibc, (
                                f"glibc too new (expected <= {max_glibc[0]}.{max_glibc[1]}, got {max(versions_required)}): {name}"
                            )
                            if component == "avformat" and rid in ("linux-x64", "linux-x86"):
                                assert b"--enable-gnutls" in data and b"gnutls_init" in data, (
                                    f"Missing GnuTLS support: {name}"
                                )
                        else:
                            if component == "avformat":
                                assert b"--enable-openssl" in data and b"OpenSSL 3." in data, (
                                    f"Missing Android OpenSSL TLS/HTTPS support: {name}"
                                )
                                assert b"--enable-zlib" in data, f"Missing Android zlib support: {name}"
                            if expected_class == 2:
                                offset = struct.unpack_from("<Q", data, 32)[0]
                                size, count = struct.unpack_from("<HH", data, 54)
                                alignments = [struct.unpack_from("<Q", data, offset + index * size + 48)[0]
                                              for index in range(count)
                                              if struct.unpack_from("<I", data, offset + index * size)[0] == 1]
                                assert alignments and min(alignments) >= 16384, f"Android 64-bit LOAD alignment: {name}"
                            else:
                                offset = struct.unpack_from("<I", data, 28)[0]
                                size, count = struct.unpack_from("<HH", data, 42)
                                alignments = [struct.unpack_from("<I", data, offset + index * size + 28)[0]
                                              for index in range(count)
                                              if struct.unpack_from("<I", data, offset + index * size)[0] == 1]
                                assert alignments and min(alignments) >= 4096, f"Android 32-bit LOAD alignment: {name}"
            assert set(binaries) == expected, f"Wrong native file set: {identity}"
            assert any(name.startswith("source-build/") for name in names), f"Missing build records: {identity}"
        print(f"Verified {identity} {version}")

assert identities == expected_identities, f"Missing packages: {expected_identities - identities}"
assert len(versions) == 1, f"Mixed release versions: {versions}"
snupkgs = list(directory.glob("*.snupkg"))
assert len(snupkgs) == expected_snupkg_count, f"Expected {expected_snupkg_count} symbol packages, found {len(snupkgs)}"
print(f"Verified {len(expected_identities)} NuGet package(s) and {len(snupkgs)} symbol package(s) [mode={mode}].")
