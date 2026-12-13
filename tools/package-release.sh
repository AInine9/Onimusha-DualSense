#!/usr/bin/env bash
# Assemble a Linux release directory from a publish directory.
# Mirrors tools/package-release.ps1 but ships shell launchers instead of .cmd
# files and omits the bundled Windows PortAudio DLL (Linux uses the system
# libportaudio.so.2).
set -euo pipefail
PUBLISH_DIR="${1:?usage: package-release.sh <publish-dir> <output-dir>}"
OUTPUT_DIR="${2:?usage: package-release.sh <publish-dir> <output-dir>}"
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
RELEASE="$(realpath -m "$OUTPUT_DIR")"
if [ -e "$RELEASE" ]; then echo "Choose a new output directory." >&2; exit 1; fi
BIN="$RELEASE/bin"
mkdir -p "$BIN"
for name in OnimushaDualSense.dll OnimushaDualSense.deps.json OnimushaDualSense.runtimeconfig.json; do
    cp "$PUBLISH_DIR/$name" "$BIN/"
done
chmod -c 2>/dev/null || true
cp "$PROJECT/distribution/defense_haptics.json" "$BIN/"
cp "$PROJECT/reframework/autorun/onimusha_dualsense_bridge.lua" "$BIN/"
for name in LICENSE THIRD_PARTY_NOTICES.txt config.json; do
    cp "$PROJECT/distribution/$name" "$RELEASE/"
done
printf '%s\n' '#!/usr/bin/env bash' 'exec dotnet "$(dirname "$0")/bin/OnimushaDualSense.dll" setup "$@"' > "$RELEASE/Setup.sh"
printf '%s\n' '#!/usr/bin/env bash' 'exec dotnet "$(dirname "$0")/bin/OnimushaDualSense.dll" launch "$@"' > "$RELEASE/Start-Mod.sh"
printf '%s\n' '#!/usr/bin/env bash' 'exec dotnet "$(dirname "$0")/bin/OnimushaDualSense.dll" uninstall "$@"' > "$RELEASE/Uninstall.sh"
chmod +x "$RELEASE/Setup.sh" "$RELEASE/Start-Mod.sh" "$RELEASE/Uninstall.sh"
echo "$RELEASE"
