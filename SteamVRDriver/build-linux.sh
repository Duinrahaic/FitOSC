#!/bin/sh
# Builds the Linux SteamVR driver into fitosc/bin, the layout SteamVR expects. Set CXX=aarch64-linux-gnu-g++ for ARM.
#
# vrserver runs in Valve's "sniper" runtime, so a driver built against a newer glibc may not load. Releases run this
# in the sniper SDK container (see .github/actions/build-linux). A local build only suits this machine.
set -eu
cd "$(dirname "$0")"

CXX=${CXX:-g++}
case $($CXX -dumpmachine) in
    aarch64*) platform=linuxarm64 ;;
    *) platform=linux64 ;;
esac

mkdir -p "fitosc/bin/$platform"
# The C++ runtime is linked in and kept private so it can't clash with the copies vrserver and other drivers use.
# nodelete keeps the code mapped for threads still inside a hook when SteamVR unloads the driver.
$CXX -std=c++17 -O2 -Wall -Wextra -fPIC -shared -pthread -fvisibility=hidden \
    -isystem third_party/openvr \
    src/driver.cpp src/input_hooks_linux.cpp \
    -static-libstdc++ -static-libgcc \
    -Wl,--version-script=src/exports.map -Wl,-z,nodelete -Wl,--no-undefined \
    -o "fitosc/bin/$platform/driver_fitosc.so"
