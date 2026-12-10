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

`<datadir>/keys/shrincs-counters.state` is the journal of every one-time counter of the node. It is made once, with
the node's seed, and bound to the SHRINCS service when the node starts; a channel key is registered in it when it
is generated. A claim is appended and flushed to disk, with the digest of the message, **before** the signature
that uses it is made; signing the same message again returns the same signature and counter. A key that has signed
256 messages refuses: there is no stateless fallback, because py-pqln sizes its fees for 660-byte signatures. A
seed without its journal, or a journal that lost a key, refuses to sign: nothing ever restarts at counter 0.
**Never copy the data directory or restore it from a backup.** Channel state is one JSON file per channel, written
atomically before any message that depends on it is sent.

P-521 signs in one place only: a cooperative close through the funding output's ECC leaf. The P-521 code is not
constant-time (NL-1436), so a close the peer starts through that leaf is refused unless the node runs with
`--allow-ecc-close`.

## What is checked

Every transaction this node signs is checked with the library's P2MR verifier before it goes to bitcoind. The unit
tests (`test/NLightning.Pqln.Tests/PqlnVectorTests`) rebuild keys, script trees, commitments, HTLC transactions,
closing transactions and signatures byte for byte from vectors py-pqln itself wrote; the Explicit interop tests run
against a real py-pqln node: `scripts/run-pqln-interop.sh`.

## Not done

No `channel_reestablish` (as in py-pqln: a restart during an update round loses the channel), no P2MR-funded
opens, no penalty for the outputs of a revoked HTLC transaction, updates are serialized and proposals that cross
fail the round.
