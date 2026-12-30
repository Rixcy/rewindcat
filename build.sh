#!/usr/bin/env bash
# Run on macOS for a disk image, or Linux with NSIS 3.11 for Windows.
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

case "$*" in
  osx-arm64) project=Mac; cpu=arm64; digest=4ba56af9be9fbffa163e14aa29352ff4049246355c08e96b08585441e61ef0ef ;;
  osx-x64) project=Mac; cpu=x86_64; digest=0f8a7252f127caff4be17249a46021ac9543ffe1fdec7a73420dded4b8a14301 ;;
  win-x64) project=Windows ;;
  *) echo 'Usage: build.sh <osx-arm64|osx-x64|win-x64>' >&2; exit 2 ;;
esac

rid=$1
stage="build/$rid"
mkdir -p build/deps
rm -rf "$stage"
if [[ $project == Mac ]]; then
  app="$stage/Rewind Cat.app"
  bin="$app/Contents/MacOS"
  resources="$app/Contents/Resources"
  native="macos-${rid#osx-}"
else
  bin=$stage
  resources=$stage
  native=$rid
fi

fetch() {
  local path="build/deps/$1"
  if [[ ! -f $path ]]; then
    curl --fail --location --silent --show-error --retry 3 "$3" -o "$path.part"
    mv "$path.part" "$path"
  fi
  echo "$2  $path" | shasum -a 256 -c -
}

dotnet publish "$project" -c Release -r "$rid" --self-contained -o "$bin"
dotnet publish Cli -c Release -r "$rid" --self-contained -p:PublishSingleFile=true -o "$stage/cli"
appVersion=$(dotnet msbuild "$project" -getProperty:Version -p:Configuration=Release)
if [[ $project == Mac ]]; then
  cp "$stage/cli/reelbackctl" "$bin/"
else
  mv "$stage/cli/reelbackctl.exe" "$bin/"
  rm -rf "$stage/cli"
fi
for runtime in "$bin"/runtimes/*; do
  if [[ ${runtime##*/} != "$native" ]]; then rm -rf "$runtime"; fi
done
web="$resources/Web"
licenses="$resources/Licenses"
mkdir -p "$web" "$licenses"
cp docs/agents.md "$resources/"
npm --prefix Editor ci --no-audit --no-fund
npm --prefix Editor run build
cp Web/* build/editor/* Art/Reelback.svg Fonts/*.woff2 "$web/"
cp LICENSE "$licenses/Rewind Cat.txt"
cp Editor/LICENSE "$licenses/CleanCut.txt"
cp Editor/node_modules/@lucide/svelte/LICENSE "$licenses/Lucide.txt"
cp Editor/node_modules/svelte/LICENSE.md "$licenses/Svelte.md"
cp Editor/node_modules/esm-env/LICENSE "$licenses/esm-env.txt"
cp Editor/node_modules/devalue/LICENSE "$licenses/devalue.txt"

fetch ggml-base.en-q5_1.bin 4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f \
  https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en-q5_1.bin
fetch ggml-silero-v6.2.0.bin 2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987 \
  https://huggingface.co/ggml-org/whisper-vad/resolve/9ffd54a1e1ee413ddf265af9913beaf518d1639b/ggml-silero-v6.2.0.bin
cp build/deps/{ggml-base.en-q5_1,ggml-silero-v6.2.0}.bin "$resources/"
raw=https://raw.githubusercontent.com
fetch ggml-license.txt 94f29bbed6a22c35b992c5c6ebf0e7c92f13b836b90f36f461c9cf2f0f1d010d "$raw/ggml-org/whisper.cpp/v1.9.6/LICENSE"
fetch silero-license.txt 2e63e9a38b6e8fc0c7bc37ce174caca1862870856c6daf5697cfb785e925520b "$raw/snakers4/silero-vad/v6.2/LICENSE"
fetch openai-license.txt b5d65a59060e68c4ff940e1eddfa6f94b2d68fdf58ed7f4dd57721c997e35e9d "$raw/openai/whisper/main/LICENSE"
cp build/deps/{ggml-license,silero-license,openai-license}.txt Fonts/*.txt THIRD_PARTY.md "$licenses/"
nuget=${NUGET_PACKAGES:-$HOME/.nuget/packages}
deps="$bin/Rewind Cat.deps.json"
if [[ $project == Mac ]]; then deps="Mac/bin/Release/net10.0/$rid/Rewind Cat.deps.json"; fi
version=$(awk -F'"' '/"runtimepack.Microsoft.NETCore.App.Runtime.*": "/ {print $4;exit}' "$deps")
cp "$nuget/microsoft.netcore.app.runtime.$rid/$version/"{LICENSE,THIRD-PARTY-NOTICES}.TXT "$licenses/"
cp "$nuget/whisper.net/1.9.6/LICENSE" "$licenses/Whisper.net.txt"

if [[ $project == Windows ]]; then
  cp "$nuget/naudio/2.2.1/license.txt" "$licenses/NAudio.txt"
  cp "$nuget/microsoft.windowsdesktop.app.runtime.win-x64/$version/LICENSE" "$licenses/WindowsDesktop.txt"
  for doc in LICENSE NOTICE; do
    cp "$nuget/microsoft.web.webview2/1.0.3650.58/$doc.txt" "$licenses/WebView2-$doc.txt"
  done
  fetch ffmpeg-win.zip b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd \
    https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip
  fetch VC_redist.x64.exe cc0ff0eb1dc3f5188ae6300faef32bf5beeba4bdd6e8e445a9184072096b713b \
    https://download.visualstudio.microsoft.com/download/pr/ced55bd0-7b56-4221-832d-ba87f2f40e8c/CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B/VC_redist.x64.exe
  unzip -qj build/deps/ffmpeg-win.zip '*/ffmpeg.exe' '*/ffprobe.exe' -d "$bin"
  unzip -p build/deps/ffmpeg-win.zip '*/LICENSE' > "$licenses/FFmpeg.txt"
  cp Art/Paused.ico "$bin/"
  rm -f "$bin"/Microsoft.Web.WebView2.*.xml
  # Leave any files the user put in the install folder alone on uninstall.
  find "$bin" -depth -mindepth 1 -printf '%y %P\n' | awk '{
    path = substr($0, 3); gsub("/", "\\", path);
    print ($1 == "d" ? "RMDir" : "Delete") " \"$INSTDIR\\" path "\""
  }' > build/remove.nsh
  magick Web/skyline.webp -resize x314 -crop 164x314+122+0 +repage BMP3:build/wizard.bmp
  makensis -V2 -NOCD -Dversion="$appVersion" Windows/setup.nsi
  exit
fi

fetch "aidevs-${rid#osx-}.zip" "$digest" \
  "https://github.com/aidevs-pt/ffmpeg-builds/releases/download/v9.1-1/ffmpeg-9.1-$native.zip"
unzip -q "build/deps/aidevs-${rid#osx-}.zip" -d "$stage/ffmpeg"
cp "$stage/ffmpeg/"{ffmpeg,ffprobe} "$bin/"
cp -R "$stage/ffmpeg/"{licenses,BUILD.txt} "$licenses/"
cp Mac/Info.plist "$app/Contents/"
plutil -insert CFBundleShortVersionString -string "$appVersion" "$app/Contents/Info.plist"
plutil -insert CFBundleVersion -string "$appVersion" "$app/Contents/Info.plist"
swiftc -target "$cpu-apple-macos15.0" -O -emit-library -module-name ReelbackNative Mac/*.swift -o "$bin/libReelbackNative.dylib"

icons="$stage/Reelback.iconset"
mkdir -p "$icons"
sips -s format png Art/Reelback.svg --out "$stage/icon.png" >/dev/null
for n in 16 32 128 256 512; do
  sips -z "$n" "$n" "$stage/icon.png" --out "$icons/icon_${n}x$n.png" >/dev/null
  sips -z "$((2*n))" "$((2*n))" "$stage/icon.png" --out "$icons/icon_${n}x$n@2x.png" >/dev/null
done
iconutil -c icns "$icons" -o "$resources/Reelback.icns"
for file in "$bin"/runtimes/*/*.dylib "$bin"/*.dylib "$bin/ffmpeg" "$bin/ffprobe" "$bin/reelbackctl"; do
  codesign --force --timestamp=none --sign - "$file"
done
codesign --force --timestamp=none --sign - "$app"
codesign --verify --deep --strict "$app"

if [[ ! -x build/tools/bin/dmgbuild ]]; then
  python3 -m venv build/tools
  build/tools/bin/pip install --disable-pip-version-check 'dmgbuild==2.0.0'
fi
sips -s format png Mac/install.svg --out "$stage/install.png" >/dev/null
sips -s format png -z 680 1200 Mac/install.svg --out "$stage/install@2x.png" >/dev/null
build/tools/bin/dmgbuild -D "stage=$stage" -s Mac/disk.py "Rewind Cat" "build/RewindCat-$rid.dmg"
hdiutil verify "build/RewindCat-$rid.dmg"
