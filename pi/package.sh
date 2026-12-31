#!/bin/sh
# The folder people get: the program, VERSION, README, licences, and one archive with its SHA-256.
#   pi/package.sh linux-arm64 out
# Never writes into a folder that is there already, and deletes nothing.
set -eu
cd "$(dirname "$0")/.."
rid=$1
out=$2
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Veraxfer.Pi/Veraxfer.Pi.csproj)
name=veraxfer-pi-$version-$rid
mkdir -p "$out"
mkdir "$out/$name"
dotnet publish src/Veraxfer.Pi -c Release -r "$rid" --self-contained -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none -o "$out/$name"
echo "$version" > "$out/$name/VERSION"
cp LICENSE pi/README.md "$out/$name/"
python3 pi/notices.py "$rid" > "$out/$name/THIRD-PARTY-NOTICES.txt"
chmod 755 "$out/$name/veraxfer-pi"
tar -C "$out" --sort=name --owner=0 --group=0 --numeric-owner -czf "$out/$name.tar.gz" "$name"
cd "$out"
sha256sum "$name.tar.gz" > "$name.tar.gz.sha256"
cat "$name.tar.gz.sha256"
