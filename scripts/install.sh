#!/usr/bin/env bash
# Builds Unilens from this source tree and installs it for the current user.
#
# The build is self-contained (it carries its own .NET runtime), so the installed `unilens` runs without a
# system-wide .NET and without DOTNET_ROOT. Building needs the .NET SDK that global.json names.
#
#   scripts/install.sh                         install into ~/.unilens/bin
#   UNILENS_INSTALL_DIR=/opt/unilens scripts/install.sh
#   UNILENS_RID=linux-musl-x64 scripts/install.sh   another runtime identifier than the detected one
#
# The install folder is replaced as a whole on every install, so it must be a folder of its own: the script refuses a
# folder that is not empty and was not made by it. To put `unilens` on PATH, link it into a PATH folder instead of
# installing there.
#
# Afterwards it prints how to connect Unilens to Claude Code (the plugin in plugin/, or a registration by hand); it
# never changes the Claude Code configuration itself.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
install_dir="${UNILENS_INSTALL_DIR:-$HOME/.unilens/bin}"
install_dir="${install_dir%/}"
marker=".unilens-install"

fail() {
    echo "install.sh: $*" >&2
    exit 1
}

detect_rid() {
    local os arch
    case "$(uname -s)" in
        Darwin) os=osx ;;
        Linux) os=linux ;;
        *) fail "unsupported operating system $(uname -s); set UNILENS_RID" ;;
    esac
    case "$(uname -m)" in
        arm64 | aarch64) arch=arm64 ;;
        x86_64 | amd64) arch=x64 ;;
        *) fail "unsupported processor $(uname -m); set UNILENS_RID" ;;
    esac
    echo "$os-$arch"
}

# Whether a folder may be replaced: missing, empty, marked by an earlier install, or an install from before the marker
# (the unilens executable next to its analyzers folder).
owned_by_unilens() {
    [ ! -e "$1" ] && return 0
    [ -d "$1" ] || return 1
    [ -z "$(ls -A "$1")" ] && return 0
    [ -e "$1/$marker" ] && return 0
    [ -x "$1/unilens" ] && [ -d "$1/analyzers" ]
}

[ -n "$install_dir" ] || fail "UNILENS_INSTALL_DIR is empty"
owned_by_unilens "$install_dir" ||
    fail "$install_dir is not empty and was not made by this installer; the install folder is replaced as a whole, so choose a folder of its own (for example $install_dir/unilens) and link the executable into a PATH folder"
owned_by_unilens "$install_dir.old" ||
    fail "$install_dir.old exists and was not made by this installer; move it away first"

command -v dotnet > /dev/null || fail "the .NET SDK is needed to build Unilens (dotnet was not found on PATH)"

rid="${UNILENS_RID:-$(detect_rid)}"
staging="$(mktemp -d "${TMPDIR:-/tmp}/unilens-install.XXXXXX")"
trap 'rm -rf "$staging"' EXIT

echo "Publishing Unilens (Release, self-contained, $rid)..."
dotnet publish "$repo/src/Unilens/Unilens.csproj" \
    --configuration Release \
    --runtime "$rid" \
    --self-contained true \
    --output "$staging/bin" \
    --nologo \
    --verbosity quiet

[ -x "$staging/bin/unilens" ] || fail "the publish produced no unilens executable"
compgen -G "$staging/bin/analyzers/*.dll" > /dev/null || fail "the bundled analyzers folder is missing from the publish"
version="$("$staging/bin/unilens" version)"

# Running daemons were started from the old files: stop them all before the files change under them. The next
# MCP client or hook call starts a daemon of the new version.
if [ -x "$install_dir/unilens" ]; then
    echo "Stopping the daemons of the installed Unilens $("$install_dir/unilens" version 2> /dev/null || echo '(unknown version)')..."
    "$staging/bin/unilens" stop --all || true
fi

mkdir -p "$(dirname "$install_dir")"
rm -rf "$install_dir.old"
if [ -e "$install_dir" ]; then
    mv "$install_dir" "$install_dir.old"
fi
mkdir -p "$install_dir"
cp -R "$staging/bin/." "$install_dir/"
touch "$install_dir/$marker"
rm -rf "$install_dir.old"

analyzer_count="$(find "$install_dir/analyzers" -name '*.dll' | wc -l | tr -d ' ')"
echo "Installed Unilens $version to $install_dir ($analyzer_count bundled analyzer assemblies in $install_dir/analyzers)."
default_install_dir="$HOME/.unilens/bin"
claude_dir="${CLAUDE_CONFIG_DIR:-$HOME/.claude}"
claude_json="${CLAUDE_CONFIG_DIR:-$HOME}/.claude.json"

cat << EOF

Next, connect it to Claude Code. Recommended: the Claude Code plugin in plugin/. Installed once for your user, it
works in every Unity project with nothing to set up per project: the MCP server, compiler diagnostics after each
edit, and a skill that tells Claude when to use which tool. Outside Unity projects it stays idle.

  claude plugin marketplace add "$repo"
  claude plugin install unilens@unilens --scope user

Then start a new Claude Code session, or run /reload-plugins in an open one. The plugin is loaded from this
checkout, so pulling a new version and running this script again updates both. If the plugin is already installed,
for example from GitHub, leave the two commands out: it runs this build before any release build.
EOF

if [ "$install_dir" != "$default_install_dir" ]; then
    cat << EOF

The plugin looks for $default_install_dir/unilens. For this install folder, set UNILENS_BIN=$install_dir/unilens
in the environment of Claude Code, for example in the "env" object of $claude_dir/settings.json.
EOF
fi

# A registration made by hand would run next to the plugin's: two servers, and the hook twice.
manual=""
if [ -f "$claude_json" ] && grep -q '"unilens"[[:space:]]*:[[:space:]]*{' "$claude_json"; then
    manual="$manual
  - an MCP server \"unilens\" in $claude_json: claude mcp remove unilens --scope user
    (or --scope local or project, where it was added)"
fi
# The hook's subcommand alone: its path may be quoted, or given in exec form with "args".
if [ -f "$claude_dir/settings.json" ] && grep -q 'claude-post-tool-use' "$claude_dir/settings.json"; then
    manual="$manual
  - a PostToolUse hook that runs 'unilens hook claude-post-tool-use' in $claude_dir/settings.json: delete that entry"
fi
if [ -n "$manual" ]; then
    cat << EOF

Your Claude Code configuration has a Unilens registration made by hand. Remove it before installing the plugin,
or Unilens starts twice and the hook runs twice:$manual
EOF
fi

cat << EOF

Alternative for clients without plugins, not to be combined with the plugin: register the server for your user,

  claude mcp add --transport stdio --scope user unilens -- "$install_dir/unilens" mcp

and, for diagnostics after each edit, add this hook to $claude_dir/settings.json (merge it into an existing
"hooks" object):

  {
    "hooks": {
      "PostToolUse": [
        {
          "matcher": "Edit|Write|MultiEdit",
          "hooks": [
            { "type": "command", "command": "\"$install_dir/unilens\" hook claude-post-tool-use", "timeout": 30 }
          ]
        }
      ]
    }
  }

Other MCP clients start "$install_dir/unilens" mcp in the Unity project folder (or a folder with one Unity project
below it).
EOF
