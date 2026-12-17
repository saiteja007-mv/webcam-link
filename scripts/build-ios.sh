#!/usr/bin/env bash
# Test the Swift core and build the iPhone Cam app inside WSL. No signing, no install.
# Usage (from Windows):  wsl -e bash /mnt/d/Projects/iphone-cam/scripts/build-ios.sh [test]
#   test = run the core tests only (no app build).
# Mirrors ios/ and protocol/ to WSL ext4 (~/work/iphone-cam): building on /mnt/d is slow and unreliable.
# Never edit ~/work/iphone-cam; it is overwritten on every run.
export PATH="$HOME/swift/usr/bin:$HOME/.local/bin:$PATH"
umask 077
set -euo pipefail
command -v swift >/dev/null || { echo "swift missing (see iphone-app-builder skill, setup.md)"; exit 1; }
grep -q -- -all_load ~/.swiftpm/swift-sdks/darwin.artifactbundle/toolset-swb.json \
  || { echo "BROKEN TOOLSET: -all_load missing"; exit 1; }

SRC=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
DEST=~/work/iphone-cam
mkdir -p "$DEST/ios" "$DEST/protocol"
# Build dirs are excluded so they survive for incremental builds.
rsync -a --delete --exclude .build --exclude .swiftpm --exclude xtool --exclude build.log \
  --exclude Packages/IPhoneCamCore/.build "$SRC/ios/" "$DEST/ios/"
rsync -a --delete "$SRC/protocol/" "$DEST/protocol/"
# Strip CRLF that a Windows editor may have written.
find "$DEST" \( -name .build -o -name xtool \) -prune -o -type f \
  \( -name '*.swift' -o -name '*.plist' -o -name '*.yml' -o -name '*.json' -o -name '*.sh' -o -name '*.py' \) \
  -exec sed -i 's/\r$//' {} +

echo "== core tests (Linux) =="
cd "$DEST/ios/Packages/IPhoneCamCore"
set +e; swift test > test.log 2>&1; trc=$?; set -e
grep -E 'error:|warning:|✘|Test run with|Executed [0-9]+ tests' test.log | grep -v '/.build/checkouts/' | tail -30 || true
[ $trc -eq 0 ] && echo "CORE TESTS PASS" || { echo "CORE TESTS FAIL (exit $trc). Log: $PWD/test.log"; exit $trc; }
[ "${1:-}" = test ] && exit 0

echo "== app build (iOS) =="
cd "$DEST/ios"
ulimit -n 65536
# CONFIGURATION=release for the App Store build (scripts/appstore.py sets it); debug otherwise.
set +e; xtool dev build -c "${CONFIGURATION:-debug}" > build.log 2>&1; rc=$?; set -e
# Our own diagnostics only; dependency checkouts are not ours.
grep -E 'error:|warning:' build.log | grep -v '/.build/checkouts/' | sort -u | head -60 || true
echo "errors: $(grep -E 'error:' build.log | grep -vc '/.build/checkouts/' || true)  warnings: $(grep -E 'warning:' build.log | grep -vc '/.build/checkouts/' || true)"
[ $rc -eq 0 ] || { echo "BUILD FAILED (exit $rc). Log: $DEST/ios/build.log"; exit $rc; }
echo "BUILD OK: $DEST/ios/xtool/IPhoneCam.app"
