#!/bin/sh
# Installs a Unilens release through the plugin's launcher, the way users get it, and runs the installed build.
#
#   scripts/check-install.sh                          the release of plugin.json's version at its repository
#   scripts/check-install.sh file:///path/to/release  a folder with v<version>/<archive> and v<version>/SHA256SUMS
#   UNILENS_RID=osx-x64 scripts/check-install.sh      another build than this computer's (osx-x64 runs under Rosetta)
#
# The launcher runs with an empty environment and its own HOME, plugin data folder and UNILENS_HOME, so a build of your
# own (UNILENS_BIN, ~/.unilens/bin, PATH) is not found and the daemons of your own sessions are never touched. The
# checks: `launcher fetch` downloads and installs the build; `version` prints the plugin's version; on macOS the
# executable is signed and not quarantined; `mcp` answers `initialize` with that version; `call workspace_status`
# starts a daemon for a fixture project and answers through its socket. scripts/package.sh runs it on every archive
# it makes; the release workflow runs it against the published release.
set -eu

repo=$(cd "$(dirname "$0")/.." && pwd)
url=${1:-}

fail() {
    echo "check-install.sh: $*" >&2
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
    fi
}

json_string() {
    sed -n 's/^[[:space:]]*"'"$1"'"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$repo/plugin/.claude-plugin/plugin.json" |
        head -n 1
}

version=$(json_string version)
repository=$(json_string repository)
[ -n "$version" ] || fail "plugin/.claude-plugin/plugin.json has no version"
host=$(host_rid)
rid=${UNILENS_RID:-$host}
[ -n "$rid" ] || fail "no release build for $(uname -s) $(uname -m)"
rosetta=
if [ "$rid" = osx-x64 ] && [ "$host" = osx-arm64 ]; then
    rosetta=1
fi

tmp=${TMPDIR:-/tmp}
tmp=${tmp%/}
mcp_pid=

# Execs the launcher as Claude Code would start it, with nothing of this shell's environment but TMPDIR: the socket
# folder lies there, and a long one would push socket paths past their limit of 104 bytes.
exec_launcher() {
    set -- "$repo/plugin/bin/unilens" "$@"
    if [ -n "$rosetta" ]; then
        set -- /usr/bin/arch -x86_64 /bin/sh "$@"
    fi
    if [ -n "$url" ]; then
        set -- "UNILENS_RELEASE_URL=$url" "$@"
    fi
    if [ -n "${UNILENS_RID:-}" ]; then
        set -- "UNILENS_RID=$UNILENS_RID" "$@"
    fi
    exec env -i HOME="$work/home" PATH=/usr/bin:/bin:/usr/sbin:/sbin TMPDIR="$tmp" CLAUDE_PLUGIN_DATA="$work/data" \
        UNILENS_HOME="$work/state" CLAUDE_PROJECT_DIR="$work/empty" "$@"
}

launcher() {
    (exec_launcher "$@")
}

running() {
    case $(ps -p "$1" -o stat= 2> /dev/null) in
        '' | Z*) return 1 ;;
    esac
}

cleanup() {
    if [ -n "$mcp_pid" ]; then
        kill "$mcp_pid" 2> /dev/null || true
    fi
    # A download still running after a failed fetch.
    if { read -r pid _ < "$work/data/lock/owner"; } 2> /dev/null; then
        case $(ps -p "$pid" -o args= 2> /dev/null) in
            *__fetch-worker*) kill "$pid" 2> /dev/null || true ;;
        esac
    fi
    if [ -x "$build/unilens" ]; then
        launcher stop --all > /dev/null 2>&1 || true
    fi
    rm -rf "$work"
}

work=$(mktemp -d "$tmp/unilens-check.XXXXXX")
build=$work/data/builds/unilens-$version-$rid
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
mkdir "$work/home" "$work/empty"

echo "Installing Unilens $version for $rid through the launcher from ${url:-$repository/releases/download}..."
if ! launcher launcher fetch > "$work/fetch.log" 2>&1; then
    cat "$work/fetch.log" >&2
    fail "unilens launcher fetch failed"
fi
cat "$work/fetch.log"

if ! installed=$(launcher version 2> "$work/version.log"); then
    cat "$work/version.log" >&2
    fail "unilens version failed"
fi
[ "$installed" = "$version" ] || fail "unilens version printed '$installed', not $version"
[ -f "$build/.unilens-download" ] || fail "the launcher installed no release build in $build"
echo "ok: unilens version prints $version from $build"

if [ "$(uname -s)" = Darwin ]; then
    codesign --verify --strict "$build/unilens" || fail "the signature of $build/unilens is not valid"
    if xattr -p com.apple.quarantine "$build/unilens" > /dev/null 2>&1; then
        fail "$build/unilens is quarantined, so Gatekeeper would block it"
    fi
    echo "ok: the executable is signed and not quarantined"
fi

# A FIFO keeps the server's standard input open until it has answered: it stops when its input closes.
mkfifo "$work/in"
(cd "$work/empty" && exec_launcher mcp) < "$work/in" > "$work/out" 2> "$work/mcp.log" &
mcp_pid=$!
exec 3> "$work/in"
printf '%s\n' '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"check-install","version":"0"}}}' >&3
waited=0
while ! grep -q '"id":1' "$work/out" && [ "$waited" -lt 40 ] && running "$mcp_pid"; do
    sleep 1
    waited=$((waited + 1))
done
exec 3>&-
waited=0
while running "$mcp_pid" && [ "$waited" -lt 20 ]; do
    sleep 1
    waited=$((waited + 1))
done
if running "$mcp_pid"; then
    fail "unilens mcp did not stop within 20 s after its input closed"
fi
mcp_status=0
wait "$mcp_pid" || mcp_status=$?
mcp_pid=
if ! grep -q '"id":1' "$work/out"; then
    cat "$work/mcp.log" >&2
    fail "unilens mcp gave no answer to initialize within 40 s (exit code $mcp_status)"
fi
if grep -q '^unilens: ' "$work/mcp.log"; then
    cat "$work/mcp.log" >&2
    fail "the launcher served its stand-in instead of the installed build"
fi
if ! grep -q '"serverInfo"' "$work/out" || ! grep -q -F "\"version\":\"$version\"" "$work/out"; then
    cat "$work/out" >&2
    fail "unilens mcp did not answer initialize as Unilens $version"
fi
echo "ok: unilens mcp answers initialize as Unilens $version"

cp -R "$repo/tests/Unilens.Core.Tests/Fixtures/BasicProject" "$work/"
if ! status=$(launcher call workspace_status --project "$work/BasicProject" --timeout 120 2> "$work/call.log"); then
    cat "$work/call.log" >&2
    printf '%s\n' "$status" >&2
    fail "unilens call workspace_status failed"
fi
case $status in
    "Unilens $version, project "*) ;;
    *)
        printf '%s\n' "$status" >&2
        fail "workspace_status did not answer from a Unilens $version daemon"
        ;;
esac
launcher stop --all
echo "ok: a daemon answered workspace_status for a fixture project"
echo "Unilens $version for $rid installs and runs."
