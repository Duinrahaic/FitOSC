#!/usr/bin/env bash
# Builds an AppDir with the published app and the WebKitGTK that draws its window, which SteamOS doesn't include.
# Usage: create-appdir.sh <publish folder> <AppDir>. Needs linuxdeploy and patchelf on the PATH.
set -euo pipefail

publish=$(readlink -f "$1")
appdir=$(readlink -m "$2")
here=$(dirname "$(readlink -f "$0")")
lib=usr/lib/$(uname -m)-linux-gnu

# WebKitGTK's helper processes, then what it loads at run time: sound output and SVG icons.
files=(
    $lib/webkit2gtk-4.1/{WebKitGPUProcess,WebKitNetworkProcess,WebKitWebProcess}
    $lib/webkit2gtk-4.1/injected-bundle/libwebkit2gtkinjectedbundle.so
    $lib/gstreamer-1.0/libgst{app,audioconvert,audiofx,audiomixer,audioresample,autodetect,coreelements,interleave,playback,pulseaudio,typefindfunctions,volume}.so
    $lib/gdk-pixbuf-2.0/2.10.0/loaders/libpixbufloader-svg.so
)

rm -rf "$appdir"
mkdir -p "$appdir/usr/bin"
(cd / && cp --parents "${files[@]}" "$appdir")
cp "/$lib/gstreamer1.0/gstreamer-1.0/gst-plugin-scanner" "$appdir/$lib/gstreamer-1.0/"

# Adds the libraries these need, with their licences, except for ones every desktop has, such as glibc and Mesa.
# libwayland must also match the PC's Mesa. Stripping is off because it breaks some libraries.
deploy=(--appdir "$appdir" --library "$publish/PhotinoX.Native.so" --exclude-library 'libwayland-*')
for file in "${files[@]}" "$lib/gstreamer-1.0/gst-plugin-scanner"; do
    deploy+=(--deploy-deps-only "$appdir/$file")
done
NO_STRIP=1 linuxdeploy "${deploy[@]}"

# The app goes in afterwards: linuxdeploy would edit its single-file executable, which breaks it.
rm "$appdir/usr/lib/PhotinoX.Native.so"
cp -a "$publish/." "$appdir/usr/bin/"
patchelf --set-rpath '$ORIGIN/../lib' "$appdir/usr/bin/PhotinoX.Native.so"

# WebKitGTK has its helpers' folder compiled in. "././" is as long as "/usr", and AppRun starts the app in usr.
sed -i "s|/$lib/webkit2gtk-4.1|././/${lib#usr/}/webkit2gtk-4.1|g" "$appdir"/usr/lib/libwebkit2gtk-4.1.so.0
grep -q "././/${lib#usr/}/webkit2gtk-4.1" "$appdir"/usr/lib/libwebkit2gtk-4.1.so.0

# Loader paths are relative to usr for the same reason.
"/$lib/gdk-pixbuf-2.0/gdk-pixbuf-query-loaders" "/$lib/gdk-pixbuf-2.0/2.10.0/loaders/libpixbufloader-svg.so" \
    | sed 's|"/usr/|"./|' > "$appdir/$lib/gdk-pixbuf-loaders.cache"

install -m 755 "$here/AppRun" "$appdir/AppRun"
cp "$here/FitOSC.desktop" "$appdir/"
cp "$publish/Assets/icon.png" "$appdir/FitOSC.png"
cp "$publish/Assets/icon.png" "$appdir/.DirIcon"
