#!/bin/sh
# Builds the release archive of Unilens for one runtime identifier and checks it the way users get it.
#
#   scripts/package.sh              the platform of this computer
#   scripts/package.sh osx-x64      another one: osx-arm64, osx-x64, linux-x64 or linux-arm64
#
# It publishes src/Unilens self-contained in Release, as scripts/install.sh does, and writes
# dist/unilens-<version>-<rid>.tar.gz: one folder unilens-<version>-<rid>/ with LICENSE and THIRD-PARTY-NOTICES.md, modes
# 755 and 644 only, in ustar format without extended attributes or AppleDouble files. When this computer can run the
# build (its own platform, or osx-x64 on an Apple silicon Mac with Rosetta), scripts/check-install.sh then installs the
# archive through the plugin's launcher from a local file:// release and runs it. Building needs the .NET SDK that
# global.json names.
set -eu

repo=$(cd "$(dirname "$0")/.." && pwd)

fail() {
    echo "package.sh: $*" >&2
    exit 1
}

# The launcher's rule. A shell under Rosetta reports x86_64, so a Mac that has arm64 counts as arm64.
host_rid() {
    case $(uname -s) in
        Darwin) os=osx ;;
        Linux) os=linux ;;
        *) os= ;;
    esac
    case $(uname -m) in
        arm64 | aarch64) cpu=arm64 ;;
        x86_64 | amd64) cpu=x64 ;;
        *) cpu= ;;
    esac
    if [ "$os" = osx ] && [ "$cpu" = x64 ] && [ "$(/usr/sbin/sysctl -n hw.optional.arm64 2> /dev/null)" = 1 ]; then
        cpu=arm64
    fi
    if [ -n "$os" ] && [ -n "$cpu" ]; then
        echo "$os-$cpu"
    else
        echo "$(uname -s) $(uname -m)"
    fi
}

sha256() {
    if command -v sha256sum > /dev/null 2>&1; then
        sha256sum "$@"
    else
        shasum -a 256 "$@"
    fi
}

host=$(host_rid)
rid=${1:-$host}
case $rid in
    '' | *[!A-Za-z0-9.-]*) fail "no runtime identifier for $host; pass one, for example osx-arm64" ;;
esac

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/Directory.Build.props" | head -n 1)
plugin_version=$(sed -n 's/^[[:space:]]*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$repo/plugin/.claude-plugin/plugin.json" | head -n 1)
[ -n "$version" ] || fail "Directory.Build.props has no <Version>"
[ "$version" = "$plugin_version" ] ||
    fail "<Version> in Directory.Build.props is $version, but version in plugin/.claude-plugin/plugin.json is $plugin_version"

command -v dotnet > /dev/null || fail "the .NET SDK is needed to build Unilens (dotnet was not found on PATH)"

tmp=${TMPDIR:-/tmp}
work=$(mktemp -d "${tmp%/}/unilens-package.XXXXXX")
trap 'rm -rf "$work"' EXIT
trap 'exit 1' HUP INT TERM
name=unilens-$version-$rid
folder=$work/$name

echo "Publishing Unilens $version for $rid with .NET SDK $(dotnet --version)..."
# ContinuousIntegrationBuild maps the source paths in the binaries and PDBs to /_/ through Source Link's source root.
# Without a commit Source Link finds none, so the paths of this computer are mapped by hand.
set -- -p:ContinuousIntegrationBuild=true
if ! git -C "$repo" rev-parse --verify --quiet HEAD > /dev/null 2>&1; then
    set -- "$@" "-p:PathMap=$repo/=/_/"
fi
dotnet publish "$repo/src/Unilens/Unilens.csproj" \
    --configuration Release \
    --runtime "$rid" \
    --self-contained true \
    --output "$folder" \
    --nologo \
    --verbosity quiet \
    "$@"

runtime=$(tr -d ' \t\r\n' < "$folder/unilens.runtimeconfig.json" |
    sed -n 's/.*"includedFrameworks":\[\([^]]*\)\].*/\1/p' |
    sed 's/{"name":"\([^"]*\)","version":"\([^"]*\)"}/\1 \2/g')
echo "Bundled runtime: ${runtime:-unknown}"

[ -x "$folder/unilens" ] || fail "the publish produced no unilens executable"
set -- "$folder"/analyzers/*.dll
[ -f "$1" ] || fail "the bundled analyzers folder is missing from the publish"
for file in "$folder/unilens.dll" "$folder/Unilens.Core.dll"; do
    if grep -q -F "$repo/" "$file"; then
        echo "package.sh: warning: $file names $repo; the source paths were not mapped" >&2
    fi
done

cp "$repo/LICENSE" "$repo/THIRD-PARTY-NOTICES.md" "$folder/"

# The publish leaves most DLLs at 744 and some native files without the executable bit.
find "$folder" -type d -exec chmod 755 {} +
find "$folder" -type f -exec chmod 644 {} +
find "$folder" -type f \( -name unilens -o -name createdump -o -name '*.dylib' -o -name '*.so' \) -exec chmod 755 {} +

if tar --version 2> /dev/null | grep -q bsdtar; then
    COPYFILE_DISABLE=1 tar --format ustar --no-mac-metadata --no-xattrs --no-acls --no-fflags \
        --uid 0 --gid 0 --uname '' --gname '' -cf "$work/$name.tar" -C "$work" "$name"
else
    tar --format=ustar --owner=0 --group=0 --numeric-owner --sort=name -cf "$work/$name.tar" -C "$work" "$name"
fi
gzip -n -9 < "$work/$name.tar" > "$work/$name.tar.gz"
mkdir -p "$repo/dist"
archive=$repo/dist/$name.tar.gz
mv "$work/$name.tar.gz" "$archive"

(cd "$repo" && sha256 "dist/$name.tar.gz")
archive_kb=$(( ($(wc -c < "$archive") + 1023) / 1024 ))
folder_kb=$(du -sk "$folder" | cut -f 1)
files=$(find "$folder" -type f | wc -l | tr -d ' ')
echo "Archive $((archive_kb / 1024)) MB; unpacked $((folder_kb / 1024)) MB in $files files."

if [ "$rid" != "$host" ] &&
    ! { [ "$rid" = osx-x64 ] && [ "$host" = osx-arm64 ] && /usr/bin/arch -x86_64 /usr/bin/true 2> /dev/null; }; then
    echo "Not checked: this machine runs $host"
    exit 0
fi

mkdir -p "$work/release/v$version"
cp "$archive" "$work/release/v$version/"
(cd "$work/release/v$version" && sha256 "$name.tar.gz" > SHA256SUMS)
UNILENS_RID=$rid "$repo/scripts/check-install.sh" "file://$work/release"
if [ "$rid" = "$host" ]; then
    (cd "$repo" && dotnet run --file scripts/test-codex.cs -- "$rid")
fi
