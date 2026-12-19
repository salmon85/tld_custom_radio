#!/usr/bin/env bash
# Builds CustomRadio and merges all managed dependencies into bin/merged/CustomRadio.dll.
# TLDRevamp.Multiplayer.dll is intentionally not merged: TLD-RevaMP supplies it at runtime.
set -euo pipefail
cd "$(dirname "$0")"

GAME_DIR="${GameDir:-${GAME_DIR:-$HOME/.local/share/Steam/steamapps/common/The Long Drive}}"
if [ ! -d "$GAME_DIR" ]; then
  echo "Game directory not found: $GAME_DIR (set GameDir=/path/to/The Long Drive)" >&2
  exit 1
fi

dotnet build -c Release -p:GameDir="$GAME_DIR"

ILREPACK_DIR="${ILREPACK_DIR:-$PWD/.ilrepack}"
ILREPACK="$ILREPACK_DIR/tools/ILRepack.exe"
if [ ! -f "$ILREPACK" ]; then
  mkdir -p "$ILREPACK_DIR"
  curl -fsSL -o "$ILREPACK_DIR/ilrepack.nupkg" \
    https://api.nuget.org/v3-flatcontainer/ilrepack/2.0.48/ilrepack.2.0.48.nupkg
  unzip -q -o "$ILREPACK_DIR/ilrepack.nupkg" -d "$ILREPACK_DIR"
fi

DEPS=()
for f in NLayer.dll NVorbis.dll SharpJaad.AAC.dll Concentus.dll YoutubeExplode.dll \
         Microsoft.Bcl.AsyncInterfaces.dll System.Buffers.dll System.IO.Pipelines.dll \
         System.Memory.dll System.Numerics.Vectors.dll System.Runtime.CompilerServices.Unsafe.dll \
         System.Text.Encodings.Web.dll System.Text.Json.dll System.Threading.Tasks.Extensions.dll \
         System.ValueTuple.dll; do
  if [ ! -f "bin/Release/$f" ]; then
    echo "Missing dependency DLL in bin/Release: $f" >&2
    exit 1
  fi
  DEPS+=("$PWD/bin/Release/$f")
done

rm -rf bin/merged
mkdir -p bin/merged
dotnet "$ILREPACK" /out:"$PWD/bin/merged/CustomRadio.dll" /internalize /parallel \
  "/lib:$GAME_DIR/TheLongDrive_Data/Managed" \
  "/lib:$GAME_DIR/BepInEx/core" \
  "/lib:$GAME_DIR/BepInEx/plugins/TLDRevamp" \
  "/lib:$PWD/bin/Release" \
  "$PWD/bin/Release/CustomRadio.dll" "${DEPS[@]}"

ls -lh bin/merged/CustomRadio.dll
sha256sum bin/merged/CustomRadio.dll
