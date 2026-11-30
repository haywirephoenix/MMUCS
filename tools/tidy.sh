#!/usr/bin/env bash
# Applies the IDE suggestions listed in .editorconfig to C# files: the ones given, or with none
# the ones changed since HEAD (and new ones). --check reports instead of changing.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"

STYLE=(IDE0028 IDE0300 IDE0301 IDE0303 IDE0304 IDE0305 IDE0090 IDE0017 IDE0031 IDE1005 IDE0270 IDE0062 IDE0039 IDE0044 IDE0042)
ANALYZERS=(CA1510 CA1512 CA1816)

# For the Claude Code hooks: --record notes the C# file a tool call wrote (hook JSON on stdin),
# --pending tidies the noted files once, at the end of Claude's turn.
pending="$(git rev-parse --git-dir)/tidy-pending"
case "${1:-}" in
    --record) jq -r '.tool_input.file_path // empty' | grep -E '\.cs$' >> "$pending" || true; exit 0 ;;
    --pending) [[ -s "$pending" ]] || exit 0
               mv "$pending" "$pending.run"; mapfile -t noted < <(sort -u "$pending.run"); rm -f "$pending.run"
               set -- "${noted[@]}" ;;
esac

check=()
[[ "${1:-}" == --check ]] && { check=(--verify-no-changes); shift; }

if (( $# )); then files=("$@")
else mapfile -t files < <({ git diff --name-only HEAD; git ls-files --others --exclude-standard; } | grep -E '\.cs$' | sort -u)
fi
existing=(); for f in "${files[@]}"; do f=$(realpath --relative-to=. "$f"); [[ -f "$f" && "$f" == *.cs ]] && existing+=("$f"); done
(( ${#existing[@]} )) || exit 0

status=0
run() { # $1 project, rest files
    local project=$1; shift
    dotnet format style "$project" --no-restore --severity info --diagnostics "${STYLE[@]}" --include "$@" "${check[@]}" || status=$?
    dotnet format analyzers "$project" --no-restore --severity info --diagnostics "${ANALYZERS[@]}" --include "$@" "${check[@]}" || status=$?
}
sln=(); tools=()
for f in "${existing[@]}"; do [[ "$f" == tools/mprobe/* ]] && tools+=("$f") || sln+=("$f"); done
if (( ${#sln[@]} )); then run MMUCS.sln "${sln[@]}"; fi
if (( ${#tools[@]} )); then run tools/mprobe/mprobe.csproj "${tools[@]}"; fi
exit $status
