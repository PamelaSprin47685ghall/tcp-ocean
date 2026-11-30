#!/bin/bash
# Fast verification: choose exactly the test projects a change can break,
# build them once, run them (in parallel by default), and optionally rank the
# slowest individual tests.
#
# Usage:
#   ./verify.sh                 # only the test projects affected by changed files
#   ./verify.sh --all           # every test project + the python e2e guards
#   ./verify.sh --serial        # run test projects one after another
#   ./verify.sh --slowest [N]   # also print the N slowest tests (default 15)
#   ./verify.sh --all --slowest 20
#
# Affected-project selection is derived from the MSBuild graph, not from a
# hand-maintained path table. A test project is affected when a changed file is
# one of its <Compile>/<None> inputs, or when it lives under a src/ project
# directory in the test project's transitive <ProjectReference> closure. Adding
# a source file, a project reference, or a test project therefore needs no edit.

set -uo pipefail

cd "$(dirname "$0")" || exit 1
ROOT="$(pwd)"

RED='\033[0;31m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'; NC='\033[0m'

RUN_ALL=false
SERIAL=false
SLOWEST_N=0

usage() {
    sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --all)       RUN_ALL=true; shift ;;
        --serial)    SERIAL=true; shift ;;
        --slowest)   SLOWEST_N="${2:-15}"; shift; [[ $# -gt 0 ]] && shift ;;
        --slowest=*) SLOWEST_N="${1#*=}"; shift ;;
        -h|--help)   usage; exit 0 ;;
        *)           echo -e "${RED}unknown argument: $1${NC}" >&2; usage >&2; exit 2 ;;
    esac
done

echo -e "${GREEN}=== TBT Fast Verification ===${NC}"

# ---------------------------------------------------------------- discovery
# Every project under tests/ that opts into the Microsoft.Testing.Platform
# runner is a test project. This includes the Probe projects, which are not in
# the solution file and must be built directly.
TEST_PROJS=()
while IFS= read -r p; do
    [[ -z "$p" ]] && continue
    if grep -q 'UseMicrosoftTestingPlatformRunner' "$p"; then
        TEST_PROJS+=("$p")
    fi
done < <(find tests -mindepth 2 -maxdepth 2 -name '*.fsproj' | sort)
if [[ ${#TEST_PROJS[@]} -eq 0 ]]; then
    echo -e "${RED}no test projects found under tests/${NC}" >&2
    exit 1
fi

# proj_dep_dirs PROJ_FSPROJ -> prints the absolute directories of every project
# in PROJ_FSPROJ's transitive ProjectReference closure (including itself).
proj_dep_dirs() {
    local start="$1"
    declare -A seen=()
    local queue=("$start") out=()
    while [[ ${#queue[@]} -gt 0 ]]; do
        local proj="${queue[0]}"; queue=("${queue[@]:1}")
        local dir; dir="$(cd "$(dirname "$proj")" && pwd)" || continue
        [[ -n "${seen[$dir]:-}" ]] && continue
        seen[$dir]=1; out+=("$dir")
        local ref
        while IFS= read -r ref; do
            [[ -z "$ref" ]] && continue
            queue+=("$(realpath -m "$dir/$ref")")
        done < <(grep -oP '(?<=<ProjectReference Include=")[^"]+' "$proj" 2>/dev/null || true)
    done
    printf '%s\n' "${out[@]}"
}

# proj_input_files PROJ_FSPROJ -> prints absolute paths of the files a project
# compiles or copies in (its <Compile> and <None> items, with globs expanded).
# A change to one of these inputs affects exactly this project.
proj_input_files() {
    local proj="$1"
    local dir; dir="$(cd "$(dirname "$proj")" && pwd)" || return 0
    local pat abs m
    while IFS= read -r pat; do
        [[ -z "$pat" ]] && continue
        abs="$dir/$pat"
        if [[ "$abs" == *'*'* || "$abs" == *'?'* ]]; then
            while IFS= read -r m; do
                [[ -n "$m" ]] && realpath -m "$m"
            done < <(compgen -G "$abs" || true)
        else
            realpath -m "$abs"
        fi
    done < <(
        { grep -oP '(?<=<Compile Include=")[^"]+' "$proj" 2>/dev/null
          grep -oP '(?<=<None Include=")[^"]+' "$proj" 2>/dev/null
        } || true
    )
}

# ------------------------------------------------------------ changed files
CHANGED_FILES=()
if git rev-parse --git-dir > /dev/null 2>&1; then
    while IFS= read -r f; do
        [[ -n "$f" ]] && CHANGED_FILES+=("$(realpath -m "$f")")
    done < <(
        { git diff --name-only HEAD 2>/dev/null
          git diff --name-only --cached 2>/dev/null
          git ls-files -o --exclude-standard 2>/dev/null
        } | sort -u
    )
    echo "Changed files: ${#CHANGED_FILES[@]}"
    if [[ ${#CHANGED_FILES[@]} -gt 0 && ${#CHANGED_FILES[@]} -le 40 ]]; then
        printf '  %s\n' "${CHANGED_FILES[@]#$ROOT/}"
    fi
else
    echo -e "${YELLOW}Not a git repository, running all tests${NC}"
    RUN_ALL=true
fi

# ------------------------------------------------------------ selection
SELECTED=()
if [[ "$RUN_ALL" == true || ${#CHANGED_FILES[@]} -eq 0 ]]; then
    [[ "$RUN_ALL" == false ]] && echo -e "${YELLOW}No changed files detected, running all tests${NC}"
    SELECTED=("${TEST_PROJS[@]}")
else
    for proj in "${TEST_PROJS[@]}"; do
        proj_abs="$(realpath -m "$proj")"
        deps="$(proj_dep_dirs "$proj_abs")"
        inputs="$(proj_input_files "$proj_abs")"
        hit=false
        for cf in "${CHANGED_FILES[@]}"; do
            # A changed input file (compiled or copied in) affects exactly the
            # project that lists it.
            if printf '%s\n' "$inputs" | grep -qxF -- "$cf"; then
                hit=true; break
            fi
            # A changed product source under src/ affects every test project
            # whose transitive ProjectReference closure contains that project.
            # Only src/ dependencies use this rule: test files are matched
            # precisely by the input list above, never by directory prefix.
            while IFS= read -r d; do
                [[ -z "$d" ]] && continue
                case "$d" in
                    "$ROOT"/src/*)
                        case "$cf" in "$d"/*) hit=true; break ;; esac
                        ;;
                esac
            done <<< "$deps"
            [[ "$hit" == true ]] && break
        done
        [[ "$hit" == true ]] && SELECTED+=("$proj")
    done
    if [[ ${#SELECTED[@]} -eq 0 ]]; then
        echo -e "${YELLOW}No test project depends on the changed files, running all tests as a safety net${NC}"
        SELECTED=("${TEST_PROJS[@]}")
    fi
fi

echo "Test projects to run:"
printf '  %s\n' "${SELECTED[@]}"

# ------------------------------------------------------------------- build
echo -e "\n${GREEN}Building ${#SELECTED[@]} project(s) (serial, once each)${NC}"
BUILD_FAILED=()
for proj in "${SELECTED[@]}"; do
    start=$(date +%s)
    if timeout 300s dotnet build "$proj" -c Release --nologo -v:q; then
        echo -e "  ${GREEN}built $proj ($(($(date +%s) - start))s)${NC}"
    else
        echo -e "  ${RED}build failed: $proj${NC}"
        BUILD_FAILED+=("$proj")
    fi
done
if [[ ${#BUILD_FAILED[@]} -gt 0 ]]; then
    echo -e "\n${RED}=== Build failed ===${NC}"
    printf '  %s\n' "${BUILD_FAILED[@]}"
    exit 1
fi

# -------------------------------------------------------------------- test
TRX_DIR="$(mktemp -d /tmp/tbt-verify-trx.XXXXXX)"
TEST_FAILED=()
TRX_FILES=()

# Detect the TRX extension once, after the build, so --slowest can never turn a
# passing test run into a failing one: an unsupported flag is skipped, not fatal.
# Probe the test binary itself: `dotnet test -- --help` does not forward to the MTP
# runner, so only the built executable reports its own option set.
USE_TRX=false
if [[ "$SLOWEST_N" -gt 0 ]]; then
    probe_log="$(mktemp /tmp/tbt-verify-probe.XXXXXX)"
    probe_bin="$(dotnet msbuild "${SELECTED[0]}" -getProperty:TargetPath -p:Configuration=Release 2>/dev/null | tail -1)"
    if [[ -n "$probe_bin" && -f "$probe_bin" ]] \
        && timeout 60s dotnet "$probe_bin" --help >"$probe_log" 2>&1 \
        && grep -q -- '--report-xunit-trx' "$probe_log"; then
        USE_TRX=true
    else
        echo -e "${YELLOW}TRX reporting unavailable on this runner; --slowest skipped${NC}"
    fi
    rm -f "$probe_log"
fi

slug_of() { echo "$1" | tr '/' '_'; }

# run_test PROJ RCFILE -> runs one project's tests, writes its exit code to
# RCFILE, and prints its log path. The exit code is the only source of truth;
# no log-text guessing.
run_test() {
    local proj="$1" rcfile="$2" slug log
    slug="$(slug_of "$proj")"
    log="/tmp/tbt-verify-$slug.log"
    local args=(-c Release --no-build --nologo)
    if [[ "$USE_TRX" == true ]]; then
        args+=(-- --results-directory "$TRX_DIR" --report-xunit-trx "--report-xunit-trx-filename" "$slug.trx")
    fi
    timeout 120s dotnet test "$proj" "${args[@]}" >"$log" 2>&1
    echo $? > "$rcfile"
    echo "$log"
}

declare -A RC_OF=()
for proj in "${SELECTED[@]}"; do
    RC_OF[$proj]="/tmp/tbt-verify-$(slug_of "$proj").rc"
    rm -f "${RC_OF[$proj]}"
done

echo -e "\n${GREEN}Running tests${NC}"
if [[ "$SERIAL" == true || ${#SELECTED[@]} -eq 1 ]]; then
    for proj in "${SELECTED[@]}"; do
        run_test "$proj" "${RC_OF[$proj]}" > /dev/null
    done
else
    for proj in "${SELECTED[@]}"; do
        run_test "$proj" "${RC_OF[$proj]}" > /dev/null &
    done
    wait
fi

for proj in "${SELECTED[@]}"; do
    rc="$(cat "${RC_OF[$proj]}" 2>/dev/null || echo 1)"
    rc="${rc:-1}"
    log="/tmp/tbt-verify-$(slug_of "$proj").log"
    if [[ "$rc" == "0" ]]; then
        echo -e "  ${GREEN}✓ $proj${NC}"
    else
        echo -e "  ${RED}✗ $proj (exit $rc)${NC}"
        TEST_FAILED+=("$proj")
        tail -25 "$log" 2>/dev/null | sed 's/^/    /'
    fi
    trx="$TRX_DIR/$(slug_of "$proj").trx"
    [[ -f "$trx" ]] && TRX_FILES+=("$trx")
done


# --------------------------------------------------------- slowest ranking
# If the runner ignored the requested absolute filename and dropped TRX files
# in the repo root, pick those up so --slowest still reports.
if [[ "$USE_TRX" == true && ${#TRX_FILES[@]} -eq 0 ]]; then
    shopt -s nullglob
    for f in "$ROOT"/*.trx; do TRX_FILES+=("$f"); done
    shopt -u nullglob
fi

if [[ "$SLOWEST_N" -gt 0 && ${#TRX_FILES[@]} -gt 0 ]]; then
    echo -e "\n${GREEN}Slowest $SLOWEST_N tests${NC}"
    for trx in "${TRX_FILES[@]}"; do
        [[ -f "$trx" ]] || continue
        awk '
            /<UnitTestResult / {
                name=""; dur=""
                if (match($0, /testName="[^"]*"/)) name=substr($0, RSTART+10, RLENGTH-11)
                if (match($0, /duration="[^"]*"/)) dur=substr($0, RSTART+10, RLENGTH-11)
                if (name != "" && dur != "") print dur "\t" name
            }' "$trx"
    done | sort -r | head -n "$SLOWEST_N" | \
        awk -F'\t' '{
            split($1, t, ":")
            printf "  %7.2fs  %s\n", t[1]*3600 + t[2]*60 + t[3], $2
        }'
fi

# ------------------------------------------------------------- python guards
if [[ "$RUN_ALL" == true ]]; then
    if command -v python3 > /dev/null 2>&1; then
        echo -e "\n${GREEN}Python e2e guards${NC}"
        for guard in tests/e2e/test_tb_guard.py tests/e2e/test_echo.py; do
            if timeout 120s python3 "$guard" > "/tmp/tbt-guard-$(basename "$guard").log" 2>&1; then
                echo -e "  ${GREEN}✓ $guard${NC}"
            else
                echo -e "  ${RED}✗ $guard${NC}"
                TEST_FAILED+=("$guard")
                tail -20 "/tmp/tbt-guard-$(basename "$guard").log" | sed 's/^/    /'
            fi
        done
    else
        echo -e "${YELLOW}python3 not found, skipping e2e guards${NC}"
    fi
fi

# -------------------------------------------------------------------- summary
echo -e "\n${GREEN}=== Verification Summary ===${NC}"
if [[ ${#TEST_FAILED[@]} -eq 0 ]]; then
    echo -e "${GREEN}All tests passed!${NC}"
    rm -rf "$TRX_DIR"
else
    echo -e "${RED}Failed:${NC}"
    printf '  %s\n' "${TEST_FAILED[@]}"
    echo "Logs kept in /tmp/tbt-verify-*.log ; trx in $TRX_DIR"
    echo "If these look like timing flakes under load, re-run with --serial."
    exit 1
fi
