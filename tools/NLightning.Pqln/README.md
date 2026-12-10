# NLightning.Pqln

An **experimental, isolated** peer for [py-pqln](https://github.com/ZeusLN/py-pqln) (commit `d5737a3`), a prototype
of Lightning channels whose funding output, commitments, HTLCs and revocations are signed with SHRINCS over
Pay-to-Merkle-Root outputs. It exists to test our P2MR / SHRINCS / P-521 library
(`NLightning.Infrastructure.Bitcoin`: `Crypto/Shrincs`, `Crypto/P521`, `P2mr/`) against an independent channel
implementation, and as the concrete reference for a later experimental channel type. Design, differences and test
results: `docs/agents/P2MR_PQC_PLAN.md` §9 (NL-1440..NL-1442).

- **Not BOLT.** Peers exchange JSON lines over plain TCP; this node listens on and dials 127.0.0.1 only.
- **Not product code.** It references none of the node's channel, wallet or persistence code.
- **Test coins only:** a P2MR regtest, or SHRINCSNET (`--network signet`). The `cheat` command works on regtest only.

```bash
dotnet run --project tools/NLightning.Pqln -c Release -f net10.0 -- --datadir ln/ours --network regtest \
    --bitcoin-datadir <bitcoind datadir> --rpcport 29543 --wallet nltg --peer-port 29845 --control-port 29846
python3 -m pqln.cli --control 29846 getinfo      # py-pqln's own client drives our control port
```

The options are those of `python3 -m pqln.node` (funding comes from bitcoind's wallet; py-pqln's `--pq-wallet` mode
is not implemented). Control methods: `getinfo`, `connect`, `open`, `listchannels`, `invoice` (with `hold`), `pay`,
`payasync`, `settle`, `close` (`pqc` or `ecc` leaf), `forceclose`, `cheat`.

## State

`<datadir>/keys/shrincs-counters.state` holds the next one-time counter of every SHRINCS key of the node. A claim is
written (temporary file, flush to disk, rename, under a lock file) **before** the signature that uses it is made,
and a key that has signed 256 times refuses: there is no stateless fallback, because py-pqln sizes its fees for
660-byte signatures. **Never copy the data directory or restore it from a backup.** `<index>-signatures.log` lists
the SHA-256 of every message signed, by key and counter. Channel state is one JSON file per channel, written
atomically before any message that depends on it is sent.

## What is checked

Every transaction this node signs is checked with the library's P2MR verifier before it goes to bitcoind. The unit
tests (`test/NLightning.Pqln.Tests/PqlnVectorTests`) rebuild keys, script trees, commitments, HTLC transactions,
closing transactions and signatures byte for byte from vectors py-pqln itself wrote; the Explicit interop tests run
against a real py-pqln node: `scripts/run-pqln-interop.sh`.

## Not done

No `channel_reestablish` (as in py-pqln: a restart during an update round loses the channel), no P2MR-funded
opens, no penalty for the outputs of a revoked HTLC transaction, updates are serialized and proposals that cross
fail the round.
