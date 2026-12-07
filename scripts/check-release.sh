#!/bin/sh
# Checks that a release can be made from this commit, and writes its release notes.
#
#   scripts/check-release.sh                         versions and repository, on every push
#   scripts/check-release.sh v1.2.3                  also the tag, its CHANGELOG.md section and its place after master
#   scripts/check-release.sh [v1.2.3] --notes FILE   also writes the release notes: that section, or [Unreleased]
#                                                    without a tag (a dry run), and how to install and verify
#
# <Version> in Directory.Build.props and version in plugin/.claude-plugin/plugin.json must be the same X.Y.Z (no
# pre-release suffix: the daemon orders suffixes as plain text). plugin.json's repository is where the launcher
# downloads releases from; in GitHub Actions it must be the repository the workflow runs in.
#
# On success it prints version=X.Y.Z on standard output, for $GITHUB_OUTPUT. Each problem is one ::error:: line on
# standard error, and the exit code is then 1.
set -eu

repo=$(cd "$(dirname "$0")/.." && pwd)
tag=
notes=
failed=

usage() {
    echo "usage: scripts/check-release.sh [vX.Y.Z] [--notes FILE]" >&2
    exit 2
}

error() {
    echo "::error::$*" >&2
    failed=1
}

json_string() {
    sed -n 's/^[[:space:]]*"'"$1"'"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$repo/plugin/.claude-plugin/plugin.json" |
        head -n 1
}

lower() {
    printf '%s' "$1" | tr '[:upper:]' '[:lower:]'
}

# The lines of a CHANGELOG.md section after its heading, up to the next "## [" heading.
section() {
    awk -v heading="$1" 'index($0, "## [") == 1 { if (found) exit; found = index($0, heading) == 1; next } found' \
        "$repo/CHANGELOG.md"
}

while [ $# -gt 0 ]; do
    case $1 in
        --notes)
            if [ $# -lt 2 ] || [ -z "$2" ]; then
                usage
            fi
            notes=$2
            shift 2
            ;;
        -*)
            usage
            ;;
        *)
            [ -z "$tag" ] || usage
            tag=$1
            shift
            ;;
    esac
done

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/Directory.Build.props" | head -n 1)
plugin_version=$(json_string version)
repository=$(json_string repository)

if ! printf '%s\n' "$version" | grep -E -q '^[0-9]+\.[0-9]+\.[0-9]+$'; then
    error "<Version> in Directory.Build.props is '$version'; a release version is X.Y.Z without a suffix"
fi
if [ "$plugin_version" != "$version" ]; then
    error "version in plugin/.claude-plugin/plugin.json is '$plugin_version', but <Version> in Directory.Build.props is '$version'"
fi
if ! printf '%s\n' "$repository" | grep -E -q '^https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$'; then
    error "repository in plugin/.claude-plugin/plugin.json is '$repository', not https://github.com/OWNER/NAME"
elif [ -n "${GITHUB_REPOSITORY:-}" ] && [ "$(lower "$repository")" != "$(lower "https://github.com/$GITHUB_REPOSITORY")" ]; then
    error "repository in plugin/.claude-plugin/plugin.json is $repository, but this is https://github.com/$GITHUB_REPOSITORY"
fi

if [ -n "$tag" ]; then
    if [ "$tag" != "v$version" ]; then
        error "the tag is $tag, but <Version> in Directory.Build.props is $version"
    fi
    pattern=$(printf '%s' "$version" | sed 's/[].[\\*^$]/\\&/g')
    if ! grep -E -q "^## \[$pattern\] - [0-9]{4}-[0-9]{2}-[0-9]{2}\$" "$repo/CHANGELOG.md"; then
        error "CHANGELOG.md has no heading '## [$version] - YYYY-MM-DD'"
    elif ! section "## [$version]" | grep -q '[^[:space:]]'; then
        error "the section of $version in CHANGELOG.md is empty"
    fi
    # master on GitHub moves to the tag only after a green release, so the tag must be able to fast-forward it.
    if git -C "$repo" rev-parse --verify --quiet refs/remotes/origin/master > /dev/null 2>&1 &&
        ! git -C "$repo" merge-base --is-ancestor refs/remotes/origin/master HEAD; then
        error "HEAD does not contain origin/master, so master could not fast-forward to $tag"
    fi
fi

if [ -n "$failed" ]; then
    exit 1
fi

if [ -n "$notes" ]; then
    if [ -n "$tag" ]; then
        heading="## [$version]"
    else
        heading="## [Unreleased]"
    fi
    slug=${repository#https://github.com/}
    {
        # Without the blank lines around the section.
        section "$heading" | awk 'NF { while (blank > 0) { print ""; blank-- } started = 1; print; next } started { blank++ }'
        cat << EOF

---

Install the Claude Code plugin; it downloads the build for your platform on first use:

\`\`\`sh
claude plugin marketplace add $slug
claude plugin install unilens@unilens --scope user
\`\`\`

The Windows builds are not signed: Windows does not run them while Smart App Control is on.

Check that an archive is the one this release published: \`unilens-$version-<platform>.tar.gz\` for macOS and Linux,
\`unilens-$version-<platform>.zip\` for Windows (\`win-x64\` or \`win-arm64\`):

\`\`\`sh
gh release verify-asset v$version unilens-$version-<platform>.tar.gz -R $slug
gh release verify-asset v$version unilens-$version-<platform>.zip -R $slug
\`\`\`
EOF
    } > "$notes"
fi

echo "version=$version"
