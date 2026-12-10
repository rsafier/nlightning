# NLightning.P2mrProbe

A single-address P2MR wallet for **SHRINCSNET**, a custom signet that runs a prototype post-quantum soft fork
(Pay-to-Merkle-Root outputs whose script leaves check SHRINCS and P-521 Schnorr signatures). It is a harness for
the experimental library code in `NLightning.Infrastructure.Bitcoin` (`Crypto/P521`, `Crypto/Shrincs`, `P2mr/`),
not product code. Plan and rules: `docs/agents/P2MR_PQC_PLAN.md` (NL-1430).

It needs no local bitcoind: coins come from the network's proof-of-work faucet, and outputs are read and
transactions broadcast through the explorer's Esplora-compatible REST API.

**Test coins only.** The network's consensus code and the SHRINCS draft are unreviewed, and so is this code.

```bash
dotnet run --project tools/NLightning.P2mrProbe -c Release -f net10.0 -- init --allow-experimental
dotnet run --project tools/NLightning.P2mrProbe -c Release -f net10.0 -- faucet
dotnet run --project tools/NLightning.P2mrProbe -c Release -f net10.0 -- status      # wait for a block (150 s)
dotnet run --project tools/NLightning.P2mrProbe -c Release -f net10.0 -- send --to self --sats 100000 --leaf shrincs
dotnet run --project tools/NLightning.P2mrProbe -c Release -f net10.0 -- send --to self --sats 100000 --leaf hybrid
dotnet run --project tools/NLightning.P2mrProbe -c Release -f net10.0 -- send --to self --sats 100000 --leaf ecc
```

## The address

One script tree of three single-key leaves (`<key> OP_CHECKSIG`):

| `--leaf` | Leaf version | Key | Signature |
|---|---|---|---|
| `shrincs` | 0xc2 (PQC) | type 0x01: SHRINCS | 549 bytes and up |
| `hybrid` | 0xc2 (PQC) | type 0x07: SHRINCS + P-521 + secp256k1 (a SHRINCS key of its own) | 745 bytes and up |
| `ecc` | 0xc4 (ECC) | 98 bytes: P-521 + secp256k1 | 197 bytes; invalid once the Tripwire is tripped |

## State: read this

The directory (`--dir`, default `./.p2mr-probe`, which the repository ignores) holds `keys.json` (the secret keys,
owner-only, never printed; the tool refuses to load it with any other permission) and `shrincs-counters.state`. A
SHRINCS key signs each message with a one-time key chosen by a counter; **signing two transactions with one counter
lets anyone forge**. The counter file is an append-only journal made once by `init`, together with the keys, and
it is the only record of which counters are spent. A claim is appended and flushed to disk, with the digest of
the message, before the signature that uses it is made.

- Never copy the directory, restore it from a backup or run two copies of it.
- **A missing, empty or damaged journal is a refusal**: `send` never starts a key over at counter 0. If the journal
  is lost, `send --stateless` signs with 5,777-byte stateless signatures and touches no counter.
- `--dry-run` shows size and fee and claims nothing. A transaction that was signed has spent its counters even if
  the network refuses it.
- Every input of a `shrincs` or `hybrid` spend costs one counter, and signatures grow by 16 bytes per counter.
  When a key runs out, `send` refuses unless `--allow-stateless`.
- A lock file left by a killed run (`shrincs-counters.state.lock`) refuses further claims: remove it once you are
  sure no other copy is running.

Each leaf has keys of its own (key file version 2): the hybrid and the ECC leaf share no P-521 or secp256k1 key.

## Outputs

The explorer's address index may be slow or unavailable, so the tool keeps its own record of unspent outputs in
`coins.json`: the faucet's payment, the outputs of `import --txid <id>`, and its own change and self-payments.
`scan` asks the address index for outputs it does not know. Unlike the counter file, `coins.json` is safe to lose:
`import` rebuilds it.

The tool does not trust the explorer with what it signs: an output is used only if the raw transaction served under
its id hashes to that id and pays this wallet's script the recorded amount. Every signed spend is checked with the
library's own P2MR verifier before it is broadcast.

`bench` times key generation, signing and verification on this machine (no network, throwaway keys).

## The hierarchical wallet (`wallet-*`)

The commands above drive one address with random keys. The `wallet-*` commands are the wallet to use instead
(plan section 12): one seed, a new address for every receive and every change output.

```
p2mr-probe wallet-init --allow-experimental      # ~/.nltg/shrincsnet-wallet: seed, counter journal, state
p2mr-probe wallet-faucet                          # test coins to a new receive address
p2mr-probe wallet-receive [--no-ecc-leaf]         # a new address, printed once
p2mr-probe wallet-status                          # addresses with coins, exposed outputs
p2mr-probe wallet-send --to <address> --sats <n>  # whole addresses spent, change to a new change address
p2mr-probe wallet-sweep --kind exposed|stateless|all [--dry-run]
p2mr-probe wallet-restore --allow-experimental --seed-file <file> --wallet-dir <new empty directory>
p2mr-probe wallet-retire --wallet-dir <old directory>
```

- The wallet directory (`--wallet-dir`) lives outside any repository. **Back up the `seed` file only.** Never copy
  or restore `shrincs-counters.state` or `wallet.json`.
- A restore signs every address it finds, and every index below its scan's end, statelessly only (5,777-byte
  signatures); `wallet-sweep --kind stateless` moves those funds to fresh keys. **After a restore, retire the old
  directory** (`wallet-retire`): two directories of one seed would use the same one-time keys.
- Restore only against an Esplora index you trust: an index that hides an address's history makes the restored
  wallet treat used keys as new.
- `--leaf ecc` reveals the ECC leaf's keys, which can spend every other output of that address. The wallet marks
  the address, reports the outputs and `wallet-sweep --kind exposed` moves them. `--leaf hybrid` reveals keys that
  cannot spend alone.
- `--coins <txid:vout,...>` spends exactly those outputs instead of whole addresses.
- One process at a time: a second one is refused while the first holds the directory.
- `wallet-migrate-probe` moved the single-address wallet's coins here; a `RETIRED` file in a directory means its
  keys must not receive again.

