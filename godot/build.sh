#!/bin/sh
# Builds the mod zip the TLD mod loader reads from user://mods.
# Zip layout: mods-unpacked/salmon85-CustomRadio/...
set -e
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:-$here/dist/salmon85-CustomRadio.zip}"
mkdir -p "$(dirname "$out")"
rm -f "$out"
cd "$here"
python3 - "$out" <<'EOF'
import os, sys, zipfile
out = sys.argv[1]
root = "mods-unpacked/salmon85-CustomRadio"
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for dirpath, dirs, files in os.walk(root):
        dirs.sort()
        for f in sorted(files):
            if f.endswith((".uid", ".import")):
                continue
            full = os.path.join(dirpath, f)
            z.write(full, full.replace(os.sep, "/"))
print("built", out)
EOF
