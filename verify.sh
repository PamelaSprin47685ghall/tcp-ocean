#!/bin/bash
# Fast verification script - runs targeted tests based on changed files
# Usage: ./verify.sh [--all]
#   --all: run all tests (default: only affected tests)

set -e

cd "$(dirname "$0")"

# Colors for output
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
NC='\033[0m' # No Color

echo -e "${GREEN}=== TBT Fast Verification ===${NC}"

# Check if we should run all tests
RUN_ALL=false
if [[ "$1" == "--all" ]]; then
    RUN_ALL=true
    echo "Running all tests (--all flag)"
fi

# Get changed files since last commit
if git rev-parse --git-dir > /dev/null 2>&1; then
    CHANGED_FILES=$(git diff --name-only HEAD~1 2>/dev/null || git diff --name-only --cached 2>/dev/null || echo "")
    echo "Changed files:"
    echo "$CHANGED_FILES" | sed 's/^/  /'
else
    echo "Not a git repository, running all tests"
    RUN_ALL=true
fi

# Determine which test projects to run
TEST_PROJECTS=()

if [ "$RUN_ALL" = true ]; then
    TEST_PROJECTS=("tests/Tbt.Tests" "tests/Tbt.Session.Tests")
else
    # Analyze changed files
    while IFS= read -r file; do
        case "$file" in
            src/Tbt.Session/*)
                [[ ! " ${TEST_PROJECTS[@]} " =~ " tests/Tbt.Session.Tests " ]] && TEST_PROJECTS+=("tests/Tbt.Session.Tests")
                ;;
            src/Tbt.Carrier/*|src/Tbt.Codec/*|src/Tbt.Wire/*|src/Tbt.Crypto/*)
                [[ ! " ${TEST_PROJECTS[@]} " =~ " tests/Tbt.Tests " ]] && TEST_PROJECTS+=("tests/Tbt.Tests")
                ;;
            src/Tbt.Contracts/*)
                [[ ! " ${TEST_PROJECTS[@]} " =~ " tests/Tbt.Tests " ]] && TEST_PROJECTS+=("tests/Tbt.Tests")
                [[ ! " ${TEST_PROJECTS[@]} " =~ " tests/Tbt.Session.Tests " ]] && TEST_PROJECTS+=("tests/Tbt.Session.Tests")
                ;;
        esac
    done <<< "$CHANGED_FILES"
    
    # If no specific mapping found, run all tests
    if [ ${#TEST_PROJECTS[@]} -eq 0 ]; then
        echo -e "${YELLOW}No specific test mapping found for changed files, running all tests${NC}"
        TEST_PROJECTS=("tests/Tbt.Tests" "tests/Tbt.Session.Tests")
    fi
fi

echo "Test projects to run: ${TEST_PROJECTS[@]}"

# Build and test each project
FAILED_PROJECTS=()
TOTAL_TIME=0

for proj in "${TEST_PROJECTS[@]}"; do
    echo -e "\n${GREEN}Testing $proj...${NC}"
    
    # Build project first (incremental)
    build_start=$(date +%s)
    if ! timeout 60s dotnet build "$proj" -c Release --no-restore --nologo -v:q; then
        echo -e "${RED}Build failed for $proj${NC}"
        FAILED_PROJECTS+=("$proj (build)")
        continue
    fi
    build_end=$(date +%s)
    build_time=$((build_end - build_start))
    
    # Run tests with timeout
    test_start=$(date +%s)
    if timeout 55s dotnet test "$proj" -c Release --no-build --nologo; then
        test_end=$(date +%s)
        test_time=$((test_end - test_start))
        total_time=$((build_time + test_time))
        TOTAL_TIME=$((TOTAL_TIME + total_time))
        echo -e "${GREEN}✓ $proj passed (${build_time}s build + ${test_time}s test = ${total_time}s total)${NC}"
    else
        echo -e "${RED}✗ $proj tests failed or timed out${NC}"
        FAILED_PROJECTS+=("$proj (test)")
    fi
done

# Summary
echo -e "\n${GREEN}=== Verification Summary ===${NC}"
if [ ${#FAILED_PROJECTS[@]} -eq 0 ]; then
    echo -e "${GREEN}All tests passed!${NC}"
    echo "Total time: ${TOTAL_TIME}s"
    if [ $TOTAL_TIME -lt 30 ]; then
        echo -e "${GREEN}✓ Fast verification target met (<30s)${NC}"
    else
        echo -e "${YELLOW}⚠ Verification took longer than 30s target${NC}"
    fi
else
    echo -e "${RED}Failed projects:${NC}"
    printf '  %s\n' "${FAILED_PROJECTS[@]}"
    exit 1
fi
