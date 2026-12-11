#!/bin/sh
# The Mac's installer with a window - optional beside the program itself (which "sudo ./matgate-agent setup"
# installs from a terminal): a disk image with two apps.
#
#   Matgate Agent.app            the setup window: install, change the settings, update
#   Matgate Agent entfernen.app  the window that removes the installed agent
#
# The agent in the first app is the program as it is downloaded elsewhere, unchanged; each app starts with a
# small launcher of its own (launcher.c) and is signed without an identity, as the program is.
#
#   make-app.sh <program> <version> <out.dmg>
set -eu

program="$1"
version="$2"
out="$3"
here="$(cd "$(dirname "$0")" && pwd)"
work="$(mktemp -d)"
stage="$work/Matgate Agent"
mkdir -p "$stage"

# The icon in every size macOS asks for.
iconset="$work/matgate-agent.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$here/matgate-agent.png" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  sips -z "$double" "$double" "$here/matgate-agent.png" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$work/matgate-agent.icns"

# app <name> <bundle id> <launcher> - the bundle around a launcher.
app() {
  bundle="$stage/$1.app"
  mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources"
  cp "$work/matgate-agent.icns" "$bundle/Contents/Resources/matgate-agent.icns"
  cp "$3" "$bundle/Contents/MacOS/launcher"
  chmod 755 "$bundle/Contents/MacOS/launcher"
  cat > "$bundle/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key><string>$1</string>
    <key>CFBundleDisplayName</key><string>$1</string>
    <key>CFBundleIdentifier</key><string>$2</string>
    <key>CFBundleExecutable</key><string>launcher</string>
    <key>CFBundleIconFile</key><string>matgate-agent</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>$version</string>
    <key>CFBundleVersion</key><string>$version</string>
    <key>LSMinimumSystemVersion</key><string>12.0</string>
    <key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
    <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST
}

clang -O2 -arch arm64 -arch x86_64 -mmacosx-version-min=11.0 -o "$work/setup" "$here/launcher.c"
clang -O2 -arch arm64 -arch x86_64 -mmacosx-version-min=11.0 -DUNINSTALL -o "$work/uninstall" "$here/launcher.c"

app "Matgate Agent" "com.matgate.agent.setup" "$work/setup"
cp "$program" "$stage/Matgate Agent.app/Contents/MacOS/matgate-agent"
chmod 755 "$stage/Matgate Agent.app/Contents/MacOS/matgate-agent"
app "Matgate Agent entfernen" "com.matgate.agent.uninstall" "$work/uninstall"

# The agent inside keeps its own signature: no --deep, which would sign it anew.
codesign --force --sign - "$stage/Matgate Agent.app"
codesign --force --sign - "$stage/Matgate Agent entfernen.app"
codesign --verify --strict --verbose=2 "$stage/Matgate Agent.app"
codesign --verify --strict --verbose=2 "$stage/Matgate Agent entfernen.app"
cmp "$program" "$stage/Matgate Agent.app/Contents/MacOS/matgate-agent"

rm -f "$out"
hdiutil create -volname "Matgate Agent" -srcfolder "$stage" -ov -format UDZO "$out" >/dev/null
rm -rf "$work"
ls -la "$out"
