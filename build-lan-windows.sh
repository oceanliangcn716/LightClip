#!/bin/zsh
set -euo pipefail
cd "${0:A:h}"
go_tool="${LIGHTCLIP_GO:-$PWD/.tools/go/bin/go}"
dotnet_tool="${LIGHTCLIP_DOTNET:-$PWD/.tools/dotnet/dotnet}"
if [[ ! -x "$go_tool" ]]; then go_tool="$(command -v go)"; fi
if [[ ! -x "$dotnet_tool" ]]; then dotnet_tool="$(command -v dotnet)"; fi
project="windows/v2/LightClip.v2.csproj"
output="$PWD/dist/lan4"
version="1.0.1"
nsis_root="$PWD/.tools/nsis/makensis/3.13"
if [[ -x "$nsis_root/bin/makensis" ]]; then
  nsis_tool="$nsis_root/bin/makensis"
  export NSISDIR="$nsis_root/share/nsis"
else
  nsis_tool="$(command -v makensis)"
fi
staging="$(mktemp -d)"
trap 'rm -rf "$staging"' EXIT
mkdir -p "$output"
tools/lan-notices.sh "$go_tool" > "$staging/GoThirdPartyNotices.txt"
restore_options=()
if [[ -n "${LIGHTCLIP_NUGET_SOURCE:-}" ]]; then
  restore_options=(--source "$LIGHTCLIP_NUGET_SOURCE" -p:NuGetAudit=false)
fi
packages="$("$dotnet_tool" nuget locals global-packages --list --force-english-output | sed 's/^global-packages: //')"

for rid in win-x64 win-arm64; do
  arch="${rid#win-}"
  goarch="$arch"
  platform="ARM64"
  if [[ "$arch" == x64 ]]; then
    goarch="amd64"
    platform="x64"
  fi
  name="LightClip-Windows-$arch-$version"
  folder="$staging/$name"
  "$dotnet_tool" publish "$project" --configuration Release --runtime "$rid" --self-contained true \
    -p:Platform="$platform" -p:Version="$version" -p:ContinuousIntegrationBuild=true -p:DebugType=None -p:DebugSymbols=false \
    "-p:PathMap=$PWD=." "${restore_options[@]}" --output "$folder"
  GOOS=windows GOARCH="$goarch" CGO_ENABLED=0 "$go_tool" -C core build -buildvcs=false -trimpath \
    -ldflags="-s -w -H=windowsgui" -o "$folder/LightClipCore.exe" .
  cp LAN.md "$folder/README.md"
  cp "$staging/GoThirdPartyNotices.txt" "$folder/"
  runtime_version="$(plutil -extract runtimeOptions.includedFrameworks.0.version raw "$folder/LightClip.runtimeconfig.json")"
  dotnet_runtime="$packages/microsoft.netcore.app.runtime.$rid/$runtime_version"
  desktop_runtime="$packages/microsoft.windowsdesktop.app.runtime.$rid/$runtime_version"
  cp "$dotnet_runtime/LICENSE.TXT" "$folder/DotNetLicense.txt"
  cp "$dotnet_runtime/THIRD-PARTY-NOTICES.TXT" "$folder/DotNetThirdPartyNotices.txt"
  cp "$desktop_runtime/LICENSE" "$folder/WindowsDesktopLicense.txt"
  # The uninstaller deletes only files in this build. User data lives outside the install tree.
  python3 - "$folder" > "$staging/remove-files.nsh" <<'PY'
from pathlib import Path
import sys

root = Path(sys.argv[1])
for item in sorted(root.rglob("*"), reverse=True):
    name = str(item.relative_to(root)).replace("/", "\\").replace("$", "$$")
    command = "RMDir" if item.is_dir() else "Delete"
    print(f'{command} "$2\\{name}"')
print('RMDir "$2"')
PY
  "$nsis_tool" -V2 -INPUTCHARSET UTF8 "-DARCH=$arch" "-DVERSION=$version" \
    "-DPAYLOAD=$folder" "-DCLEANUP=$staging/remove-files.nsh" \
    "-DOUTPUT=$staging/$name-Setup.exe" windows/install-lan.nsi
  mv "$staging/$name-Setup.exe" "$output/$name-Setup.exe"
  ditto -c -k --norsrc --keepParent "$folder" "$staging/$name.zip"
  mv "$staging/$name.zip" "$output/$name.zip"
done
