#!/bin/sh
# Builds dist/RKFlasher.app: a self-contained macOS app (its own .NET
# runtime, the CAN adapter library, the definition files, the icon).
# Nothing needs installing on the Mac it is copied to.
#
#   scripts/make-app.sh [osx-arm64|osx-x64]
set -e
cd "$(dirname "$0")/.."
RID="${1:-osx-arm64}"
OUT="dist/RKFlasher.app"
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/RkFlasher/RkFlasher.csproj)

rm -rf "$OUT" dist/publish
dotnet publish src/RkFlasher -c Release -r "$RID" --self-contained true \
    -p:PublishSingleFile=false -o dist/publish

mkdir -p "$OUT/Contents/MacOS" "$OUT/Contents/Resources"
cp -R dist/publish/. "$OUT/Contents/MacOS/"
cp assets/rkflasher.icns "$OUT/Contents/Resources/"
cat > "$OUT/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>RKFlasher</string>
  <key>CFBundleDisplayName</key><string>RKFlasher</string>
  <key>CFBundleIdentifier</key><string>app.rkflasher</string>
  <key>CFBundleExecutable</key><string>RkFlasher</string>
  <key>CFBundleIconFile</key><string>rkflasher.icns</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>11.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST
rm -rf dist/publish
# an ad-hoc signature, so macOS runs it on this Mac without complaint
codesign --force --deep --sign - "$OUT" >/dev/null 2>&1 || echo "note: codesign failed; the app may need right-click > Open"
echo "$OUT ($RID, $VERSION)"
