#!/bin/sh
# Tests the plugin launcher, plugin/bin/unilens, against fake release builds served from 127.0.0.1: the MCP path and its
# time budget, the hook, failed downloads and the cooldown, release URLs, the stand-in server, concurrent starts, the
# lock and its takeover, a detached worker, upgrades, fallback and cleanup, the lookup order, the data folder,
# platforms, and `unilens launcher`.
#
#   scripts/test-launcher.sh [SHELL]      the shell that runs the launcher: SHELL, else $SHELL_UNDER_TEST, else /bin/sh
#
# Every launcher run gets `env -i` with a scratch HOME, data folder, UNILENS_HOME and TMPDIR, so the real HOME, its
# ~/.unilens and the Claude Code configuration are never read. It needs python3 (http.server and JSON checks), curl,
# tar and gzip, and no .NET and no network beyond 127.0.0.1. The download worker the launcher starts in the background
# always runs under /bin/sh; one case runs it under SHELL. It prints one PASS or FAIL line per case and exits with 1
# when a case failed.

# Helpers such as no_gets run through check, which shellcheck does not follow.
# shellcheck disable=SC2317
set -eu

repo=$(cd "$(dirname "$0")/.." && pwd -P)
shell=${1:-${SHELL_UNDER_TEST:-/bin/sh}}
launcher=$repo/plugin/bin/unilens
std_path=/usr/bin:/bin:/usr/sbin:/sbin

if ! python=$(command -v python3); then
    echo 'test-launcher.sh: python3 is needed' >&2
    exit 1
fi
if ! [ -x "$shell" ]; then
    echo "test-launcher.sh: $shell is not an executable shell" >&2
    exit 1
fi

T=$(mktemp -d "${TMPDIR:-/tmp}/unilens-test.XXXXXX")
T=$(cd "$T" && pwd -P)
background=

cleanup() {
    # The server, fake builds, download workers and curl all have the scratch folder in their arguments.
    pids=$(ps -A -ww -o pid= -o args= 2> /dev/null | awk -v t="$T" 'index($0, t) && !/awk -v t=/ { print $1 }')
    for pid in $pids $background; do
        kill "$pid" 2> /dev/null || true
    done
    rm -rf "$T"
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM

now() {
    date +%s
}

# The release platform of this computer, by the launcher's rules.
host_rid() {
    case $(uname -s) in
        Darwin) host_os=osx ;;
        Linux)
            host_os=linux
            if ! getconf GNU_LIBC_VERSION > /dev/null 2>&1; then
                case $(ldd --version 2>&1) in
                    *musl*) host_os=linux-musl ;;
                esac
                for loader in /lib/ld-musl-*; do
                    if [ -e "$loader" ]; then
                        host_os=linux-musl
                    fi
                done
            fi
            ;;
        *)
            echo "test-launcher.sh: no release platform for $(uname -s)" >&2
            exit 1
            ;;
    esac
    case $(uname -m) in
        arm64 | aarch64) host_arch=arm64 ;;
        x86_64 | amd64) host_arch=x64 ;;
        *)
            echo "test-launcher.sh: no release platform for $(uname -m)" >&2
            exit 1
            ;;
    esac
    if [ "$host_os" = osx ] && [ "$host_arch" = x64 ] && [ "$(/usr/sbin/sysctl -n hw.optional.arm64 2> /dev/null)" = 1 ]; then
        host_arch=arm64
    fi
    echo "$host_os-$host_arch"
}

rid=$(host_rid)
case $rid in
    osx-arm64) label='macOS on Apple silicon' ;;
    osx-x64) label='macOS on Intel' ;;
    linux-x64) label='Linux on x64' ;;
    linux-arm64) label='Linux on Arm64' ;;
    *) label=$rid ;;
esac
if [ "$(/usr/sbin/sysctl -n hw.optional.arm64 2> /dev/null)" = 1 ]; then
    rosetta_rid=osx-arm64
else
    rosetta_rid=osx-x64
fi
case $rid in
    linux-musl-*) linux_x64_rid=linux-musl-x64 linux_arm64_rid=linux-musl-arm64 ;;
    *) linux_x64_rid=linux-x64 linux_arm64_rid=linux-arm64 ;;
esac

mkdir -p "$T/py" "$T/www" "$T/plugins" "$T/shim"

cat > "$T/py/archive.py" << 'EOF'
# archive.py OUT VERSION RID KIND [FILLER_BYTES]: a fake release archive unilens-VERSION-RID.tar.gz.
import io, os, sys, tarfile

out, version, rid, kind = sys.argv[1:5]
filler = int(sys.argv[5]) if len(sys.argv) > 5 else 0
top = "unilens-%s-%s" % (version, rid)
answers = {"good": 'echo "$v"', "crash": "exit 3", "wrongversion": "echo 9.9.9"}
stub = """#!/bin/sh
# A fake Unilens build for scripts/test-launcher.sh.
v=%s
case ${1:-} in
    version)
        %s
        ;;
    mcp)
        while IFS= read -r line || [ -n "$line" ]; do
            case $line in
                *'"initialize"'*)
                    printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"fake-unilens","version":"%%s"}}}\\n' "$v"
                    ;;
            esac
        done
        exit 0
        ;;
    sleep)
        # Stops its sleep when stopped, so that no process outlives the test.
        sleep "$2" &
        trap 'kill $! 2> /dev/null; exit 0' TERM
        wait
        exit 0
        ;;
    hook)
        exit 0
        ;;
    *)
        echo "fake-unilens $v $*"
        ;;
esac
""" % (version, answers.get(kind, 'echo "$v"'))

with tarfile.open(out, "w:gz", format=tarfile.USTAR_FORMAT) as archive:
    def add(name, data=None, mode=0o644, link=None):
        info = tarfile.TarInfo(name)
        info.mtime = 1700000000
        if link is not None:
            info.type, info.linkname, info.mode = tarfile.SYMTYPE, link, 0o777
            archive.addfile(info)
        elif data is None:
            info.type, info.mode = tarfile.DIRTYPE, 0o755
            archive.addfile(info)
        else:
            info.size, info.mode = len(data), mode
            archive.addfile(info, io.BytesIO(data))

    add(top)
    if kind != "noexe":
        add(top + "/unilens", stub.encode(), 0o755)
    add(top + "/analyzers")
    if filler:
        add(top + "/filler.bin", os.urandom(filler))
    if kind == "dotdot":
        add(top + "/../../../evil-dotdot", b"x")
    elif kind == "absolute":
        add(os.environ["EVIL_ABSOLUTE"], b"x")
    elif kind == "second":
        add("other")
        add("other/file", b"x")
    elif kind == "symlink":
        add(top + "/outside", link="../../../../")
EOF

cat > "$T/py/sums.py" << 'EOF'
# sums.py FOLDER [plain|star|broken|other]: writes FOLDER/SHA256SUMS for the archives in it.
import hashlib, os, sys

folder, form = sys.argv[1], sys.argv[2] if len(sys.argv) > 2 else "plain"
lines = []
for name in sorted(os.listdir(folder)):
    if name.endswith(".tar.gz"):
        digest = hashlib.sha256(open(os.path.join(folder, name), "rb").read()).hexdigest()
        if form == "star":
            lines.append("%s *%s" % (digest.upper(), name))
        elif form == "broken":
            lines.append("%s%s  %s" % (digest[:-1], "0" if digest[-1] != "0" else "1", name))
        elif form == "other":
            lines.append("%s  %s" % (digest, name.replace(".tar.gz", "-other.tar.gz")))
        else:
            lines.append("%s  %s" % (digest, name))
open(os.path.join(folder, "SHA256SUMS"), "w").write("\n".join(lines) + "\n")
EOF

cat > "$T/py/mcp.py" << 'EOF'
# mcp.py FILE: one summary line per JSON-RPC message in FILE, or "invalid" for a line that is not one.
import json, sys

def flat(text):
    return text.replace("\n", "\\n")

for raw in open(sys.argv[1], "rb").read().decode("utf-8").splitlines():
    try:
        message = json.loads(raw)
        assert message["jsonrpc"] == "2.0" and "id" in message
        result = message.get("result")
        if isinstance(result, dict) and "serverInfo" in result:
            print("server %s %s" % (result["serverInfo"]["name"], result["serverInfo"]["version"]))
            print("instructions " + flat(result.get("instructions", "")))
        elif isinstance(result, dict) and "tools" in result:
            tools = result["tools"]
            print("tools " + ",".join(t["name"] + ("(read-only)" if t.get("annotations", {}).get("readOnlyHint") else "") for t in tools))
        elif isinstance(result, dict) and "content" in result:
            print("text %s %s" % (json.dumps(message["id"]), flat(result["content"][0]["text"])))
        elif result is not None:
            print("result %s %s" % (json.dumps(message["id"]), json.dumps(result)))
        else:
            print("error %s %s %s" % (json.dumps(message["id"]), message["error"]["code"], message["error"]["message"]))
    except Exception:
        print("invalid " + raw)
EOF

cat > "$T/py/server.py" << 'EOF'
# server.py PORT FOLDER: serves FOLDER on 127.0.0.1:PORT as python3 -m http.server does, and answers
# /redirect-http/PATH with a redirect to plain http://127.0.0.1:PORT/PATH.
import functools, http.server, sys

port, folder = int(sys.argv[1]), sys.argv[2]

class Handler(http.server.SimpleHTTPRequestHandler):
    def do_GET(self):
        if self.path.startswith("/redirect-http/"):
            self.send_response(302)
            self.send_header("Location", "http://127.0.0.1:%d/%s" % (port, self.path[len("/redirect-http/"):]))
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        super().do_GET()

http.server.ThreadingHTTPServer(("127.0.0.1", port), functools.partial(Handler, directory=folder)).serve_forever()
EOF

cat > "$T/py/group.py" << 'EOF'
# group.py COMMAND...: runs COMMAND as the leader of a process group and stops it after 3 seconds the way Claude
# Code's Bash tool stops a command: SIGTERM, then SIGKILL, to the process group and to every process below COMMAND.
import os, signal, subprocess, sys, time

child = subprocess.Popen(sys.argv[1:], preexec_fn=os.setpgrp)
time.sleep(3)
parents = {}
for row in subprocess.run(["ps", "-A", "-o", "pid=", "-o", "ppid="], capture_output=True, text=True).stdout.split("\n"):
    if row.split():
        pid, ppid = map(int, row.split())
        parents.setdefault(ppid, []).append(pid)
below, queue = [], [child.pid]
while queue:
    for pid in parents.get(queue.pop(), []):
        below.append(pid)
        queue.append(pid)
for sig in (signal.SIGTERM, signal.SIGKILL):
    for kill in [lambda: os.killpg(child.pid, sig)] + [lambda pid=pid: os.kill(pid, sig) for pid in below]:
        try:
            kill()
        except OSError:
            pass
    time.sleep(1)
child.wait()
EOF

archive() {
    # archive SUBFOLDER VERSION KIND [FILLER_BYTES]
    mkdir -p "$T/www/$1/v$2"
    "$python" -I "$T/py/archive.py" "$T/www/$1/v$2/unilens-$2-$rid.tar.gz" "$2" "$rid" "$3" ${4:+"$4"}
}

sums() {
    "$python" -I "$T/py/sums.py" "$T/www/$1" "${2:-plain}"
}

evil_absolute=$T/evil-absolute
export EVIL_ABSOLUTE="$evil_absolute"
for version in 0.1.0 0.2.0 0.3.0; do
    archive . "$version" good
    sums "v$version"
done
archive slow 0.1.0 good 1000000
sums slow/v0.1.0
archive star 0.1.0 good
sums star/v0.1.0 star
archive badsum 0.1.0 good
sums badsum/v0.1.0 broken
archive trunc 0.1.0 good 200000
head -c 100000 "$T/www/trunc/v0.1.0/unilens-0.1.0-$rid.tar.gz" > "$T/trunc.part"
mv "$T/trunc.part" "$T/www/trunc/v0.1.0/unilens-0.1.0-$rid.tar.gz"
sums trunc/v0.1.0
archive noline 0.1.0 good
sums noline/v0.1.0 other
for kind in crash wrongversion noexe dotdot absolute second symlink; do
    archive "$kind" 0.1.0 "$kind"
    sums "$kind/v0.1.0"
done
mkdir -p "$T/www/none"

make_plugin() {
    # make_plugin NAME VERSION [REPOSITORY]
    mkdir -p "$T/plugins/$1/bin" "$T/plugins/$1/.claude-plugin"
    cp "$launcher" "$T/plugins/$1/bin/unilens"
    chmod 755 "$T/plugins/$1/bin/unilens"
    {
        printf '{\n  "name": "unilens",\n  "version": "%s",\n' "$2"
        if [ -n "${3:-}" ]; then
            printf '  "repository": "%s",\n  "homepage": "%s",\n' "$3" "$3"
        fi
        printf '  "license": "MIT"\n}\n'
    } > "$T/plugins/$1/.claude-plugin/plugin.json"
}
make_plugin p010 0.1.0
make_plugin p020 0.2.0
make_plugin p030 0.3.0
make_plugin github 0.1.0 https://github.com/Aleshmandr/unilens

stub() {
    # stub FILE WORDS: an executable that prints WORDS and its arguments.
    mkdir -p "$(dirname "$1")"
    cat > "$1" << EOF
#!/bin/sh
echo "$2 \$*"
EOF
    chmod 755 "$1"
}

shim_uname() {
    # shim_uname NAME SYSTEM MACHINE
    mkdir -p "$T/shim/$1"
    cat > "$T/shim/$1/uname" << EOF
#!/bin/sh
case \${1:-} in
    -m) echo $3 ;;
    *) echo $2 ;;
esac
EOF
    chmod 755 "$T/shim/$1/uname"
}
shim_uname mingw MINGW64_NT-10.0-19045 x86_64
shim_uname msys MSYS_NT-10.0-22631 x86_64
shim_uname cygwin CYGWIN_NT-10.0-22631 x86_64
shim_uname freebsd FreeBSD amd64
shim_uname darwin-x64 Darwin x86_64
shim_uname darwin-arm64 Darwin arm64
shim_uname linux-x64 Linux x86_64
shim_uname linux-arm64 Linux aarch64
shim_uname linux-arm32 Linux armv7l

shim_tool() {
    # shim_tool NAME TOOL EXIT OUTPUT: a TOOL that prints OUTPUT and exits with EXIT.
    mkdir -p "$T/shim/$1"
    printf '#!/bin/sh\necho "%s"\nexit %s\n' "$4" "$3" > "$T/shim/$1/$2"
    chmod 755 "$T/shim/$1/$2"
}
# glibc's getconf knows GNU_LIBC_VERSION, musl's does not; musl's ldd names musl.
shim_tool glibc getconf 0 'glibc 2.39'
shim_tool no-glibc getconf 1 'getconf: GNU_LIBC_VERSION: unknown variable'
shim_tool musl-ldd ldd 1 'musl libc (x86_64)'
mkdir -p "$T/shim/ps-fails"
printf '#!/bin/sh\nexit 1\n' > "$T/shim/ps-fails/ps"
chmod 755 "$T/shim/ps-fails/ps"

free_port() {
    "$python" -I -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])'
}

port=$(free_port)
closed_port=$(free_port)
"$python" -I -u "$T/py/server.py" "$port" "$T/www" > "$T/server.log" 2>&1 &
background="$background $!"
served=
tries=0
while [ "$tries" -lt 40 ]; do
    if curl -q -s -o /dev/null "http://127.0.0.1:$port/"; then
        served=1
        break
    fi
    sleep 0.25
    tries=$((tries + 1))
done
if [ -z "$served" ]; then
    echo 'test-launcher.sh: the test server did not start' >&2
    cat "$T/server.log" >&2
    exit 1
fi
server=http://127.0.0.1:$port

init='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test-launcher","version":"0"}}}'
initialized='{"jsonrpc":"2.0","method":"notifications/initialized"}'
list='{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
call='{"jsonrpc":"2.0","method":"tools/call","params":{"name":"workspace_status","arguments":{}},"id":3}'
ping='{"jsonrpc":"2.0","id":"four","method":"ping"}'
other='{"jsonrpc":"2.0","id":5,"method":"resources/list"}'
asset=unilens-0.1.0-$rid.tar.gz

passes=0
failures=0
case_number=0

# A new scratch environment for one case: HOME, data folder (with a space), state, and the 0.1.0 plugin copy.
begin() {
    case_name=$1
    case_errors=
    case_number=$((case_number + 1))
    c=$T/c$case_number
    mkdir -p "$c/home" "$c/empty" "$c/tmp"
    home=$c/home
    data="$c/data with space"
    plugin=$T/plugins/p010
    url=$server
    lpath=$std_path
    mcp_timeout=25000
    bin=
    extra=
    wrap=
    log_mark=$(wc -l < "$T/server.log" | tr -d ' ')
}

end() {
    settle
    if [ -z "$case_errors" ]; then
        printf 'PASS %s\n' "$case_name"
        passes=$((passes + 1))
    else
        printf 'FAIL %s:%s\n' "$case_name" "$case_errors"
        failures=$((failures + 1))
        if [ -n "${TEST_VERBOSE:-}" ]; then
            for f in "$c"/*.out "$c"/*.err "$c"/*.sum; do
                if [ -f "$f" ]; then
                    printf '  --- %s\n' "$f"
                    sed 's/^/  /' "$f"
                fi
            done
        fi
    fi
}

# The launcher in the case's environment. extra holds NAME=VALUE words and wrap a command that runs the launcher,
# both split on purpose.
# shellcheck disable=SC2086
L() {
    $wrap env -i HOME="$home" PATH="$lpath" TMPDIR="$c/tmp" UNILENS_HOME="$c/state" CLAUDE_PROJECT_DIR="$c/empty" \
        ${data:+"CLAUDE_PLUGIN_DATA=$data"} ${url:+"UNILENS_RELEASE_URL=$url"} \
        ${mcp_timeout:+"MCP_TIMEOUT=$mcp_timeout"} ${bin:+"UNILENS_BIN=$bin"} $extra \
        "$shell" "$plugin/bin/unilens" "$@"
}

run() {
    if "$@"; then
        status=0
    else
        status=$?
    fi
}

# mcp NAME MESSAGE...: sends the messages to `unilens mcp` and summarizes the answers in $c/NAME.sum.
mcp() {
    mcp_name=$1
    shift
    started=$(now)
    printf '%s\n' "$@" | L mcp > "$c/$mcp_name.out" 2> "$c/$mcp_name.err" || true
    elapsed=$(($(now) - started))
    "$python" -I "$T/py/mcp.py" "$c/$mcp_name.out" > "$c/$mcp_name.sum"
}

check() {
    description=$1
    shift
    if ! "$@"; then
        case_errors="$case_errors [$description]"
    fi
}

has() {
    grep -q -F -e "$2" "$1" 2> /dev/null
}

lacks() {
    ! grep -q -F -e "$2" "$1" 2> /dev/null
}

is() {
    [ "$1" = "$2" ]
}

within() {
    [ "$1" -ge "$2" ] && [ "$1" -le "$3" ]
}

gets() {
    tail -n +"$((log_mark + 1))" "$T/server.log" | grep -c -F "\"GET $1 HTTP" || true
}

no_gets() {
    is "$(tail -n +"$((log_mark + 1))" "$T/server.log" | grep -c -F '"GET ' || true)" 0
}

installed_in() {
    [ -f "$1/builds/unilens-$2-$rid/.unilens-download" ]
}

builds_count() {
    count=0
    for entry in "$data"/builds/* "$data"/builds/.[!.]*; do
        if [ -e "$entry" ]; then
            count=$((count + 1))
        fi
    done
    echo "$count"
}

# No lock, and no temporary, trash or stale-lock folder.
no_leftovers() {
    for entry in "$data/lock" "$data"/tmp.* "$data"/trash.* "$data"/lock.*; do
        if [ -e "$entry" ]; then
            return 1
        fi
    done
}

# No leftovers and no build.
clean_failure() {
    no_leftovers && is "$(builds_count)" 0
}

absent() {
    [ ! -e "$1" ]
}

wait_for() {
    seconds=$1
    shift
    waited=0
    while ! "$@"; do
        if [ "$waited" -ge "$((seconds * 4))" ]; then
            return 1
        fi
        sleep 0.25
        waited=$((waited + 1))
    done
}

lock_gone() {
    [ ! -d "$data/lock" ]
}

# Lets a download worker of the case finish before the next case counts requests.
settle() {
    if [ -n "$data" ]; then
        wait_for 60 lock_gone || true
    fi
}

# --- No arguments ----------------------------------------------------------------------------------------------------

begin 'no arguments: one usage line, exit 0, no lookup, wait or download'
bin=$T/nowhere/unilens
mkdir -p "$home/.unilens/bin.old"
started=$(now)
run L < /dev/null > "$c/usage.out" 2> "$c/usage.err"
elapsed=$(($(now) - started))
check 'exit 0' is "$status" 0
check 'one usage line' is "$(wc -l < "$c/usage.out" | tr -d ' ')" 1
check 'the usage' has "$c/usage.out" "usage: unilens <command> [arguments]; \`unilens --help\` lists the commands"
check 'nothing on stderr' is "$(cat "$c/usage.err")" ''
check 'at once, without the install wait' within "$elapsed" 0 3
check 'no request' no_gets
check 'no data folder' absent "$data"
end

# --- The MCP path and the hook (test plan 3) -------------------------------------------------------------------------

begin 'mcp: a first start downloads, verifies and runs the build within the budget'
mcp start "$init"
check 'the build answers initialize' has "$c/start.sum" 'server fake-unilens 0.1.0'
check 'within the 3 s budget' within "$elapsed" 0 4
check 'one GET of SHA256SUMS' is "$(gets /v0.1.0/SHA256SUMS)" 1
check 'one GET of the archive' is "$(gets "/v0.1.0/$asset")" 1
check 'the build is marked' installed_in "$data" 0.1.0
check 'the marker records the hash' has "$data/builds/unilens-0.1.0-$rid/.unilens-download" "sha256="
check 'no lock or temporary folder' no_leftovers
check 'nothing on stderr' is "$(cat "$c/start.err")" ''
mcp again "$init"
check 'a second start makes no request' is "$(gets "/v0.1.0/$asset")" 1
end

begin 'hook: silent, exit 0, no download and no data folder without a build'
run L hook claude-post-tool-use < /dev/null > "$c/hook.out" 2> "$c/hook.err"
check 'exit 0' is "$status" 0
check 'no output' is "$(cat "$c/hook.out" "$c/hook.err")" ''
check 'no request' no_gets
check 'no data folder' absent "$data"
end

begin 'hook: runs the installed build'
run L launcher fetch > /dev/null 2>&1
run L hook claude-post-tool-use < /dev/null > "$c/hook.out" 2> "$c/hook.err"
check 'exit 0' is "$status" 0
check 'no output' is "$(cat "$c/hook.out" "$c/hook.err")" ''
end

begin 'worker: runs under the tested shell when started directly'
run L __fetch-worker > "$c/worker.out" 2>&1
check 'exit 0' is "$status" 0
check 'no output' is "$(cat "$c/worker.out")" ''
check 'installed' installed_in "$data" 0.1.0
check 'no lock or temporary folder' no_leftovers
end

# --- Failures (test plan 4) ------------------------------------------------------------------------------------------

# failure NAME URL CLASS REASON: a failed download leaves nothing behind and says why on stderr and in the stand-in.
failure() {
    begin "failure: $1"
    url=$2
    run L version > "$c/version.out" 2> "$c/version.err"
    check 'exit 127' is "$status" 127
    check "stderr says: $4" has "$c/version.err" "$4"
    check "recorded as $3" has "$data/last-failure" " 0.1.0-$rid $3 "
    check 'no lock, temporary folder or build' clean_failure
    mcp standin "$init" "$call"
    check 'the stand-in answers initialize' has "$c/standin.sum" 'server unilens 0.1.0'
    check 'its instructions say why' has "$c/standin.sum" "could not be installed: $4"
    check 'workspace_status says why' has "$c/standin.sum" "$4"
    check 'valid JSON-RPC' lacks "$c/standin.sum" invalid
    check 'no lock, temporary folder or build afterwards' clean_failure
}

failure 'a SHA256SUMS that does not match' "$server/badsum" unusable \
    'the download did not match the SHA-256 published with release v0.1.0; it was deleted and not run'
log_mark=$(wc -l < "$T/server.log" | tr -d ' ')
run L version > /dev/null 2>&1
check 'a second automatic start makes no request (cooldown)' no_gets
run L launcher fetch > "$c/fetch.out" 2> "$c/fetch.err"
check 'launcher fetch ignores the cooldown' is "$(gets /badsum/v0.1.0/SHA256SUMS)" 1
check 'launcher fetch exits 1' is "$status" 1
check 'launcher fetch says why' has "$c/fetch.err" 'did not match the SHA-256'
now_epoch=$(now)
printf '%s 0.1.0-%s unusable old reason\n' "$((now_epoch - 3700))" "$rid" > "$data/last-failure"
log_mark=$(wc -l < "$T/server.log" | tr -d ' ')
run L version > /dev/null 2>&1
check 'the cooldown ends after an hour' is "$(gets /badsum/v0.1.0/SHA256SUMS)" 1
printf '%s 0.0.9-%s unusable other version\n' "$now_epoch" "$rid" > "$data/last-failure"
log_mark=$(wc -l < "$T/server.log" | tr -d ' ')
run L version > /dev/null 2>&1
check 'a failure of another version sets no cooldown' is "$(gets /badsum/v0.1.0/SHA256SUMS)" 1
end

failure 'a truncated archive' "$server/trunc" unusable "could not unpack $asset"
end
failure 'no build for this platform' "$server/noline" unusable "release v0.1.0 has no build for $rid"
end
failure 'a build that does not run' "$server/crash" unusable 'the build does not run on this computer (exit code 3)'
end
failure 'a build of another version' "$server/wrongversion" unusable 'the build reports version 9.9.9, not 0.1.0'
end
failure 'an archive without the executable' "$server/noexe" unusable \
    "could not unpack $asset: it holds no executable unilens-0.1.0-$rid/unilens"
end
failure 'an archive with a .. path' "$server/dotdot" unusable \
    "could not unpack $asset: it holds more than the folder unilens-0.1.0-$rid"
check 'nothing written into the data folder' absent "$data/evil-dotdot"
check 'nothing written above it' absent "$c/evil-dotdot"
check 'nothing written further up' absent "$T/evil-dotdot"
end
failure 'an archive with an absolute path' "$server/absolute" unusable \
    "could not unpack $asset: it holds more than the folder unilens-0.1.0-$rid"
check 'nothing written at the absolute path' absent "$evil_absolute"
end
failure 'an archive with a second top folder' "$server/second" unusable \
    "could not unpack $asset: it holds more than the folder unilens-0.1.0-$rid"
end
failure 'an archive with a symbolic link' "$server/symlink" unusable \
    "could not unpack $asset: it holds more than the folder unilens-0.1.0-$rid of plain files"
end

failure 'connection refused' "http://127.0.0.1:$closed_port" network "could not connect to 127.0.0.1:$closed_port"
end

failure 'a version that is not published' "$server/none" network \
    "Unilens 0.1.0 is not published at $server/none/v0.1.0/SHA256SUMS yet"
log_mark=$(wc -l < "$T/server.log" | tr -d ' ')
run L version > /dev/null 2>&1
check 'a network failure sets no cooldown' is "$(gets /none/v0.1.0/SHA256SUMS)" 1
end

begin 'release URL: anything but https, file and http to this computer is refused without a request'
for refused in http://example.com "http://127.0.0.1.example.com:$port" "http://localhost@127.0.0.1:$port" \
    "http://127.0.0.1:$port@example.com" ftp://127.0.0.1/ "http://127.0.0.1:x"; do
    url=$refused
    run L version > "$c/refused.out" 2> "$c/refused.err"
    check "$refused: exit 127" is "$status" 127
    check "$refused: says so" has "$c/refused.err" \
        'UNILENS_RELEASE_URL must start with https://, file://, or http:// to this computer'
done
check 'no request' no_gets
check 'no data folder' absent "$data"
for accepted in "http://localhost:$closed_port" "http://[::1]:$closed_port/" https://mirror.example/releases; do
    url=$accepted
    run L launcher > "$c/accepted.out" 2>&1
    check "$accepted: accepted" has "$c/accepted.out" "release: ${accepted%/}/v0.1.0/$asset"
done
end

begin 'release URL: a file:// folder and SHA256SUMS lines in binary-mode form install'
url=file://$T/www
run L version > "$c/version.out" 2> "$c/version.err"
check 'file:// installs' is "$(cat "$c/version.out")" 0.1.0
data="$c/data two"
url=$server/star
run L version > "$c/star.out" 2> "$c/star.err"
check '*name lines with upper-case hex install' is "$(cat "$c/star.out")" 0.1.0
mkdir -p "$c/www with space"
cp -R "$T/www/v0.1.0" "$c/www with space/"
data="$c/data three"
url="file://$c/www with space"
run L version > "$c/space.out" 2> "$c/space.err"
check 'a file:// folder with a space in its path installs' is "$(cat "$c/space.out")" 0.1.0
data="$c/data four"
url='https://[zz'
run L version > "$c/invalid.out" 2> "$c/invalid.err"
check 'an invalid URL says so' has "$c/invalid.err" ' ago: the release URL is not a valid URL'
end

begin 'release URL: a redirect to anything but https:// is refused'
url=$server/redirect-http
run L version > "$c/version.out" 2> "$c/version.err"
check 'exit 127' is "$status" 127
check 'says so' has "$c/version.err" "127.0.0.1:$port redirected the download to an address that is not https://"
check 'the redirect is not followed' is "$(gets /v0.1.0/SHA256SUMS)" 0
check 'no lock, temporary folder or build' clean_failure
end

begin 'release URL: a user name and password in it reach no message'
url="https://deploy:s3cr3t@127.0.0.1:$closed_port/unilens"
run L version > "$c/version.out" 2> "$c/version.err"
check 'says why without them' has "$c/version.err" "could not connect to 127.0.0.1:$closed_port"
check 'not on stderr' lacks "$c/version.err" s3cr3t
check 'not in last-failure' lacks "$data/last-failure" s3cr3t
run L launcher > "$c/launcher.out" 2>&1
check 'launcher shows the URL without them' has "$c/launcher.out" \
    "release: https://127.0.0.1:$closed_port/unilens/v0.1.0/$asset"
check 'nor anywhere else in launcher' lacks "$c/launcher.out" s3cr3t
mcp standin "$init" "$call"
check 'nor in the stand-in' lacks "$c/standin.out" s3cr3t
end

# --- A slow download and the stand-in (test plan 5) ------------------------------------------------------------------

begin 'stand-in: a slow download gives the downloading stand-in after 8 s, then the build'
printf 'limit-rate = 100k\n' > "$home/.curlrc"
url=$server/slow
mcp_timeout=
started=$(now)
# The feeder waits for the stand-in's first answer in slow.out before it sends the last call.
# shellcheck disable=SC2094
{
    printf '%s\n' "$init" "$initialized" "$list" "$call" "$ping" "$other"
    wait_for 30 test -s "$c/slow.out" || true
    now > "$c/answered"
    wait_for 90 installed_in "$data" 0.1.0 || true
    printf '%s\n' "$call"
} | L mcp > "$c/slow.out" 2> "$c/slow.err" || true
"$python" -I "$T/py/mcp.py" "$c/slow.out" > "$c/slow.sum"
answered=$(($(cat "$c/answered") - started))
check 'answers after the default 8 s budget' within "$answered" 7 11
check 'serves as the stand-in' has "$c/slow.sum" 'server unilens 0.1.0'
check 'the instructions say it is downloading' has "$c/slow.sum" \
    "is downloading its build (version 0.1.0 for $label, about 40 MB) and has no code tools"
check 'tools/list has workspace_status' has "$c/slow.sum" 'tools workspace_status(read-only)'
check 'workspace_status reports the progress' has "$c/slow.sum" 'text 3 Unilens 0.1.0 is still downloading ('
check 'ping' has "$c/slow.sum" 'result "four" {}'
check 'other requests get -32601' has "$c/slow.sum" 'error 5 -32601 Unilens is not available'
check 'workspace_status later says it is downloaded' has "$c/slow.sum" \
    'text 3 Unilens 0.1.0 has been downloaded. Tell the user once to run /mcp and reconnect plugin:unilens:unilens'
check 'no answer to the notification' is "$(wc -l < "$c/slow.sum" | tr -d ' ')" 7
check 'valid JSON-RPC' lacks "$c/slow.sum" invalid
check 'stderr says it is downloading' has "$c/slow.err" 'unilens: Unilens 0.1.0 is still downloading'
check 'one GET of the archive' is "$(gets "/slow/v0.1.0/$asset")" 1
mcp next "$init"
check 'the next start runs the build' has "$c/next.sum" 'server fake-unilens 0.1.0'
end

begin 'stand-in: JSON-escapes every interpolated string'
bin=$(printf '/no/such "quoted" back\\slash\ttab\nnext line')
mcp weird "$init" "$call" "$ping" "$other"
check 'valid JSON-RPC' lacks "$c/weird.sum" invalid
check 'one answer per request' is "$(wc -l < "$c/weird.sum" | tr -d ' ')" 5
check 'the problem is in the instructions' has "$c/weird.sum" 'UNILENS_BIN is /no/such "quoted" back\slash tab\nnext line'
check 'and in workspace_status' has "$c/weird.sum" 'text 3 Unilens is not available in this session: UNILENS_BIN is'
check 'a string id is echoed' has "$c/weird.sum" 'result "four" {}'
end

begin 'stand-in: answers with the id of the request, also an escaped or negative one, and a batch with one error'
extra=UNILENS_DOWNLOAD=0
nested='{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"workspace_status","arguments":{"id":"x"}}}'
escaped='{"jsonrpc":"2.0","id":"a\"b","method":"ping"}'
negative='{"jsonrpc":"2.0","id":-6,"method":"ping"}'
batch='[{"jsonrpc":"2.0","id":8,"method":"ping"},{"jsonrpc":"2.0","id":9,"method":"tools/list"}]'
mcp ids "$nested" "$escaped" "$negative" "$batch"
check 'valid JSON-RPC' lacks "$c/ids.sum" invalid
check 'one answer per line' is "$(wc -l < "$c/ids.sum" | tr -d ' ')" 4
check 'an id inside the arguments is not the request id' has "$c/ids.sum" 'text 7 Unilens is not available'
check 'an escaped string id' has "$c/ids.sum" 'result "a\"b" {}'
check 'a negative id' has "$c/ids.sum" 'result -6 {}'
check 'a batch gets one error' has "$c/ids.sum" 'error null -32600 Unilens does not answer batches'
end

# --- Concurrency (test plan 6) ---------------------------------------------------------------------------------------

begin 'concurrency: 10 simultaneous starts make one download'
printf 'limit-rate = 100k\n' > "$home/.curlrc"
url=$server/slow
mcp_timeout=24000
pids=
for i in 1 2 3 4 5 6 7 8 9 10; do
    printf '%s\n' "$init" | L mcp > "$c/start$i.out" 2> "$c/start$i.err" &
    pids="$pids $!"
done
for pid in $pids; do
    wait "$pid" || true
done
wait_for 90 installed_in "$data" 0.1.0 || true
settle
answered=0
for i in 1 2 3 4 5 6 7 8 9 10; do
    "$python" -I "$T/py/mcp.py" "$c/start$i.out" > "$c/start$i.sum"
    if grep -q -E '^server (fake-unilens|unilens) 0.1.0$' "$c/start$i.sum"; then
        answered=$((answered + 1))
    fi
done
check 'every start answers initialize' is "$answered" 10
check 'exactly one GET of the archive' is "$(gets "/slow/v0.1.0/$asset")" 1
check 'one build' is "$(builds_count)" 1
check 'no lock or temporary folder' no_leftovers
end

# --- Locks (test plan 7) ---------------------------------------------------------------------------------------------

begin 'lock: a live owner makes others wait; its death lets a waiting command take over'
mkdir -p "$data/lock"
sleep 120 &
holder=$!
background="$background $holder"
printf '%s %s\n' "$holder" "$(now)" > "$data/lock/owner"
mcp_timeout=23000
mcp held "$init" "$call"
check 'mcp gives the downloading stand-in' has "$c/held.sum" 'is downloading its build'
check 'workspace_status says downloading' has "$c/held.sum" 'Unilens 0.1.0 is still downloading (0 MB of about 40 MB)'
check 'no request' no_gets
L version > "$c/version.out" 2> "$c/version.err" &
waiter=$!
sleep 3
if kill -0 "$waiter" 2> /dev/null; then
    still_waiting=1
else
    still_waiting=0
fi
check 'version waits for the owner' is "$still_waiting" 1
kill "$holder"
wait "$holder" 2> /dev/null || true
run wait "$waiter"
check 'version then runs the build' is "$(cat "$c/version.out")" 0.1.0
check 'one GET of the archive' is "$(gets "/v0.1.0/$asset")" 1
end

begin 'lock: a dead owner, an owner line older than 30 min, and an old lock without owner are broken'
sleep 0 &
dead=$!
wait "$dead" || true
mkdir -p "$data/lock"
printf '%s %s\n' "$dead" "$(now)" > "$data/lock/owner"
run L version > "$c/dead.out" 2> "$c/dead.err"
check 'dead owner: installs' is "$(cat "$c/dead.out")" 0.1.0
data="$c/data old"
mkdir -p "$data/lock"
sleep 120 &
background="$background $!"
printf '%s %s\n' "$!" "$(($(now) - 3600))" > "$data/lock/owner"
run L version > "$c/old.out" 2> "$c/old.err"
check 'old owner line: installs' is "$(cat "$c/old.out")" 0.1.0
data="$c/data ownerless"
mkdir -p "$data/lock"
touch -t 200101010000 "$data/lock"
run L version > "$c/ownerless.out" 2> "$c/ownerless.err"
check 'old lock without owner: installs' is "$(cat "$c/ownerless.out")" 0.1.0
end

begin 'lock: a fresh lock without owner is left alone'
mkdir -p "$data/lock"
mcp_timeout=22000
mcp fresh "$init" "$call"
check 'mcp gives the downloading stand-in at once' has "$c/fresh.sum" 'is downloading its build'
check 'without waiting (MCP_TIMEOUT 22000 leaves none)' within "$elapsed" 0 2
check 'no request' no_gets
check 'the lock stays' test -d "$data/lock"
run L launcher > "$c/launcher.out" 2>&1
check 'launcher says downloading' has "$c/launcher.out" 'state: downloading (0 MB so far)'
rm -rf "$data/lock"
end

# Whether the worker that holds the lock downloads the archive; its pid in $worker.
worker_downloading() {
    { read -r worker _ < "$data/lock/owner"; } 2> /dev/null && [ -f "$data/tmp.$worker/$asset" ]
}

begin 'lock: waiting commands take over from a killed worker, download once more and all run the build'
printf 'limit-rate = 100k\n' > "$home/.curlrc"
url=$server/slow
waiters=
for i in 1 2 3 4 5 6; do
    (run L version > "$c/w$i.out" 2> "$c/w$i.err"; echo "$status" > "$c/w$i.status") &
    waiters="$waiters $!"
done
wait_for 10 worker_downloading || true
if [ -n "${worker:-}" ]; then
    kill -9 "$worker" 2> /dev/null || true
    # Its curl would go on downloading on its own.
    for pid in $(ps -A -ww -o pid= -o args= | awk -v t="$data/tmp.$worker/" 'index($0, t) && !/awk -v t=/ { print $1 }'); do
        kill -9 "$pid" 2> /dev/null || true
    done
fi
for pid in $waiters; do
    wait "$pid" || true
done
ran=0
for i in 1 2 3 4 5 6; do
    if [ "$(cat "$c/w$i.status"):$(cat "$c/w$i.out")" = 0:0.1.0 ]; then
        ran=$((ran + 1))
    fi
done
check 'a worker was killed while it downloaded' test -n "${worker:-}"
check 'every waiting command runs the build' is "$ran" 6
check 'two GETs of the archive: the killed one and one more' is "$(gets "/slow/v0.1.0/$asset")" 2
settle
check 'no lock or temporary folder' no_leftovers
end

begin 'worker: outlives a kill of the process group and the processes of the command that started it'
printf 'limit-rate = 100k\n' > "$home/.curlrc"
url=$server/slow
wrap="$python -I $T/py/group.py"
run L version > "$c/group.out" 2> "$c/group.err"
wrap=
check 'the command was stopped' is "$(cat "$c/group.out")" ''
check 'the download goes on and installs the build' wait_for 60 installed_in "$data" 0.1.0
check 'one GET of the archive' is "$(gets "/slow/v0.1.0/$asset")" 1
settle
check 'no lock or temporary folder' no_leftovers
end

# --- Upgrade, fallback and cleanup (test plan 8) ---------------------------------------------------------------------

begin 'upgrade: the previous build runs until the new one is installed; cleanup keeps two and any build in use'
run L launcher fetch > "$c/fetch.out" 2> "$c/fetch.err"
check 'launcher fetch installs 0.1.0 and exits 0' is "$status" 0
plugin=$T/plugins/p020
url=$server/none
run L version > "$c/fallback.out" 2> "$c/fallback.err"
check '0.2.0 not served: 0.1.0 runs' is "$(cat "$c/fallback.out")" 0.1.0
check 'with a note on stderr' has "$c/fallback.err" 'unilens: running Unilens 0.1.0 until Unilens 0.2.0 is installed'
run L launcher > "$c/launcher.out" 2>&1
check 'launcher names the previous build' has "$c/launcher.out" 'source: previous release build'
extra=UNILENS_DOWNLOAD=0
run L version > "$c/off.out" 2> "$c/off.err"
check 'downloads off: 0.1.0 runs' is "$(cat "$c/off.out")" 0.1.0
check 'with a note that says why 0.2.0 does not come' has "$c/off.err" \
    'unilens: running Unilens 0.1.0; Unilens 0.2.0 is not downloaded, because UNILENS_DOWNLOAD=0'
run L launcher > "$c/off-launcher.out" 2>&1
check 'launcher says so' has "$c/off-launcher.out" \
    'problem: downloads are turned off (UNILENS_DOWNLOAD=0), so Unilens 0.2.0 is not downloaded'
extra=
mcp previous "$init"
check 'mcp runs it too' has "$c/previous.sum" 'server fake-unilens 0.1.0'
run L hook claude-post-tool-use < /dev/null > "$c/hook.out" 2> "$c/hook.err"
check 'the hook runs it silently' is "$status:$(cat "$c/hook.out" "$c/hook.err")" 0:
url=$server
run L version > "$c/v020.out" 2> "$c/v020.err"
check '0.2.0 served: installed and run' is "$(cat "$c/v020.out")" 0.2.0
check '0.1.0 kept' installed_in "$data" 0.1.0
plugin=$T/plugins/p030
"$data/builds/unilens-0.1.0-$rid/unilens" sleep 120 &
user=$!
background="$background $user"
run L version > "$c/v030.out" 2> "$c/v030.err"
check '0.3.0 installed and run' is "$(cat "$c/v030.out")" 0.3.0
check '0.2.0 kept as the fallback' installed_in "$data" 0.2.0
check '0.1.0 kept while a process runs from it' installed_in "$data" 0.1.0
kill "$user" 2> /dev/null || true
wait "$user" 2> /dev/null || true
rm -rf "$data/builds/unilens-0.3.0-$rid"
lpath=$T/shim/ps-fails:$std_path
run L version > "$c/v030ps.out" 2> "$c/v030ps.err"
check '0.3.0 reinstalled' is "$(cat "$c/v030ps.out")" 0.3.0
check '0.1.0 kept when ps fails' installed_in "$data" 0.1.0
rm -rf "$data/builds/unilens-0.3.0-$rid"
lpath=$std_path
run L version > "$c/v030b.out" 2> "$c/v030b.err"
check '0.3.0 reinstalled again' is "$(cat "$c/v030b.out")" 0.3.0
check '0.1.0 removed once unused' test ! -e "$data/builds/unilens-0.1.0-$rid"
check '0.2.0 kept' installed_in "$data" 0.2.0
check 'no trash or temporary folder' no_leftovers
plugin=$T/plugins/p010
url=$server/none
run L version > "$c/back.out" 2> "$c/back.err"
check 'back at 0.1.0: the newest other build, 0.3.0, runs' is "$(cat "$c/back.out")" 0.3.0
check 'with a note on stderr' has "$c/back.err" 'unilens: running Unilens 0.3.0 until Unilens 0.1.0 is installed'
end

# --- Precedence (test plan 9) ----------------------------------------------------------------------------------------

begin 'precedence: ~/.unilens/bin, PATH and UNILENS_BIN come first and never download'
stub "$home/.unilens/bin/unilens" home-stub
run L version > "$c/home.out" 2> "$c/home.err"
check 'the build in ~/.unilens/bin runs' is "$(cat "$c/home.out")" 'home-stub version'
run L launcher > "$c/launcher.out" 2>&1
check 'launcher names ~/.unilens/bin' has "$c/launcher.out" 'source: ~/.unilens/bin'
run L launcher fetch > "$c/fetch.out" 2> "$c/fetch.err"
check 'launcher fetch exits 2 with a build of your own' is "$status" 2
stub "$c/pathbin/unilens" path-stub
lpath=$c/pathbin:$std_path
run L version > "$c/both.out" 2>&1
check 'the build in ~/.unilens/bin goes before PATH' is "$(cat "$c/both.out")" 'home-stub version'
rm -rf "$home/.unilens"
run L version > "$c/path.out" 2>&1
check 'PATH runs' is "$(cat "$c/path.out")" 'path-stub version'
run L launcher > "$c/launcher-path.out" 2>&1
check 'launcher names PATH' has "$c/launcher-path.out" 'source: PATH'
stub "$c/own/unilens" own-stub
bin=$c/own/unilens
run L version > "$c/bin.out" 2>&1
check 'UNILENS_BIN runs first' is "$(cat "$c/bin.out")" 'own-stub version'
run L launcher > "$c/launcher-bin.out" 2>&1
check 'launcher names UNILENS_BIN' has "$c/launcher-bin.out" 'source: UNILENS_BIN'
bin=/nonexistent
run L version > "$c/bad.out" 2> "$c/bad.err"
check 'UNILENS_BIN=/nonexistent: exit 127' is "$status" 127
check 'and says so' has "$c/bad.err" 'unilens: UNILENS_BIN is /nonexistent, which is not the unilens executable'
mcp badbin "$init"
check 'the stand-in says so' has "$c/badbin.sum" \
    'not available in this session: UNILENS_BIN is /nonexistent, which is not the unilens executable. This matters only'
run L hook claude-post-tool-use < /dev/null > "$c/badhook.out" 2>&1
check 'the hook stays silent' is "$status:$(cat "$c/badhook.out")" 0:
check 'no request' no_gets
check 'no data folder' absent "$data"
end

begin 'precedence: UNILENS_USE_RELEASE=1 and UNILENS_LAUNCHER skip ~/.unilens/bin and PATH; the plugin is not on PATH'
stub "$home/.unilens/bin/unilens" home-stub
stub "$c/pathbin/unilens" path-stub
lpath=$c/pathbin:$std_path
extra=UNILENS_USE_RELEASE=1
run L version > "$c/release.out" 2> "$c/release.err"
check 'UNILENS_USE_RELEASE=1 takes the release path' is "$(cat "$c/release.out")" 0.1.0
run L launcher fetch > "$c/fetch.out" 2> "$c/fetch.err"
check 'launcher fetch applies with UNILENS_USE_RELEASE=1' is "$status" 0
rm -rf "$home/.unilens"
extra=UNILENS_LAUNCHER=1
run L version > "$c/nested.out" 2> "$c/nested.err"
check 'UNILENS_LAUNCHER skips PATH' is "$(cat "$c/nested.out")" 0.1.0
extra=
lpath=$plugin/bin:$std_path
run L version > "$c/self.out" 2> "$c/self.err"
check 'the launcher never runs itself from PATH' is "$(cat "$c/self.out")" 0.1.0
lpath=$T/plugins/p020/bin:$std_path
run L version > "$c/copy.out" 2> "$c/copy.err"
check 'nor another copy, of another version' is "$(cat "$c/copy.out")" 0.1.0
run L launcher > "$c/copy-launcher.out" 2>&1
check 'launcher names the release build' has "$c/copy-launcher.out" 'source: release build'
end

begin 'precedence: an incomplete ~/.unilens/bin waits 10 s, mcp as long as for a download, and never downloads'
started=$(now)
home=$c/empty-bin
mkdir -p "$home/.unilens/bin"
mcp_timeout=
(mcp empty "$init"; echo "$elapsed" > "$c/empty.elapsed") &
first=$!
home=$c/both
mkdir -p "$home/.unilens/bin" "$home/.unilens/bin.old"
mcp_timeout=10000
(mcp both "$init"; echo "$elapsed" > "$c/both.elapsed") &
second=$!
mcp_timeout=
home=$c/old-only
mkdir -p "$home/.unilens/bin.old"
(run L version > "$c/oldonly.out" 2> "$c/oldonly.err"; echo "$status $(($(now) - started))" > "$c/oldonly.status") &
third=$!
home=$c/swapping
mkdir -p "$home/.unilens/bin.old"
stub "$home/.unilens/bin/unilens" new-build
(run L version > "$c/swap.out" 2> "$c/swap.err"; now > "$c/swap.done") &
fourth=$!
sleep 2
touch "$home/.unilens/bin/.unilens-install"
for pid in $first $second $third $fourth; do
    wait "$pid" || true
done
check 'an empty bin: mcp gives the stand-in after its 8 s budget' within "$(cat "$c/empty.elapsed")" 7 10
check 'it says so' has "$c/empty.sum" \
    'not available in this session: ~/.unilens/bin holds no complete Unilens build; rerun scripts/install.sh'
check 'MCP_TIMEOUT 10000 leaves mcp no time to wait' within "$(cat "$c/both.elapsed")" 0 2
# The quoted ~/.unilens/bin is the launcher's text for the user.
# shellcheck disable=SC2088
check 'it names both folders' has "$c/both.sum" \
    '~/.unilens/bin holds no complete Unilens build, and ~/.unilens/bin.old is left from an unfinished scripts/install.sh'
check 'only bin.old: exit 127 after about 10 s' within "$(cut -d ' ' -f 2 "$c/oldonly.status")" 9 13
check 'with exit 127' is "$(cut -d ' ' -f 1 "$c/oldonly.status")" 127
check 'it names bin.old' has "$c/oldonly.err" 'unilens: ~/.unilens/bin.old is left from an unfinished scripts/install.sh'
check 'a swap that completes: the new build runs' is "$(cat "$c/swap.out")" 'new-build version'
check 'as soon as its marker is written' within "$(($(cat "$c/swap.done") - started))" 1 5
check 'no request' no_gets
check 'no data folder' absent "$data"
end

begin 'precedence: UNILENS_DOWNLOAD=0 never downloads'
extra=UNILENS_DOWNLOAD=0
mcp off "$init" "$call"
check 'the stand-in says downloads are off' has "$c/off.sum" \
    'not available in this session: downloads are turned off (UNILENS_DOWNLOAD=0); set UNILENS_BIN or build with scripts/install.sh'
check 'and does not ask Claude to tell the user, who chose it' lacks "$c/off.sum" 'tell the user'
run L launcher fetch > "$c/fetch.out" 2> "$c/fetch.err"
check 'launcher fetch exits 2' is "$status" 2
check 'no request' no_gets
extra=
run L launcher fetch > /dev/null 2>&1
extra=UNILENS_DOWNLOAD=0
run L version > "$c/installed.out" 2>&1
check 'an installed build still runs' is "$(cat "$c/installed.out")" 0.1.0
end

# --- The data folder (test plan 10) ----------------------------------------------------------------------------------

begin "data folder: derived from a plugin cache path when CLAUDE_PLUGIN_DATA is unset (Claude's Bash tool)"
mkdir -p "$c/claude/plugins/cache/unilens/unilens"
cp -R "$T/plugins/p010" "$c/claude/plugins/cache/unilens/unilens/0.1.0"
plugin=$c/claude/plugins/cache/unilens/unilens/0.1.0
data=
run L launcher > "$c/launcher.out" 2>&1
check 'launcher names the derived folder' has "$c/launcher.out" "data: $c/claude/plugins/data/unilens-unilens"
run L version > "$c/version.out" 2> "$c/version.err"
check 'installs there' installed_in "$c/claude/plugins/data/unilens-unilens" 0.1.0
check 'and runs' is "$(cat "$c/version.out")" 0.1.0
mkdir -p "$c/claude/plugins/cache/my.market/unilens"
cp -R "$T/plugins/p010" "$c/claude/plugins/cache/my.market/unilens/0.1.0"
plugin=$c/claude/plugins/cache/my.market/unilens/0.1.0
run L launcher > "$c/odd.out" 2>&1
check 'other characters become -' has "$c/odd.out" "data: $c/claude/plugins/data/unilens-my-market"
data=$c/claude/plugins/data/unilens-unilens
end

begin 'data folder: <config>/plugins/data/<plugin>-<marketplace> for a copy in a marketplace folder (loaded in place)'
mkdir -p "$c/checkout/.claude-plugin"
printf '{\n  "name": "my.market",\n  "owner": { "name": "Someone" },\n  "plugins": []\n}\n' \
    > "$c/checkout/.claude-plugin/marketplace.json"
cp -R "$T/plugins/p010" "$c/checkout/plugin"
plugin=$c/checkout/plugin
data=
run L launcher > "$c/launcher.out" 2>&1
check 'in ~/.claude' has "$c/launcher.out" "data: $home/.claude/plugins/data/unilens-my-market"
extra="CLAUDE_CONFIG_DIR=$c/config"
run L launcher > "$c/config.out" 2>&1
check 'in CLAUDE_CONFIG_DIR' has "$c/config.out" "data: $c/config/plugins/data/unilens-my-market"
run L version > "$c/version.out" 2> "$c/version.err"
check 'installs there' installed_in "$c/config/plugins/data/unilens-my-market" 0.1.0
check 'and runs' is "$(cat "$c/version.out")" 0.1.0
data=$c/config/plugins/data/unilens-my-market
end

begin 'data folder: unknown outside a plugin cache and a marketplace folder without CLAUDE_PLUGIN_DATA'
data=
run L version > "$c/version.out" 2> "$c/version.err"
check 'exit 127' is "$status" 127
check 'says so' has "$c/version.err" \
    "unilens: this plugin copy has no data folder: CLAUDE_PLUGIN_DATA is not set, and the copy is neither in Claude Code's plugin cache nor in a marketplace folder; set CLAUDE_PLUGIN_DATA or UNILENS_BIN"
mcp unknown "$init"
check 'the stand-in says so' has "$c/unknown.sum" 'this plugin copy has no data folder'
run L hook claude-post-tool-use < /dev/null > "$c/hook.out" 2>&1
check 'the hook stays silent' is "$status:$(cat "$c/hook.out")" 0:
run L launcher fetch > /dev/null 2>&1
check 'launcher fetch exits 2' is "$status" 2
check 'no request' no_gets
end

# --- Platforms (test plan 11) ----------------------------------------------------------------------------------------

begin 'platform: other systems have no release build and stay quiet'
lpath=$T/shim/freebsd:$std_path
run L hook claude-post-tool-use < /dev/null > "$c/hook.out" 2>&1
check 'the hook is silent' is "$status:$(cat "$c/hook.out")" 0:
mcp freebsd "$init"
check 'the stand-in names the system' has "$c/freebsd.sum" 'there is no Unilens release build for FreeBSD amd64 yet'
run L launcher fetch > /dev/null 2>&1
check 'launcher fetch exits 2' is "$status" 2
run L launcher > "$c/launcher.out" 2>&1
check 'launcher says platform none' has "$c/launcher.out" 'platform: none ('
check 'no request' no_gets
check 'no data folder' absent "$data"
end

begin 'platform: Git Bash, MSYS2 and Cygwin hand every argument and the exit code to unilens.exe next to the script'
mkdir -p "$c/plugin/bin"
cp -R "$T/plugins/p010/.claude-plugin" "$c/plugin/"
cp "$launcher" "$c/plugin/bin/unilens"
chmod 755 "$c/plugin/bin/unilens"
cat > "$c/plugin/bin/unilens.exe" << 'EOF'
#!/bin/sh
printf 'unilens.exe\n'
for argument in "$@"; do
    printf '<%s>\n' "$argument"
done
exit 3
EOF
chmod 755 "$c/plugin/bin/unilens.exe"
plugin=$c/plugin
printf 'unilens.exe\n<version>\n<{"name": "a b", "q": "x\\"y"}>\n<>\n<--project>\n</c/Users/x y>\n' > "$c/expected"
for system in mingw msys cygwin; do
    lpath=$T/shim/$system:$std_path
    run L version '{"name": "a b", "q": "x\"y"}' '' --project '/c/Users/x y' < /dev/null > "$c/$system.out" 2> "$c/$system.err"
    check "$system: the exit code of unilens.exe" is "$status" 3
    check "$system: every argument as given" cmp -s "$c/expected" "$c/$system.out"
    check "$system: nothing on stderr" is "$(cat "$c/$system.err")" ''
    run L < /dev/null > "$c/$system-usage.out" 2>&1
    check "$system: no arguments still give the usage" is "$status:$(cut -c 1-14 "$c/$system-usage.out")" '0:usage: unilens'
done
relative() (
    cd "$c/plugin/bin" && env -i PATH="$T/shim/mingw:$std_path" "$shell" unilens relative
)
run relative < /dev/null > "$c/relative.out" 2>&1
check 'started as a relative path too' is "$status:$(cat "$c/relative.out")" "3:unilens.exe
<relative>"
# A Windows path separates its folders with backslashes: here a file named 'a\b\unilens' beside a folder named 'a\b'.
mkdir -p "$c/a\\b"
cp "$c/plugin/bin/unilens" "$c/a\\b\\unilens"
cp "$c/plugin/bin/unilens.exe" "$c/a\\b/unilens.exe"
run env -i PATH="$T/shim/mingw:$std_path" "$shell" "$c/a\\b\\unilens" backslashes < /dev/null > "$c/backslashes.out" 2>&1
check 'started by a path with backslashes' is "$status:$(cat "$c/backslashes.out")" "3:unilens.exe
<backslashes>"
# bash, unlike dash, also looks for a script operand on PATH, and then leaves $0 the bare name.
searched() (
    cd "$c" && env -i PATH="$c/plugin/bin:$T/shim/mingw:$std_path" "$shell" unilens searched
)
# The expansion is for the shell under test, not for this script.
# shellcheck disable=SC2016
if "$shell" -c '[ -n "${BASH_VERSION:-}" ]' 2> /dev/null; then
    run searched < /dev/null > "$c/searched.out" 2>&1
    check 'started as a script that the shell found on PATH' is "$status:$(cat "$c/searched.out")" "3:unilens.exe
<searched>"
fi
check 'no request' no_gets
check 'no data folder' absent "$data"
end

begin 'platform: detection from uname, Rosetta and UNILENS_RID'
platform() {
    run L launcher > "$c/platform.out" 2>&1
    sed -n 's/^platform: \([^ ]*\).*/\1/p' "$c/platform.out"
}
lpath=$T/shim/darwin-arm64:$std_path
check 'Darwin arm64' is "$(platform)" osx-arm64
lpath=$T/shim/darwin-x64:$std_path
check "Darwin x86_64 (hw.optional.arm64 of this computer: $rosetta_rid)" is "$(platform)" "$rosetta_rid"
lpath=$T/shim/linux-x64:$std_path
check 'Linux x86_64' is "$(platform)" "$linux_x64_rid"
lpath=$T/shim/linux-arm64:$std_path
check 'Linux aarch64' is "$(platform)" "$linux_arm64_rid"
lpath=$T/shim/linux-x64:$T/shim/glibc:$T/shim/musl-ldd:$std_path
check 'Linux with glibc, also with musl installed' is "$(platform)" linux-x64
lpath=$T/shim/linux-x64:$T/shim/no-glibc:$T/shim/musl-ldd:$std_path
check 'Linux with musl' is "$(platform)" linux-musl-x64
lpath=$T/shim/linux-arm32:$std_path
check 'Linux armv7l has none' is "$(platform)" none
lpath=$std_path
check 'this computer' is "$(platform)" "$rid"
extra=UNILENS_RID=osx-x64
check 'UNILENS_RID wins' is "$(platform)" osx-x64
extra=UNILENS_RID=linux-musl-x64
run L version > "$c/musl.out" 2> "$c/musl.err"
check 'a platform the release lacks fails' has "$c/musl.err" 'release v0.1.0 has no build for linux-musl-x64'
mcp musl "$init" "$call"
check 'the stand-in proposes a build of their own, not another try' has "$c/musl.sum" \
    "A build of one's own runs instead: \`UNILENS_RID=linux-musl-x64 scripts/install.sh\` in the Unilens repository makes one."
check 'in workspace_status too' has "$c/musl.sum" 'text 3 Unilens 0.1.0 could not be installed'
check 'without another try' lacks "$c/musl.sum" 'launcher fetch'
end

# --- unilens launcher (test plan 13) ---------------------------------------------------------------------------------

begin 'launcher: diagnostics for every state, without starting a download'
run L launcher > "$c/none.out" 2>&1
check 'exit 0' is "$status" 0
check 'version and root' has "$c/none.out" "plugin: Unilens 0.1.0 in $T/plugins/p010"
check 'platform' has "$c/none.out" "platform: $rid ($label)"
check 'no executable' has "$c/none.out" 'source: none'
check 'release URL' has "$c/none.out" "release: $server/v0.1.0/$asset"
check 'data folder' has "$c/none.out" "data: $data"
check 'not downloaded' has "$c/none.out" 'state: not downloaded'
check 'what to do' has "$c/none.out" "problem: Unilens 0.1.0 has not been downloaded yet; \`unilens launcher fetch\` downloads it"
run L launcher which > "$c/which.out" 2>&1
check 'launcher which is the same' is "$(cat "$c/which.out")" "$(cat "$c/none.out")"
check 'no request' no_gets
check 'no data folder' absent "$data"
url=$server/badsum
run L launcher fetch > "$c/fetch-bad.out" 2> "$c/fetch-bad.err"
check 'launcher fetch of a bad release exits 1' is "$status" 1
run L launcher > "$c/failed.out" 2>&1
check 'failed state' has "$c/failed.out" 'state: failed '
check 'with the reason' has "$c/failed.out" ' ago: the download did not match the SHA-256 published with release v0.1.0'
url=$server
run L launcher fetch > "$c/fetch.out" 2> "$c/fetch.err"
check 'launcher fetch exits 0' is "$status" 0
check 'and says where' has "$c/fetch.out" "Unilens 0.1.0 is installed in $data/builds/unilens-0.1.0-$rid"
run L launcher > "$c/installed.out" 2>&1
check 'installed state' has "$c/installed.out" 'state: installed'
check 'release build' has "$c/installed.out" 'source: release build'
check 'its path' has "$c/installed.out" "executable: $data/builds/unilens-0.1.0-$rid/unilens"
run L launcher fetch > /dev/null 2>&1
check 'launcher fetch of an installed build exits 0' is "$status" 0
run L launcher frobnicate > /dev/null 2>&1
check 'an unknown launcher command exits 2' is "$status" 2
end

begin 'launcher: the release URL comes from plugin.json repository, else there is no release build'
plugin=$T/plugins/github
url=
run L launcher > "$c/github.out" 2>&1
check 'repository gives the GitHub release URL' has "$c/github.out" \
    "release: https://github.com/Aleshmandr/unilens/releases/download/v0.1.0/$asset"
plugin=$T/plugins/p010
run L launcher > "$c/norepo.out" 2>&1
check 'no repository: release none' has "$c/norepo.out" 'release: none'
check 'and the problem' has "$c/norepo.out" 'problem: this plugin copy (version 0.1.0) has no release build'
mcp norepo "$init"
check 'the stand-in says so' has "$c/norepo.sum" 'this plugin copy (version 0.1.0) has no release build'
run L launcher fetch > /dev/null 2>&1
check 'launcher fetch exits 2' is "$status" 2
check 'no request' no_gets
end

printf '%s: %s passed, %s failed (%s)\n' "$shell" "$passes" "$failures" "$rid"
if [ "$failures" -ne 0 ]; then
    exit 1
fi
