# Test Infrastructure Optimization

## Goals
- Verification in under 30 seconds for most changes
- Proper microbenchmark design
- Test categorization for fast vs slow tests

## Implementation

### 1. Fast Verification Script (verify.sh)
- Analyzes git diff to determine changed files
- Maps file changes to affected test projects
- Runs only relevant tests (or all with --all flag)
- Targets <30s total verification time

### 2. Microbenchmark Redesign
- WindowBridgeTests timing test now uses proper warmup
- Eliminates JIT compilation noise from measurements
- Uses median of multiple repetitions for stability
- Increased rounds for statistical significance

### 3. Test Categorization Strategy
Tests are categorized by speed and purpose:

**Fast Unit Tests** (run by default):
- Pure logic tests (WindowBridgeTests, codec tests)
- No I/O, no timing dependencies
- Should complete in <10s total

**Integration Tests** (run on demand):
- Socket tests, network simulation
- Timing-sensitive tests
- May take 30-60s

**Slow System Tests** (run manually):
- End-to-end scenarios
- Multi-process coordination
- Can take minutes

## Usage

### Quick verification (most common):
```bash
./verify.sh
```

### Full verification (before major commits):
```bash
./verify.sh --all
```

### Specific test project:
```bash
dotnet test tests/Tbt.Tests -c Release --no-restore
```

## File Impact Mapping

| Source File Pattern | Affected Test Projects |
|-------------------|----------------------|
| src/Tbt.Session/  | Tbt.Session.Tests    |
| src/Tbt.Carrier/  | Tbt.Tests            |
| src/Tbt.Codec/    | Tbt.Tests            |
| src/Tbt.Wire/     | Tbt.Tests            |
| src/Tbt.Crypto/   | Tbt.Tests            |
| src/Tbt.Contracts/| Both                 |

## Performance Targets
- Build time: <60s per project (incremental)
- Test execution: <20s per project
- Total verification: <30s for targeted changes
- Full verification: <120s for all tests
