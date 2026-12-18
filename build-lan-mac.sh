#!/bin/zsh
set -euo pipefail
cd "${0:A:h}"
app="dist/lan4/轻剪 LAN.app"
bundle_id="${LIGHTCLIP_BUNDLE_ID:-app.lightclip.lan}"
go_tool="${LIGHTCLIP_GO:-$PWD/.tools/go/bin/go}"
if [[ ! -x "$go_tool" ]]; then go_tool="$(command -v go)"; fi
build="$(mktemp -d)"
trap 'rm -rf "$build"' EXIT
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp assets/LightClip.icns "$app/Contents/Resources/LightClip.icns"
for arch in arm64 x86_64; do
  goarch="$arch"
  if [[ "$arch" == x86_64 ]]; then goarch=amd64; fi
  GOOS=darwin GOARCH="$goarch" CGO_ENABLED=0 "$go_tool" -C core build -buildvcs=false -trimpath -ldflags="-s -w" -o "$build/core-$arch" .
  xcrun swiftc -target "$arch-apple-macosx14.0" -file-prefix-map "$PWD=." -swift-version 5 -O mac/LAN/*.swift -o "$build/app-$arch" -framework AppKit -framework ServiceManagement
done
xcrun lipo -create "$build/app-arm64" "$build/app-x86_64" -output "$app/Contents/MacOS/LightClip"
xcrun lipo -create "$build/core-arm64" "$build/core-x86_64" -output "$app/Contents/MacOS/LightClipCore"
tools/lan-notices.sh "$go_tool" > "$app/Contents/Resources/ThirdPartyNotices.txt"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>LightClip</string>
<key>CFBundleName</key><string>轻剪 LAN</string>
<key>CFBundleDisplayName</key><string>轻剪 LAN</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>1.0.1</string>
<key>CFBundleVersion</key><string>101</string>
<key>CFBundleIconFile</key><string>LightClip.icns</string>
<key>LSMinimumSystemVersion</key><string>14.0</string>
<key>LSUIElement</key><true/>
<key>NSHighResolutionCapable</key><true/>
<key>NSLocalNetworkUsageDescription</key><string>用来发现同一局域网内的同组设备，并加密同步剪贴板。</string>
</dict></plist>
PLIST
plutil -insert CFBundleIdentifier -string "$bundle_id" "$app/Contents/Info.plist"
codesign --force --sign - --identifier "$bundle_id.core" "$app/Contents/MacOS/LightClipCore"
codesign --force --sign - "$app"
codesign --verify --deep --strict "$app"
"$app/Contents/MacOS/LightClip" --clipboard-self-test
ditto -c -k --norsrc --keepParent "$app" dist/lan4/LightClip-macOS-universal-1.0.1.zip
