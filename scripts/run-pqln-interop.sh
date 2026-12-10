#!/usr/bin/env bash
# Runs the py-pqln interop tests (test/NLightning.Pqln.Tests, Category=Pqln, Explicit): our experimental peer
# (tools/NLightning.Pqln) against a real py-pqln node on a P2MR regtest. Plan: docs/agents/P2MR_PQC_PLAN.md.
#
# Usage: scripts/run-pqln-interop.sh [dotnet test filter]      e.g. scripts/run-pqln-interop.sh 'FullyQualifiedName~Revoked'
#
# It needs, and fetches and builds once when they are missing:
#   PQLN_BITCOIN_DEV  a checkout of github.com/shrincsnet/bitcoin-dev (branch 26-12-08-p2mr-shrincs-p521) with
#                     build/bin/bitcoind (a native cmake build with the wallet; needs cmake, a C++ compiler, boost,
#                     libevent and sqlite)
#   PQLN_PY_PQLN      a checkout of github.com/ZeusLN/py-pqln (Python 3.11 or later, standard library only)
# Both default to $PQLN_SRC (default ~/.cache/nltg-pqln). Everything runs on localhost in a temporary directory:
# a regtest bitcoind (RPC 29543), py-pqln (29835/29836) and our peer (29845/29846). No Docker, no cluster.
set -euo pipefail

BITCOIN_DEV_COMMIT=d8b78453361927175ce9c3c4465bd9294659f26a
BITCOIN_DEV_BRANCH=26-12-08-p2mr-shrincs-p521
PY_PQLN_COMMIT=d5737a3c4f7448cd0bc81eddb061c688c2c88959

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SRC="${PQLN_SRC:-$HOME/.cache/nltg-pqln}"
export PQLN_BITCOIN_DEV="${PQLN_BITCOIN_DEV:-$SRC/bitcoin-dev}"
export PQLN_PY_PQLN="${PQLN_PY_PQLN:-$SRC/py-pqln}"
DOTNET="${DOTNET:-dotnet}"
FILTER="${1:-Category=Pqln}"

python3 -c 'import sys; sys.exit(0 if sys.version_info >= (3, 11) else 1)' \
  || { echo "python3 3.11 or later is needed for py-pqln" >&2; exit 2; }

if [ ! -d "$PQLN_PY_PQLN/pqln" ]; then
  echo "Fetching py-pqln into $PQLN_PY_PQLN"
  mkdir -p "$(dirname "$PQLN_PY_PQLN")"
  git clone --quiet https://github.com/ZeusLN/py-pqln "$PQLN_PY_PQLN"
  git -C "$PQLN_PY_PQLN" checkout --quiet "$PY_PQLN_COMMIT"
fi

if [ ! -d "$PQLN_BITCOIN_DEV/src" ]; then
  echo "Fetching shrincsnet/bitcoin-dev into $PQLN_BITCOIN_DEV"
  mkdir -p "$(dirname "$PQLN_BITCOIN_DEV")"
  git clone --quiet --depth 1 --branch "$BITCOIN_DEV_BRANCH" https://github.com/shrincsnet/bitcoin-dev "$PQLN_BITCOIN_DEV"
fi

for repo in "$PQLN_PY_PQLN:$PY_PQLN_COMMIT" "$PQLN_BITCOIN_DEV:$BITCOIN_DEV_COMMIT"; do
  head="$(git -C "${repo%%:*}" rev-parse HEAD 2>/dev/null || echo unknown)"
  [ "$head" = "${repo##*:}" ] || echo "WARNING: ${repo%%:*} is at $head, the tests were written against ${repo##*:}" >&2
done

if [ ! -x "$PQLN_BITCOIN_DEV/build/bin/bitcoind" ]; then
  echo "Building bitcoind (once; a few minutes)"
  cmake -S "$PQLN_BITCOIN_DEV" -B "$PQLN_BITCOIN_DEV/build" -DCMAKE_BUILD_TYPE=Release -DBUILD_GUI=OFF \
    -DENABLE_WALLET=ON -DBUILD_TESTS=OFF -DBUILD_BENCH=OFF -DBUILD_FUZZ_BINARY=OFF -DBUILD_TX=OFF -DBUILD_UTIL=OFF \
    -DBUILD_WALLET_TOOL=OFF -DWITH_ZMQ=OFF -DENABLE_IPC=OFF > "$PQLN_BITCOIN_DEV/build-configure.log" 2>&1 \
    || { echo "cmake failed: see $PQLN_BITCOIN_DEV/build-configure.log" >&2; exit 2; }
  cmake --build "$PQLN_BITCOIN_DEV/build" -j "$(getconf _NPROCESSORS_ONLN)" --target bitcoind \
    > "$PQLN_BITCOIN_DEV/build.log" 2>&1 || { echo "the bitcoind build failed: see $PQLN_BITCOIN_DEV/build.log" >&2; exit 2; }
fi

cd "$ROOT"
"$DOTNET" build test/NLightning.Pqln.Tests -c Release -f net10.0 -p:MSBuildWarningsAsMessages=MSB4121 --nologo -v q
MARK="$(mktemp)"
set +e
"$DOTNET" test test/NLightning.Pqln.Tests -c Release -f net10.0 --no-build --filter "$FILTER" \
  --blame-hang-timeout 15m --blame-hang-dump-type none -- xUnit.Explicit=only
STATUS=$?
set -e

# The fixture leaves its logs and the list of transactions in its temporary directory.
RESULTS="$(find "${TMPDIR:-/tmp}" -maxdepth 2 -name pqln-interop-results.txt -newer "$MARK" 2>/dev/null | head -1)"
rm -f "$MARK"
if [ -n "$RESULTS" ]; then
  echo
  echo "Transactions ($RESULTS; ours.log and py.out are next to it):"
  sort "$RESULTS"
fi
exit $STATUS
