# P2MR and post-quantum signatures (SHRINCSNET): plan and spike record

Epic **NL-1430**. Status: P0, P1 and P2 built as experimental library code and a console tool (wave `p2mr-spike`,
2026-12-09), the wallet as a hierarchical one with fresh addresses (§12); P3 is a design section only; an isolated experimental peer interoperates with py-pqln, an independent
prototype of SHRINCS channels (§9). Nothing here is used by the node, and nothing is on by default.

## 1. What SHRINCSNET is

SHRINCSNET (`https://shrincsnet.com`) is a public custom signet that runs a **prototype** soft fork of Bitcoin
Core v32.1 (`github.com/shrincsnet/bitcoin-dev`, branch `26-12-08-p2mr-shrincs-p521`). It implements the sketch
"Design for a Bitcoin cryptography upgrade" (Delving Bitcoin, 7 December 2026):

- **Pay-to-Merkle-Root** (P2MR, BIP 360): a witness v2 output that is the Merkle root of a script tree, with no
  internal key and no key path.
- A **PQC leaf version** (0xc2) whose signatures are SHRINCS (hash-based), alone or as a hybrid with P-521 and
  secp256k1.
- An **ECC leaf version** (0xc4) whose signatures are Schnorr over NIST P-521, alone or with secp256k1.
- A **Tripwire**: once a fixed output with no known key is spent, the ECC leaf version is invalid.

### Maturity warnings

- The design post is a sketch, not a specification. The branch's own document says its choices are its own and that
  **nobody has reviewed the code**. SHRINCS is a draft without a finished security proof.
- The rules are expected to change. A rule change restarts the chain from a new genesis or challenge: this already
  happened once (the secp256k1 hybrid key types of 8 December). Everything in this document is pinned to commits.
- Test coins only. Our code is a spike of the same standing: unreviewed, not constant-time, never for value.
- The node's wallet cannot sign for P2MR. The only other signers are the fork's Python test framework, the BDK
  branch and its WebAssembly wallet.

## 2. Sources and pinned commits

Everything fetched was treated as data and checked against code and vectors.

| Source | Commit | Used for |
|---|---|---|
| `shrincsnet/bitcoin-dev`, `doc/p2mr-pqc.md`, `src/script/interpreter.cpp`, `src/crypto/{shrincs,p521}.cpp`, `test/functional/test_framework/{p2mr.py,crypto/p521.py,crypto/shrincs.py}`, `contrib/p2mr/` | `d8b78453361927175ce9c3c4465bd9294659f26a` | the rules, the consensus verifier, the reference signers, all vector files |
| `SHRINCS/shrincs-bip`, `SHRINCS.md`, `impl/shrincs.py`, `gen_test_vectors.py`, `test_vectors/*.fp` | `f6ec72bce4835a4b881a759c464c34c1aeb6d7a8` (the one the node pins) | the SHRINCS algorithms and the specification's vector fingerprints |
| `shrincsnet/bdk-dev`, `crates/shrincs`, `crates/p521` | `88a2202a87c4cce92db474c5c0c4997ada2d4cab` | a second reading of the algorithms. It transcribes the reference at `ab78e53e`, which differs from `f6ec72bc` only in comments and two assertions (checked by diff) |
| `shrincsnet/rust-miniscript-dev`, branch `p2mr` | `5365f5e14b8cd98ed564e226441faf93ed03565c` | cloned, not used: descriptors are out of scope of the spike |
| `https://shrincsnet.com/llms-full.txt` | fetched 2026-12-09 | network parameters, endpoints, the Tripwire address |

## 3. The rules as verified

Each item was read in the node's code (file and function in brackets) and is exercised by a vector or a live
transaction (§5, §6).

**Output and address** [`VerifyWitnessProgram`]
- `OP_2 <32-byte Merkle root>`; bech32m with witness version 2: `bc1z`, `tb1z`, `bcrt1z`.
- Leaf and branch hashes are BIP 341's `TapLeaf` and `TapBranch`. No internal key, no tweak, no key path.

**Spend**
- Witness `<stack...> <script> <control block> [annex]`: at least two elements; with three or more, a last element
  that starts with 0x50 is the annex.
- Control block: `1 + 32m` bytes, `0 <= m <= 128`. Lowest bit of the first byte must be 1; the other seven bits are
  the leaf version. The root from script, leaf version and branch must equal the program.
- **`m = 0` (a single-leaf tree) is valid without running the script: anyone can spend it.** So is any leaf version
  other than 0xc2 and 0xc4 (0xc0 included). Our tree builder refuses single-leaf trees.
- Both leaf versions are BIP 342 tapscript: same opcodes, `OP_SUCCESSx`, `OP_CHECKSIGADD`, no `OP_CHECKMULTISIG`,
  validation weight 50 per non-empty signature check.
- The signature message is BIP 342's (`ext_flag` 1, tapleaf hash, code separator position) with a new
  `key_version` [`SignatureHashSchnorr`].

**PQC leaf version 0xc2** [`EvalChecksigP2MR`, `CheckP2MRSignature`]

| Key type (first byte) | Key | Size | Signature | Size |
|---|---|---|---|---|
| 0x01 | SHRINCS | 49 | SHRINCS(m) ‖ ht | 549 to 5,778 |
| 0x03 | SHRINCS ‖ P-521 | 115 | P521(m) ‖ SHRINCS(m‖e) ‖ ht | 681 to 5,910 |
| 0x07 | SHRINCS ‖ P-521 ‖ x-only secp256k1 | 147 | BIP340(m) ‖ P521(m‖k) ‖ SHRINCS(m‖k‖e) ‖ ht | 745 to 5,974 |

- The type is a bitmask (0x01 SHRINCS, 0x02 P-521, 0x04 secp256k1). Keys go strongest first, signatures weakest
  first, and each signature signs `m` followed by every signature byte before it (the sequential combiner).
- `key_version` = the key type. The hash type byte is mandatory and not 0x00 (0x01-0x03, 0x81-0x83).
- A key of a known type with the wrong size fails the script, with or without a signature. Other types are
  unknown keys: a check with a non-empty signature succeeds (non-standard). An empty key fails.
- SHRINCS context: empty. Stack elements and pushes up to 6,000 bytes.

**ECC leaf version 0xc4**
- 66-byte key: P-521, signature 132 bytes (133 with a hash type), `key_version` 0x00.
- 98-byte key: P-521 ‖ x-only secp256k1, signature BIP340(m) ‖ P521(m‖k), 196 or 197 bytes, `key_version` 0x06.
- Any other non-zero size is an unknown key type. Elements up to 520 bytes.

**P-521 Schnorr** [`p521.cpp`, `p521.py`]: BIP 340 with 66-byte big-endian numbers, x-only keys with even Y, and
`SHA512(SHA512(tag) ‖ SHA512(tag) ‖ x)` tagged hashes (`P521Schnorr/challenge`, `/aux`, `/nonce`). The challenge is
not reduced (n > 2^512). The reference signer hashes `d ‖ aux` (no XOR) and takes the nonce from 1,024 bits.

**SHRINCS** [`shrincs.cpp`, `shrincs.py`]: 16-byte hashes (NIST category 1), every tweakable hash is
`SHA256(pk_seed ‖ zeros(48) ‖ ADRS(22) ‖ input)[0..16]`. One 48-byte key `pk_seed ‖ sl_root ‖ sf_root` commits to:
- a **stateful** path, FXMSS: a tree of WOTS+C one-time keys (32 chains, w = 16, constant sum 240, a 2-byte grinding
  counter). The first signature byte is the leaf height. Unbalanced tree of depth d: d + 1 signatures, 548 bytes for
  counter 0 and 16 more per counter; balanced tree of depth d: 2^d signatures of `531 + ceil(d/8) + 16d` bytes.
  **A counter must never sign two messages.**
- a **stateless** path, an SLH-DSA variant (5 XMSS layers of height 9, FORS 10 x 2^13, WOTS-TW 35 chains): 5,777
  bytes, indicator byte 0xff, a budget of 2^40 signatures.

**Tripwire** [`doc/p2mr-pqc.md`; the script flag `SCRIPT_VERIFY_P2MR_ECC_DISABLED` in `VerifyWitnessProgram`; the block-level rule was read in the document only]: the output with two leaves `<K> OP_CHECKSIG` of version
0xc4, where K is the first `SHA512("P2MR/Tripwire/P-521" ‖ i)` on the curve (i = 0). A block that spends it trips
the Tripwire; every later block is invalid if it spends through 0xc4. Our test derives K and the published address
`tb1zd8qd9ha9sult899pgpjqd7lqwfnsjkta98djs533e084rcpuhhpqye7xhs` from the rule.

**Standardness**: unknown leaf versions, single-leaf trees, unknown key types and `OP_SUCCESSx` are refused by
script flags (our verifier's `standard` mode covers these). An annex and elements over 197 bytes in a 0xc4 spend
are refused by witness policy outside the script flags; our verifier does not model those two.

**Network** (`ShrincsNetConstants`): signet genesis, `signetchallenge`
`512103e315631984f5d5cbe7e95fe0cf05e9807e90a951c63fa4c01935e59286fb612551ae`, magic `2dae4e98` (recomputed from
the challenge in a test), P2P 38333, RPC 38332, 150 s blocks, P2MR active from height 1, HRP `tb`, peer
`shrincsnet.com:38333`, Esplora API `https://mempool.shrincsnet.com/api`, faucet `https://faucet.shrincsnet.com`.

## 4. What was built

| Phase | Ledger | Where | What |
|---|---|---|---|
| P0 | NL-1431 | Domain `Crypto/Interfaces/IP521SchnorrService`, Infrastructure.Bitcoin `Crypto/P521/` | P-521 Schnorr: key generation, sign, verify |
| P0 | NL-1432 | Domain `IShrincsService`, `IShrincsCounterStore`, `Crypto/Models/ShrincsStructure`; Infrastructure.Bitcoin `Crypto/Shrincs/` | SHRINCS: key generation, stateful and stateless signing, verification; in-memory and file counter stores |
| P0 | NL-1431, NL-1432 | Domain `Onchain/P2mr/IP2mrSigner`; Infrastructure.Bitcoin `P2mr/P2mrSigner` | the hybrid combiner, sign and verify, for all five key kinds |
| P1 | NL-1433 | Domain `Onchain/P2mr/` (`P2mrAddress`, `P2mrMerkle`, `P2mrTreeNode`, `P2mrScriptTree`, `P2mrScripts`, `P2mrConstants`) | output script, bech32m v2 addresses, tree, control blocks, key encodings (BCL only) |
| P1 | NL-1433 | Infrastructure.Bitcoin `P2mr/P2mrSignatureHash`, `P2mrSpendVerifier` | the signature message for both leaf versions and every key version; a spend verifier |
| P2 | NL-1434 | Infrastructure.Bitcoin `P2mr/P2mrSpendBuilder`; Domain `Protocol/Constants/ShrincsNetConstants`; `tools/NLightning.P2mrProbe` | wallet send through any single-key leaf; the network definition; the console wallet |

`AddP2mrServices()` registers the services (also called by `AddBitcoinInfrastructure`); they are stateless and
nothing resolves them in the node.

### Dependency decisions

- **No new package.** .NET's `ECDsa`/`ECDiffieHellman` expose no point arithmetic, and BouncyCastle is referenced
  only by the `.Native` builds of `NLightning.Infrastructure`. P-521 is our own Jacobian arithmetic over
  `System.Numerics.BigInteger`; SHRINCS needs only SHA-256 and HMAC from the BCL; secp256k1 BIP 340 is the
  NBitcoin.Secp256k1 already in use.
- **NBitcoin 10.0.14 refuses witness version 2**: `BitcoinAddress.Create` throws on a `tb1z` address and
  `Script.GetDestinationAddress` returns null (`P2mrNBitcoinInteropTests`). Its `Transaction`, `Script` and
  `WitScript` types carry P2MR scripts and 6,000-byte witness elements unchanged, so the wallet uses NBitcoin for
  transactions and its own `P2mrAddress` codec (cross-checked against NBitcoin's raw bech32m encoder).
- The tool adds `Microsoft.Extensions.DependencyInjection` 10.0.12 (already in the dependency graph of the node).

### Limits of the spike

- Side channels: multiplications by a secret P-521 scalar run a fixed 522-step Montgomery ladder, but `BigInteger`
  is not constant-time and cannot be wiped: **a hard blocker for any signing on a peer's schedule** (§7, NL-1436).
  SHRINCS wipes buffers on a best-effort basis.
- Speed (Apple silicon, `p2mr-probe bench`): P-521 verify 40 ms and sign 140 ms (the node: 0.9 ms); SHRINCS
  verify 0.3 ms. SHRINCS signing before NL-1437 recomputed every tree from the seed: stateless 1.0 s, stateful
  28 ms (unbalanced 32) to 20 s (balanced 16), key generation 0.25 s to 22 s. With the tree cache a stateful
  signature takes 0.15-0.2 ms at any depth ("The cached signer" below).
- `P2mrSpendVerifier` implements the opcodes of the wallet's templates, of the vectors and of the channel scripts
  of §9 (`OP_SIZE`, `OP_CHECKLOCKTIMEVERIFY`, `OP_CHECKSEQUENCEVERIFY`). Its relay-policy mode applies MINIMALDATA; `OP_IF` is
  not implemented, so MINIMALIF has nothing to check.
- A tree is checked when it is built (`P2mrLeafPolicy`): a single leaf, a leaf version other than 0xc2/0xc4, an
  `OP_SUCCESSx` or an unknown key type is refused, because consensus would let anyone spend it. The unchecked
  factories are named `Unsafe...`. Any other opcode is
  `UnsupportedOpcode`, never a pass. It is a self-check, not a consensus implementation.
- The stateful tree is capped at 2^20 one-time keys (`ShrincsConstants.DefaultMaxLeaves`, 2^16 before NL-1437).
  The cap is build time, not memory: see "The cached signer".

### The cached signer (NL-1437, as built)

`ShrincsTreeCache` (Infrastructure.Bitcoin `Crypto/Shrincs/`, options `ShrincsTreeCacheOptions`) keeps the
**public** nodes of each key's trees in memory; `ShrincsService` owns one and it is on by default, so the probe,
the py-pqln peer and the node all use it. The builders are `Shrincs.Cached.cs`.

- **What a signature costs now.** The WOTS+C one-time signature (the grinding and 32 hash chains) and a copy of
  the authentication path from the cache. No tree node is hashed.
- **Balanced tree of depth d.** The cache keeps every node of depths `0 .. d - k` (the "top": 32 bytes per bottom
  subtree) and all nodes of the last `MaxSubtreesPerKey` (2) bottom subtrees of height `k` (`SubtreeHeight`, 8) it
  signed in. Entering a new subtree computes its 2^k one-time public keys once, on several threads (0.1 ms at
  depth 8, 4-20 ms above), so counters used in order pay that once per 256 signatures. `k` grows by itself when
  the top would take more than a quarter of the budget (from depth 27 at the default budget).
- **Unbalanced tree of depth d.** Its `d + 1` leaves and its spine: 2 x (d + 1) x 16 bytes. Every path is a read.
- **Stateless path.** The top XMSS tree of the hypertree (layer 4, tree 0, 512 one-time keys, 16 KiB) is the same
  for every signature of a key and is kept; the four lower trees depend on the message and are built on several
  threads. FORS is unchanged.
- **Only public nodes.** One-time public keys and hashes of two nodes, all of them values a verifier recomputes
  from signatures. No seed, no chain value below a chain's end, no counter. A builder copies the 16-byte secret
  seed once for its worker threads and wipes the copy before it returns.
- **Never authoritative.** The cache does not know which counters were used and is never asked: the service
  claims the counter in the counter store first (§7), then signs. An entry is checked against the roots in the
  secret key when it is built (a key whose trees do not hash to its roots is not cached), a bottom subtree
  against its root in the top, and `ShrincsService` verifies every signature made with the cache before it
  returns it; one that does not verify drops the key's nodes and is made again from the seed. `Clear` and
  `Remove` are always safe; an evicted or dropped key is rebuilt by its next signature. A build holds a lock of
  its own key only, so a cold build of a large tree (15 s at depth 20) never delays another key.
- **Budget.** `MaxBytes`, default 64 MiB for all keys together, least recently used key evicted first; a key that
  alone exceeds it is not kept. A channel key (balanced 8, the py-pqln parameters) takes 24 KiB with its
  stateless top, so the default holds about 2,700 keys, 500 channels' worth. `MaxBytes = 0` keeps nothing: a
  stateful signature then computes its path from the seed as without a cache (building the whole tree for one
  path would cost more), and only key generation and the stateless path build in parallel; `Enabled = false` is
  the old single-threaded code throughout.
- **Byte-exact.** `ShrincsTreeCacheTests`: both specification CSV fingerprints regenerated through the cache
  (cold and warm), and for 14 structures (balanced 1-10 with subtree heights 1-8, unbalanced 1-255) random keys
  signed at both sides of every boundary (first and last counter, a bottom subtree, the half of the tree, the last
  subtree) and at random counters, in both directions, by a cache that key generation filled, by one the first
  signature built and by none: the three signatures are equal. Also the stateless path, a dropped cache, a budget
  too small, a damaged secret key, 256 concurrent signatures and the service with and without the cache.

Measured on Apple silicon (28 threads; `ShrincsTreeCacheTests.Benchmark`, Explicit):

| Tree | Key generation | Stateful signature | First in a new subtree | Rebuild after a drop | Cache | Before: keygen / signature |
|---|---|---|---|---|---|---|
| balanced 8 (py-pqln) | 13 ms | 0.15 ms | - | 9 ms | 24 KiB | 165 ms / 51 ms |
| balanced 12 | 74 ms | 0.21 ms | 4 ms | 80 ms | 32 KiB | 886 ms / 771 ms |
| balanced 16 | 1.2 s | 0.18 ms | 20 ms | 1.3 s | 40 KiB | 12.8 s / 12.6 s |
| balanced 20 | 14.8 s | 0.17 ms | 7 ms | 14.9 s | 160 KiB | not run (about 200 s each) |
| unbalanced 32 | 32 ms | 0.22 ms | - | 1 ms | 17 KiB | 118 ms / 7 ms |
| unbalanced 255 | 15 ms | 0.14 ms | - | 5 ms | 24 KiB | 159 ms / 44 ms |

A stateless signature takes 120-155 ms (630 ms before). The cache sizes include the 16 KiB stateless top.

**The tree cap.** Memory no longer limits a tree (32 bytes per 256 leaves). Time does: every leaf is one WOTS+C
public key, about 0.33 ms of one core, and the root needs all of them, at key generation and again at the first
signature after a restart or an eviction, because the cache is memory only. 2^20 leaves are 15 s on this machine
and about 6 minutes on one core; each further level doubles it. So the default cap is 2^20; a host that wants
more passes `maxLeaves`, and should first persist the public nodes (NL-1456).

## 5. Vector results (byte-exact)

All in `test/NLightning.Infrastructure.Bitcoin.Tests` (`P2mr/Vectors/README.md` has the file hashes) and
`test/NLightning.Domain.Tests`.

| Vectors | Source | Result |
|---|---|---|
| `p2mr_script_vectors.json`, 152 spends | bitcoin-dev `d8b78453` | every consensus result and every standardness result equals the node's; with the Tripwire tripped, exactly the ECC spends fail |
| `p2mr_hybrid_secp256k1_vectors.json`, 8 vectors | bitcoin-dev | keys from seeds, leaf scripts, leaf hashes, control blocks, Merkle root, scriptPubKey, sighash, every secp256k1 / P-521 / SHRINCS signature part and the whole signature reproduced byte for byte (zero aux, stateful at the given counter); the spend errors match |
| `p521_schnorr_vectors.json`, 64 verifications | bitcoin-dev | all match |
| `shrincs_vectors.json`, 41 verifications | bitcoin-dev | all match, plus the node's own bit-flip checks |
| `keygen.csv`, `signatures_valid.csv` | shrincs-bip `f6ec72bc`, published as SHA-256 fingerprints | both files regenerated from the generator's inputs; fingerprints `bb95274a...` and `d63891b6...` match (key generation for balanced and unbalanced trees up to depth 255; stateful, stateless and index-width edge signatures) |
| Tripwire key and address, network magic | `doc/p2mr-pqc.md`, the site | derived from the rules, equal to the published values |

## 6. Live proof on SHRINCSNET (2026-12-09)

`tools/NLightning.P2mrProbe`, address `tb1zukf3zpeez3gac447pfjac38t6499gwgam3lehcr39sd6tc00r3nslcrt7a` (a tree of three
leaves: SHRINCS 0x01, hybrid 0x07, ECC 98-byte key). No local bitcoind: faucet and Esplora API only.

| What | Txid | Block |
|---|---|---|
| Receive: faucet pays 2,000,000 sat to the address | `ae57438700611b5b4c3b48f354b7af38ef19a23472058568783ef0e0ffd99351` | 663 |
| Send through the SHRINCS leaf (counter 0, 549-byte signature, 306 vB) | `fcc7b0a0368e016e8009bbac24502434b727f3d739c908d5839db04b44449569` | 664 |
| Send through the hybrid 0x07 leaf (745-byte signature, 379 vB) | `747a1b574ace07a8947c73b0718aa0db8309df9e1998661cc5db7c50261a49d4` | 664 |
| Send through the ECC leaf (197-byte signature, 222 vB) | `0e9f3f5cc609ab6647858b68276292ff57562fe299f88ec1ea7a8b320981caea` | 665 |
| Three-input send through the SHRINCS leaf (counters 1, 2, 3: 565, 581, 597 bytes; 747 vB) | `dc5a986c005f9a8783b39af689f225573c2683a321a910bbf7a63ed44b2593a9` | 667 |
| After the review fixes (journal store, derived aux): hybrid leaf at counter 2 (777 bytes) | `2b83a1979b4be2e3b7fe6283222f64f5c4cbcbe462a64c2abc27aebc2a8f3291` | accepted by the mempool when recorded |
| Explicit **stateless** send through the SHRINCS leaf: two 5,778-byte signatures, 3,129 vB, no counter touched | `024c5209379c1b58879ad4d982a2d43010cf2a7849e84976b2b55ea3c59b12b3` | accepted by the mempool when recorded |
| After the last code change: ECC leaf again, and the hybrid leaf at counter 1 (761-byte signature) | `0d30bd4c323950cf69aa3adca9d2e88c94dd1e87488842b127253844f9947654`, `29d3e4e4493892569d7a9afea6a3980649bbe69e1ad6f2c3483bd695315bb9f4` | accepted by the mempool when recorded |

This address is retired: its coins moved to the hierarchical wallet of §12 (§12.6).

Finding: the explorer's address endpoints (`/address/<addr>`, `/utxo`, `/txs`, `/scripthash/...`) timed out on
that day while transaction endpoints answered in 5 to 15 s (they answered in under a second later the same day,
and the wallet of §12 uses them). The tool therefore keeps its own record of outputs
(`coins.json`: learned from the faucet's txid, `import --txid`, and its own change) and never trusts a listing: an
output is used only when the raw transaction served under its id hashes to that id and pays the wallet's script.

## 7. The never-reuse counter

Signing two different messages with one SHRINCS key and one counter lets anyone who sees both signatures forge.
The rules, as built after the adversarial review of 2026-12-09 (NL-1445):

- **One store, bound at construction.** `IShrincsService` and `IP2mrSigner` take no counter and no store: the
  SHRINCS service gets one `IShrincsCounterStore` when it is built (the container's), and a caller cannot pick
  another. A container without a store gets `UnconfiguredShrincsCounterStore`, which refuses everything; the
  node's container holds the database store (NL-1438, below), which refuses everything too unless the
  experimental gate is open. The in-memory store is internal, for tests.
- **Missing state is a refusal, never a fresh start.** A key has state only after `RegisterKeyAsync`, called once
  when the key is generated. A claim for an unregistered key, or over a missing, empty, foreign or damaged
  journal, throws `ShrincsStateException`, whatever the exhaustion policy. Signing statelessly then is a separate,
  explicit call (`SignPqcStateless`, `BuildPqcStateless`, the probe's `--stateless`).
- **The claim is committed before the signature exists**, with the digest of the message
  (`SHA256(len(ctx) ‖ ctx ‖ message)`).
- **The same message again gets the same counter.** Stateful signing is deterministic, so re-signing a message
  (a retransmission, a rebroadcast) returns the same signature and spends nothing; another message always gets a
  new counter. For hybrid keys the elliptic-curve parts take their auxiliary randomness from the key and the
  message (`HMAC-SHA256(key, "nltg/p2mr/aux" ‖ message)`), so the bytes SHRINCS signs are the same again.
- **Nothing is claimed before everything else is checked**: context length, tree size, the leaf, the funds, and
  that the key has a counter for every input (`peek + inputs <= capacity`). An estimate
  (`P2mrSpendBuilder.EstimatePqcAsync`, the probe's `--dry-run`) claims nothing.
- **A failed broadcast still burns its counters.** That cannot be avoided: the signature existed. Keep the built
  transaction and send those bytes again; building again budgets the fee for the next counters, which is another
  transaction.

`FileShrincsCounterStore` (the tools' store) is an append-only journal: a header, one `key` line per registered
key, one `claim <key> <counter> <digest>` line per claim, each flushed to disk before the claim returns. Nothing is
rewritten or renamed, so no older state can reappear after a crash; the next counter is the largest claimed plus
one (duplicate lines and upper-case keys cannot lower it); a last line without its newline is a claim that never
returned and is dropped; a damaged line elsewhere refuses. Processes are kept apart by a lock file created
exclusively, not by share modes or advisory locks; a lock left by a dead process refuses until a human removes it.

### The database counter store (NL-1438, as built)

It follows `IChannelSignerGuardStore` (NL-1345) and `IChannelKeyIndexStore` (NL-1388).

**Tables** (migration `AddShrincsCounters`, all three providers):

- `ShrincsCounters`: `PublicKey` (48 bytes, primary key), `NextCounter`, `StatelessOnly`, `StatelessOnlyReason`.
  One row per key registered in this database. `NextCounter` only rises, the mark is never cleared, no row is
  deleted.
- `ShrincsCounterClaims`: `PublicKey`, `Counter` (together the primary key), `MessageDigest`, a unique index on
  (`PublicKey`, `MessageDigest`), a foreign key to the counter row. One row per counter handed out, insert only.

**Code.** Domain ports `IShrincsCounterDbRepository` (behind `IUnitOfWork.ShrincsCounterDbRepository`; the
interface default throws, so a wrapper that forgot it refuses to sign; `UnitOfWork`, `CrashingUnitOfWork` and the
harness's `HookedUnitOfWork` forward it) and `IShrincsRestoreGuard`; `ShrincsCounterDbRepository` and the
singleton `ShrincsCounterDbStore` (`IShrincsCounterStore` and `IShrincsRestoreGuard`; one scope per call) in
Infrastructure.Repositories `Database/Crypto/`. `IShrincsCounterStore` itself is unchanged.

**A claim** is one transaction through `FencedWrite`:

1. A write to the key's row that changes nothing (`SET NextCounter = NextCounter`). It takes the row's write lock
   (the database's in SQLite), so claims of one key run one after the other across connections and processes. No
   row: refused, the key was never registered here.
2. Under the lock the row is read and checked: marked `StatelessOnly` is refused; a negative counter, or a
   highest claimed counter other than `NextCounter - 1`, is refused as damaged (a counter set back, claims gone).
3. A claim row with the same digest: its counter is returned and nothing is written (the idempotent re-sign of
   the file store's digest rule; stateful signing is deterministic, so it is the same signature).
4. No counter below the capacity: null (exhausted).
5. Otherwise `NextCounter = c + 1 WHERE NextCounter = c AND NOT StatelessOnly`, which must change one row, and
   the claim row (`c`, digest) is inserted. The claims' primary key makes a counter claimed twice a constraint
   violation whatever the code above did.
6. `INodeWriteFence.CheckSaveAsync` on that transaction, then the commit. A refusal rolls everything back. The
   fence is asked for a claim that only reads too: a fenced process gets no counter, new or old.

Two rules around it (review fixes, 2026-12-10):

- **A context of its own.** Every write of the repository refuses when its context already has an open
  transaction or staged changes. Inside a caller's transaction the claim would not be committed when the call
  returns, so a rollback after the signature would hand the counter out again, and the claim's save would flush
  the caller's changes. The store opens a scope per call.
- **Durable when it returns.** On Postgres every write transaction runs `SET LOCAL synchronous_commit = on`,
  whatever the session or server default is (proved against a session set to `off`). SQLite runs
  `synchronous=FULL`. On SQL Server the database must not force delayed durability
  (`DELAYED_DURABILITY = FORCED`); that is not checked.

**In `ShrincsService`.** With a node write fence every signature, stateless ones included, asks
`CheckEffectAsync(Sign)` first, as `LocalLightningSigner` does: a fenced process signs nothing and is refused
before it claims. After the claim is committed the service asks the store once more
(`IShrincsSigningGate`): a restore detected between the claim and the signature still stops the signature (the
counter is lost either way).

The claim is committed when `ClaimAsync` returns, which is before `ShrincsService` signs. A crash after the
commit burns the counter: after the restart another message gets the next one, and only the message it was
claimed for can still use it. Counters are gap-free and never decrease.

**Registration.** `RegisterKeyAsync` inserts the row once, for a key generated just now. A key that has a row in
any state is refused. A claim or a peek for a key without a row is refused: never counter 0.

**Restore: `StatelessOnly`.** Counters must never come back from a backup. `IShrincsRestoreGuard` marks keys; a
marked key is refused by every stateful call (`SignStatefulAsync` with either exhaustion policy, the peek, a new
registration) and signs only through `SignStateless`. Every path found that brings back old state, or shows that
this database is older than the node's history, marks **every** key of the database
(`MarkAllStatelessOnlyAsync`, reasons in Application `Channels/Backup/ShrincsRestoreReasons`):

| Path | Where | When | If the mark fails |
|---|---|---|---|
| `restorechanbackup` (IPC 23) and LND gRPC `RestoreChannelBackups` | `ChannelRestoreService.RestoreAsync` | a channel is about to be restored, inside the key index hold, before anything is written | the restore aborts, nothing written |
| peer storage | `PeerStorageService.HandleRetrievalAsync` | a peer hands back a backup of ours naming channels the database lacks (the blob the operator then restores with `restorechanbackup`) | logged; see below |
| start-up backup check | `BackupFileKeyIndexGuard.RaiseAsync` | `channel.backup` holds channels the database lacks | logged; see below |
| data loss | `ChannelReestablishMessageHandler.PersistDataLossAsync` | a peer's `channel_reestablish` proves our state is older than its own (the only detector of a database rolled back to a snapshot); the mark is asked for **before** the channel's data-loss flag is saved | logged; written after a restart, see below |
| a saved data-loss flag | `ShrincsCounterDbStore`, before the first counter of a process | a channel that is not Closed or Stale carries the data-loss flag (a proven data loss or a restored recovery channel) while a key may still sign statefully: an earlier mark was never written | nothing is handed out until the check passes |
| a key with unknown history | `IShrincsRestoreGuard.ImportStatelessOnlyAsync` | any key not generated just now (an imported or re-derived key, a key of a restored channel): the caller's duty; nothing in the node imports SHRINCS keys yet | the import fails |

A mark that cannot be written (a fenced process, a database error) latches the store: from the moment a restore
is detected until a mark is committed, this process hands out no counter at all. Marks that run at once never
reopen it for each other: each has a sequence number, and the store is open only when none is pending and the
latest failure is older than the latest commit. The latch is memory; what survives a restart is the evidence. The
backup file and the peer's copy are found again by their detectors. A proven data loss is seen only once (a
Failed channel is answered with its error from then on), so its flag on the channel row is the evidence: the
store reads it before the first counter of every process and marks then. Until that channel is Closed, every
start marks the keys registered since, which is the cautious side: a node with an unresolved data loss has a
database it cannot trust.

A database without a key that may still sign statefully needs no write: the mark is one plain read, without a
transaction or the fence, so `restorechanbackup` on a node that never used SHRINCS is not held up by it. With
such a key the restore still fails closed. Marks are written under the fence, but the guard is not behind the
experimental gate: marking only ever takes signing away.

**Replication (a requirement on the host).** A counter that was committed and then lost is a key used twice, and
nothing in one database can see its own missing tail. `SET LOCAL synchronous_commit = on` makes the claim wait
for the primary's flush and for a synchronous standby when one is configured; it cannot make an asynchronous
replica current. **Stateful SHRINCS signing requires that no instance is ever promoted from an asynchronous
replica, and that no database is restored from a snapshot, without marking every key stateless-only first**: run
synchronous replication (a quorum that includes every promotable standby) or do not promote. This is the durable
commit rule of `INodeWriteFence` (NL-1378), with a worse failure: there a lost write loses a state, here it
gives away a key. A guard that would find such a replacement by itself (a database generation checked against a
file on the host) is designed and not built: NL-1457.

What the marks do not cover (NL-1457): a database restored from a snapshot, or a standby promoted from an
asynchronous replica, is seen only when one of the detectors
above fires (no channel proves data loss on a node without channels), and a restore into a **fresh** database has
no rows to mark, so whatever re-derives the keys of restored channels must import them with
`ImportStatelessOnlyAsync` and never register them. The channel key index raise (NL-1392) keeps new channels on
new indexes, hence new keys.

**In the node.** `AddRepositoriesInfrastructureServices` replaces `UnconfiguredShrincsCounterStore` with
`ShrincsCounterDbStore`, which is behind the experimental gate: it registers keys and hands out counters only
with `Shrincs:CounterStore=Database` (`ShrincsOptions`) **and** `Features:AllowExperimentalFeatures=true`.
Without both, which is the default, every call refuses before any database access, as before. The section is
validated at the start and by `--check-config`: `Database` without the feature gate, or an unknown store, is an
error. The config template writes `"Shrincs": { "CounterStore": "None" }`. Nothing in the node calls the SHRINCS
service.

**Proofs.** `Integration.Tests/Persistence/ShrincsCounterStoreProof`, run on a SQLite file
(`ShrincsCounterStoreSqliteTests`) and on Postgres (`Docker/ShrincsCounterPostgresTests`, cluster suite
`postgres`), every "process" a service provider with connections of its own: two processes racing claims (four
workers, shared and own digests: one counter per digest, no counter twice, no gap), a crash between claim and
sign, a fenced process (no new counter, no old counter, no registration, no signature, nothing written), the
idempotent re-sign, an exhausted key, a key registered twice, an unregistered key, a damaged row, stateless-only
keys, the closed gate, the latch, and the service signing through the database; since the review also a mark of
everything racing claims in two processes, eight registrations of one key at once, a write inside a caller's
transaction or unit of work, a failed data-loss mark written after the restart, a closed data-loss channel, a
database without stateful keys under a refusing fence, and (Postgres) `synchronous_commit` inside each write
transaction of a session set to `off`. `ShrincsCounterDbStoreLatchTests` drives concurrent marks by hand. The
restore hooks have unit tests in Application.Tests; the gate and the validation in `NodeServiceExtensionsTests`
and `ConfigurationCheckTests`; the fenced signature and the gate after the claim in `ShrincsServiceTests`.

For channel keys §8.3 ties the counter to the commitment number as well; that is P3 work.

### P-521 is not constant-time: a hard blocker (NL-1436)

`P521Schnorr` runs on `BigInteger`. **No node-side code may sign with P-521 at a time or on a message a peer
chooses until NL-1436 is fixed.** Where P-521 signs today:

- the probe: the `ecc` leaf and the hybrid leaf, when its operator runs `send`;
- the py-pqln peer: only a cooperative close through the funding output's ECC leaf (`funding_ecc`). A close we
  start through that leaf is our operator's choice. A close the **peer** starts through it is refused unless the
  node runs with `--allow-ecc-close` (the interop fixture sets it for the one scenario that needs it). The
  `payment_ecc` key never signs: we sweep `to_remote` through its SHRINCS leaf.

## 8. P3: an experimental P2MR channel type (design only)

Goal: a channel whose funds on chain are safe against an attacker who can break secp256k1 (and P-521), between two
NLightning nodes on SHRINCSNET, behind an experimental feature bit and `Features:AllowExperimentalFeatures`. It is
a new channel type, not a change to existing ones. Hard problems, with a proposed answer for each:

### 8.1 Funding output: 2-of-2 as a script leaf

There is no key path and SHRINCS cannot aggregate, so the funding output is a P2MR tree whose commitment leaf is
`<key_a> OP_CHECKSIGVERIFY <key_b> OP_CHECKSIG` (PQC leaf version, keys in lexicographic order). A tree needs two
leaves or more. Options for the second leaf:

1. the same 2-of-2 over a **separate pair of SHRINCS keys** used only for cooperative close and splices, so those
   never spend the commitment keys' one-time budget (recommended);
2. an ECC 2-of-2 (two 98-byte keys) for cheap closes until the Tripwire (2 x 197 bytes instead of 2 x 549 or more),
   at the price of a classical spending path on the funding output;
3. the same leaf twice (what the Tripwire output does).

Witness of a commitment spend with 0x01 keys at their first counters: two signatures of 549 bytes, a 102-byte
script and a 33-byte control block, about 1,244 weight units against 222 for today's P2WSH 2-of-2.

### 8.2 Revocation without key tweaks: a hash preimage

BOLT 3 revocation and per-commitment keys are sums and products of secp256k1 points; hash-based keys have no such
structure. Proposal: keep the BOLT 3 **shachain of per-commitment secrets** (it is hash-based already and the
peer stores it in 49 slots) and replace the revocation key by a hash lock plus a static key:

- `revocation_hash_n = SHA256(per_commitment_secret_n)`; `next_per_commitment_point` becomes
  `next_revocation_hash` (32 bytes).
- Every revocable output of a commitment has a leaf
  `OP_SHA256 <revocation_hash_n> OP_EQUALVERIFY <peer_revocation_key> OP_CHECKSIG`. The peer learns the preimage in
  `revoke_and_ack` and checks it against the hash it holds (in place of the point check). The static key keeps a
  third party from using a preimage it sees in the mempool.
- The other keys (delayed, HTLC, payment) are static per channel; a script is unique per commitment through its
  revocation hash, which the resolvers store with the revocation log.
- A 32-byte SHA-256 preimage keeps 128 bits against Grover. `OP_SHA256` and `OP_EQUALVERIFY` are in the verifier.

### 8.3 One-time keys per commitment and per HTLC, and exhaustion

Every `commitment_signed` signs the peer's commitment with our funding key: one one-time key per update. BOLT 3
also signs one HTLC transaction per HTLC per commitment. A single-tree FXMSS key has only as many one-time keys as
key generation computed (2^16: 22 s today, 2^20: minutes), and the SHRINCS draft itself says a busy channel
exhausts any practical tree.

- **No pre-signed HTLC transactions** (recommended for the experiment). The `to_self_delay` moves into the HTLC
  outputs (the offerer's timeout leaf `<cltv_expiry> OP_CLTV OP_DROP <to_self_delay> OP_CSV OP_DROP <key>
  OP_CHECKSIG`, the receiver's success leaf with the same CSV). A commitment then costs exactly one signature per
  side whatever the HTLC count, and `commitment_signed` carries no HTLC signatures. Price: the receiver must go on
  chain `to_self_delay` earlier, so `cltv_expiry_delta` and `min_final_cltv_expiry` grow by `to_self_delay`.
- **Which path signs commitments.** (a) Stateful with a balanced tree and cached leaves: 800 to 860 bytes per
  signature, a hard budget, a re-key by splice when it runs low. (b) Stateless: no state and no budget in practice
  (2^40), 5,778 bytes per `commitment_signed`, about 1 s per signature in our code (1.7 million compressions; a
  tuned implementation is far faster), and a force close carries one stateless signature (the peer's) plus one
  stateful one (ours, made at broadcast), about 1.6 k vB. The draft's authors intend (b) for Lightning. Decide by
  measurement (open question 2).
- **Counter = commitment number.** For (a), the counter of the signature on the peer's commitment n is n plus an
  offset, and the durable claim records `(counter, sighash)`: the same digest again returns the same signature
  (stateful signing is deterministic, so a byte-identical retransmission after a reconnection is safe), another
  digest at a spent counter is refused. This rides on what the channel already persists before sending
  (`SentCommitDiff`, the signer guards) and on `channel_reestablish` data-loss detection: a node that is behind
  already must not sign.
- **Exhaustion.** Below a low-water mark the node stops adding HTLCs and splices to fresh keys (or closes
  cooperatively); the last counters are reserved for the close. A key marked `StatelessOnly` (restore, doubt)
  signs statelessly or only closes.

### 8.4 Variable-length signatures on the wire

`commitment_signed.signature`, `closing_complete`/`closing_sig`, `funding_created`/`funding_signed` and
`tx_signatures` assume 64 bytes. P2MR signatures are 549 to 5,974 bytes. Proposal: TLVs in an experimental range,
as simple taproot channels did for partial signatures: `p2mr_signature` (the signature as on the stack, hash type
included) on each of those messages, the fixed field zeroed; `open_channel`/`accept_channel` TLVs for the P2MR
public keys (funding, close, revocation, delayed, HTLC, payment: 49 to 147 bytes each) and `next_revocation_hash`.
With 0x07 hybrid keys the legacy 33-byte basepoint fields can carry the secp256k1 parts. With pre-signed HTLC
transactions, 483 signatures of 549 bytes would not fit a 65,535-byte message: one more reason for §8.3's first
bullet. Gossip v1 cannot prove a P2MR funding output, so these channels are unannounced.

### 8.5 Weights, fees and dust

- Commitment (two balance outputs, one anchor): about 1,960 WU (490 vB) with 0x01 keys, 2,550 WU with 0x07 keys,
  against 1,124 WU for an anchors commitment; each HTLC output adds 172 WU as today.
- An HTLC claim through a three-leaf output is about 750 WU of witness plus the input: roughly 225 vB against 140 or
  so today, so the trim threshold (an HTLC not worth claiming) and `max_dust_htlc_exposure` rise by about that
  factor. The relay dust limit of a witness v2 output is that of any unknown witness program (330 sat at 3 sat/vB).
- Proposal: zero-fee **v3 (TRUC) commitments with one pay-to-anchor output**, paid for by a child (the fork is
  Core 32.1, which relays both). No `update_fee`, no anchor keys and no anchor signatures; to be confirmed against
  the fork's policy (open question 5).
- Sweeps and claims sign once with `SIGHASH_SINGLE|ANYONECANPAY` (0x83) and get their fee from wallet inputs, so an
  RBF bump never costs a one-time key. Wallet fee inputs may stay secp256k1 outputs.

### 8.6 BOLT 5 resolvers

A resolver set for the channel type next to `LocalCommitResolver`, `RemoteCommitResolver` and
`RevokedCommitResolver`: script-path spends of P2MR leaves, the delayed and HTLC leaves of §8.2 and §8.3, the
revocation leaf (preimage from the shachain, our static revocation key), preimage extraction from a P2MR witness
(`signature, preimage, script, control block`), no second-level outputs at all. The commitment number keeps its
obscured encoding in locktime and sequence. Every on-chain signature takes a counter from a static per-channel
key, so each needs a counter row and a budget (small: a force close signs a handful of times).

### 8.7 What stays secp256k1

Node ids, the BOLT 8 transport (ECDH), gossip signatures, the Sphinx onion, BOLT 11 and BOLT 12 signatures. The
channel type protects **funds on chain**, not privacy or the peer link: an attacker who breaks secp256k1 can
impersonate a node and read onions, but cannot sign a commitment, a close or a penalty. Channel keys must come from
the seed through hashes only, never from secp256k1 scalars.

## 9. py-pqln interop: the concrete reference for the channel type

`github.com/ZeusLN/py-pqln` (branch `master`, commit `d5737a3c4f7448cd0bc81eddb061c688c2c88959`, MIT, Python
standard library plus the functional test framework of the SHRINCSNET fork) is a working prototype of a
Poon-Dryja channel signed with SHRINCS over P2MR. All of it was read (`pqln/{node,channel,scripts,keys,chain,
wallet,fw,cli}.py`, `tests/e2e_regtest.py`, `tools/`, `docs/hybrid-keys.md`) and treated as data; its own e2e
passes here against a native build of the fork's bitcoind. Its design replaces §8 as the concrete starting point.
`tools/NLightning.Pqln` is a compatible peer (NL-1441) and `test/NLightning.Pqln.Tests` proves it (NL-1442).

### 9.1 Peer protocol (not BOLT)

JSON objects, one per line, over plain TCP; py-pqln binds 127.0.0.1. Byte strings are lower-case hex. Every
message but `init` carries `channel_id` (64 hex characters chosen at random by the opener, not derived from the
funding outpoint). A message for an unknown channel is dropped unless it is `open_channel`.

| Message | Fields |
|---|---|
| `init` | `node_id` (`SHA256(seed ‖ "pqln/node_id")`, hex), `network` (`regtest` or `signet`); sent by both sides at once, a mismatch ends the connection |
| `open_channel` | `funding_sat`, `feerate` (sat/vB, for the channel's life), `dust_limit` (546), `to_self_delay` (the delay the sender imposes on the receiver), `keys` (seven public keys by role), `first_revocation_hash` |
| `accept_channel` | `to_self_delay`, `minimum_depth`, `keys`, `first_revocation_hash` (accepts need `funding_sat` of 20,000 or more) |
| `funding_created` | `funding_txid`, `funding_vout`, `sig` (for the accepter's commitment 0) |
| `funding_signed` | `sig` (for the opener's commitment 0); only then is the funding broadcast |
| `channel_ready` | `next_revocation_hash` (for commitment 1), sent at `minimum_depth` after the funding output was checked on chain |
| `update_add_htlc` | `id` (must be the next id of the channel), `amount_msat`, `payment_hash`, `cltv_expiry` |
| `update_fulfill_htlc` / `update_fail_htlc` | `id`, `preimage` for a fulfill; only the receiver of an HTLC settles it |
| `commitment_signed` | `sig`, `htlc_sigs` (HTLC id as a string → signature) |
| `revoke_and_ack` | `secret` (of the commitment just replaced), `next_revocation_hash` (for commitment n + 2) |
| `shutdown` | `scriptpubkey` |
| `closing_signed` | `fee_sat`, `leaf` (`pqc` or `ecc`), `sig` |
| `error` | `message` |

Missing: `channel_reestablish`, `update_fee`, anchors, gossip, onion, routing, any size limit. Payments are single
hop: an invoice is `pqln:<node_id>:<msat>:<payment_hash>`, the payer uses `cltv_expiry = height + 40`, the payee
fulfills when the amount covers the invoice and the expiry is 10 blocks away or more, else it fails the HTLC.

**Update rounds are serialized.** The proposer sends its updates and a `commitment_signed` (for the peer's next
commitment); the responder verifies, stores its new commitment and answers `revoke_and_ack`, then its own
`commitment_signed`; the proposer answers `revoke_and_ack`. One payment is two rounds (add, then the payee's
fulfill), so each side's commitment number rises by 2 per payment. Proposals that cross fail the round.

**Cooperative close:** `shutdown` both ways (no HTLCs), then the initiator sends `closing_signed` with the fee it
computed and the leaf it chose; the responder recomputes the fee (it must be equal), verifies, signs, broadcasts
and answers `closing_signed`. No fee negotiation.

**Control port:** one JSON line `{"method", "params"}` per connection: `getinfo`, `connect`, `open`,
`listchannels`, `invoice` (optionally `hold`), `pay`, `payasync`, `close`, `forceclose`, `cheat`, `pqaddress`.

### 9.2 Keys and derivation

Per channel and side, from the 32-byte node seed and a per-node channel index (4 bytes, big-endian):

| Role | Kind | Derivation | In scripts |
|---|---|---|---|
| `funding`, `htlc`, `delayed`, `payment`, `revocation` | SHRINCS, balanced tree of depth 8 (structure `01 08`) | `shrincs_keygen(SHA384(seed ‖ "pqln/shrincs/" ‖ role ‖ index))` | 49 bytes: `0x01` ‖ key |
| `funding_ecc`, `payment_ecc` | P-521 | the reference `generate_key(SHA256(seed ‖ "pqln/p521/" ‖ role ‖ index))` | 66 bytes |
| per-commitment secret n | 32 bytes | `HMAC-SHA256(SHA256(seed ‖ "pqln/percommit/" ‖ index), n as 8 bytes big-endian)` | `revocation_hash_n = SHA256(secret_n)` |

Nothing is tweaked per commitment: keys are static, and a script is unique per commitment only through its
revocation hash. Our peer uses the same derivation, so one seed gives the same keys in both implementations (a
vector test).

### 9.3 Script trees, byte for byte

Scripts as the framework's `CScript` encodes them: keys and hashes as direct pushes (`0x31` + 49 bytes, `0x42` + 66
bytes, `0x20` + 32 bytes), integers 1 to 16 as `OP_1`..`OP_16`, other integers as minimal little-endian pushes (so
`32` is `01 20`). A tree given as `[a, b]` is one branch; `[a, [b, c]]` puts `a` one level deep and `b`, `c` two
levels deep. Leaf version 0xc2 unless marked ECC (0xc4).

| Output | Leaves |
|---|---|
| funding | `pqc`: `<A> OP_CHECKSIGVERIFY <B> OP_CHECKSIG` (`31 A ad 31 B ac`, 102 bytes) with A, B the SHRINCS funding keys in byte order; `ecc` (0xc4): the same with the P-521 funding keys in the order of their owners' SHRINCS keys |
| to_local, and the output of every HTLC transaction | `delayed`: `<delay> OP_CHECKSEQUENCEVERIFY OP_DROP <delayed> OP_CHECKSIG`; `revoke`: `OP_SHA256 <revocation_hash> OP_EQUALVERIFY <counterparty revocation> OP_CHECKSIG` (`a8 20 H 88 31 K ac`) |
| to_remote | `pqc`: `<payment> OP_CHECKSIG`; `ecc` (0xc4): `<payment_ecc> OP_CHECKSIG`. No CSV |
| offered HTLC (on the offerer's commitment) | `success`: `OP_SIZE 32 OP_EQUALVERIFY OP_SHA256 <payment_hash> OP_EQUALVERIFY <counterparty htlc> OP_CHECKSIG`; then `[timeout, revoke]` with `timeout`: `<holder htlc> OP_CHECKSIGVERIFY <counterparty htlc> OP_CHECKSIG` |
| received HTLC | `success`: `OP_SIZE 32 OP_EQUALVERIFY OP_SHA256 <payment_hash> OP_EQUALVERIFY <holder htlc> OP_CHECKSIGVERIFY <counterparty htlc> OP_CHECKSIG`; then `[timeout, revoke]` with `timeout`: `<cltv_expiry> OP_CHECKLOCKTIMEVERIFY OP_DROP <counterparty htlc> OP_CHECKSIG` |

Witnesses: 2-of-2 leaves take `<sig of second key> <sig of first key>`; the received-HTLC success leaf takes
`<counterparty sig> <holder sig> <preimage>`; the revocation leaf `<revocation sig> <secret>`; a single-key leaf
with a preimage `<sig> <preimage>`. Every signature is over the P2MR message with SIGHASH_ALL and ends in `0x01`:
661 bytes for SHRINCS (`key_version` 1), 133 bytes for P-521 (`key_version` 0).

### 9.4 Transactions

All version 2. A snapshot names the parties "opener" and "accepter", so both sides build the same bytes.

- **Commitment n of a holder:** one input, the funding outpoint, with `nSequence = 0x80 << 24 | (o >> 24)` and
  `nLockTime = 0x20 << 24 | (o & 0xffffff)`, where `o = n XOR obscure` and `obscure` is the last six bytes of
  `SHA256(opener payment key ‖ accepter payment key)` (the 49-byte SHRINCS keys). Outputs: every HTLC whose
  `amount_msat / 1000` less its HTLC transaction fee reaches the dust limit; `to_local` and `to_remote` when the
  balance (`msat / 1000`, the opener's less the fee) reaches the dust limit; sorted by (amount, scriptPubKey,
  CLTV expiry), stably. Fee: `feerate x vsize` of the transaction with every untrimmed HTLC, **both** balance
  outputs and a witness of two 661-byte placeholders; the opener pays it or the update fails.
- **HTLC-timeout / HTLC-success:** one input (the HTLC output, `nSequence` 0), one output (the holder's `delayed`
  tree for that commitment), `nLockTime` = `cltv_expiry` for a timeout and 0 for a success, fee `feerate x vsize`
  with placeholder signatures (and a 32-byte preimage for a success), spent through the `timeout` or `success`
  2-of-2 leaf. `commitment_signed` carries one `htlc` key signature for each.
- **Closing:** the funding input with `nSequence 0xfffffffd`, each party's balance (the opener's less the fee) to
  its shutdown script when it reaches the dust limit, sorted by (amount, script); fee `feerate x vsize` of the
  fee-less transaction through the chosen leaf (1,008 sat for the SHRINCS leaf, 496 sat for the P-521 leaf at
  2 sat/vB).
- **Sweeps** (not shared between the peers): inputs with `nSequence 0xfffffffd`, or the CSV delay for a `delayed`
  leaf; `nLockTime` the largest CLTV of the inputs; one output. The **penalty** is one such transaction over every
  output of the revoked commitment: `to_remote` through our `payment` key, everything else through `revoke`.

Sizes at 2 sat/vB: commitment with two outputs 504 vB; HTLC-success 479 vB;
HTLC-timeout 469 vB; SHRINCS close 504 vB, P-521 close 248 vB; penalty over two outputs 528 vB; a preimage claim on
the peer's commitment 301 vB.

### 9.5 SHRINCS counter state

py-pqln keeps one JSON file per key (`keys/<index>-<role>.json`: secret key, public key, structure, `next`, and a
log of `[counter, SHA256(message)]`). `ShrincsSigner.sign` takes a lock, writes `next + 1` and the log line through
a temporary file, an fsync of the file, a rename and an fsync of the directory, **then** signs with the old
counter. It refuses at 256 (`StateExhausted`): the stateless path is never used, because every fee is sized for a
660-byte signature. A balanced tree makes every signature the same size, which is what makes fixed fees possible.

Use per channel and side: the `funding` key signs once per commitment it gives the peer (the open, then one per
round), once for a cooperative close and once to broadcast its own commitment; the `htlc` key once per HTLC per
commitment and once per HTLC transaction it broadcasts; `delayed`, `payment` and `revocation` only for sweeps. A
payment costs each side two `funding` signatures and one `htlc` signature, so **a channel lasts about 125
payments** before its funding keys are spent.

Our peer keeps the counters of all keys of the node in one journal (`FileShrincsCounterStore`, §7), made once
with the node's seed and bound to its SHRINCS service: a channel key is registered when it is generated, a claim
is flushed with the digest of its message before the signature exists, the same message again returns the same
signature, a key refuses at 256, and keys whose journal is gone refuse instead of starting over
(`PqlnCounterStateTests`, which also runs two processes over one journal).

### 9.6 Where it differs from the sketch of §8

| Topic | §8 sketch | py-pqln |
|---|---|---|
| Funding tree | SHRINCS 2-of-2, second leaf with separate SHRINCS close keys | SHRINCS 2-of-2 and a P-521 2-of-2 (ECC) leaf; closes may use either; one funding key for commitments and closes |
| Revocation | SHA-256 preimage leaf plus the peer's static key, over the BOLT 3 shachain | the same leaf; secrets by HMAC of the commitment number, the receiver stores every secret |
| HTLCs | no pre-signed HTLC transactions (delay folded into the outputs) | BOLT 3's shape: HTLC-timeout and HTLC-success, one more signature per HTLC per commitment |
| Signature path | stateful with the counter tied to the commitment number and a `(counter, sighash)` record, or stateless | stateful only, a plain counter per key with a digest log, 256 per key, no fallback |
| Fees | zero-fee v3 commitments with a pay-to-anchor output | fixed feerate for the channel's life, 661-byte placeholders, the opener pays, no anchors, no `update_fee` |
| to_remote | static key with a 1-block CSV (anchors rule) | no CSV, plus an ECC leaf |
| Keys on the wire | TLVs next to the BOLT fields | seven hex keys by role in JSON |
| Recovery | `channel_reestablish` with the existing data-loss rules | none: a restart during a round loses the channel |
| Limits | `max_accepted_htlcs`, reserve, dust exposure | none (no reserve, no HTLC count limit; dust 546) |

### 9.7 For a real BOLT extension: keep and change

Keep:
- the revocation leaf (hash preimage plus the counterparty's static key) and static per-channel keys;
- two leaves or more on every output, and unilateral paths through PQC leaves only;
- balanced trees for channel keys: constant-size signatures give constant weights and fees;
- the counter committed before the signature, with a digest per counter;
- party-neutral snapshots (opener/accepter), so both sides derive identical transactions;
- the obscured commitment number, the output ordering, the trimming rule by HTLC transaction fee.

Change:
- `channel_reestablish` and retransmission (stateful signing is deterministic, so re-signing the same commitment at
  the same counter is safe; a different one must be refused, §8.3);
- key budget: 256 signatures end a channel after about 125 payments; larger cached trees, a re-key by splice, or
  the stateless path for commitments (§8.3, open question 2);
- the per-HTLC signatures, or their cost: without HTLC transactions a commitment costs one signature;
- the shachain instead of storing every secret;
- anchors or zero-fee v3 commitments instead of a feerate fixed at the open;
- a channel reserve, `max_accepted_htlcs` (about 48 per direction fit a 65,535-byte `commitment_signed` at 661
  bytes), dust exposure limits;
- a penalty for the outputs of a revoked HTLC transaction: both implementations sweep only the commitment's own
  outputs, so a cheater whose HTLC transaction confirms first keeps that HTLC until its CSV delay (the `revoke`
  leaf is there, nobody uses it);
- BOLT 8 transport and binary TLVs; a channel id derived from the funding outpoint.

Observations on py-pqln itself (a prototype that says so): signature checks ignore the hash type byte; a message is
routed by `channel_id` alone, whoever sent it; parameters of `open_channel` are not range-checked. Our peer checks
the hash type, the owner of a channel, hex lengths and parameter ranges, verifies every transaction with the
library's P2MR verifier before broadcasting it, dials localhost only and refuses `cheat` outside regtest.

### 9.8 Interop results (P2MR regtest, 2026-12-09)

`scripts/run-pqln-interop.sh`: a native build of the fork's bitcoind (`d8b78453`), a real py-pqln node (`d5737a3`)
as a subprocess, our peer in the test process. Eleven scenarios, all green in four runs in a row (about 2
minutes each). Txids of the third run (regtest, so they exist only in that run's chain):

| Scenario | Result |
|---|---|
| (a) we open 1,000,000 sat, pay 200,000 and get 50,000 back, we close through the SHRINCS leaf | closing `5a360fc3a2a39041dbd0d10e1abf3a3e2ed68830b87df862d9667bd8087197ee` (504 vB), outputs 150,000 / 848,992; both at commitment 4 |
| (a) we open, py closes through the ECC leaf | closing `325025af43db0935dc559702be47bf3282de75d14198895b9afae0a3ee8a36d3` (248 vB), two P-521 signatures |
| (b) py opens, pays 200,000 and gets 50,000 back, py closes (SHRINCS leaf) | closing `87490c8ac3679c49179b88ab12c522f494b0f5e00d41e6043222e5ba6059e260` (504 vB) |
| (c) we force close | commitment 2 `cbeb38a7ef25fdea806d0f8c51033f9b0eeca9002dd11d8ba69508333da207f1` (504 vB); py's to_remote sweep `61dc87a45b3a81f5fe9dc846bf36c83df4e70846ae26dac9e514b2eb780cfdb6`; our to_local sweep after 6 blocks `ec159b506d5675f556e7db3cc886c3970a302a605caade5554054aa62a216df2` |
| (c) py force closes | commitment 2 `24916efa362c599d1e3561ef5c12e87f8358e6e862eefa56d576341e531156c1`; our to_remote sweep `1672d351e867a85db443e7b06626de0a8d348ee6ccb8e4fb83bb7639511c2e24`; py's to_local sweep `5168cc53ecd4be8de0cd2bf16df270206b23c4da758782f796f8287c2d8b2c71` |
| (d) py broadcasts its revoked commitment 2 | `88337760f390d64d170f63a067ceff7d54d83d841eba580779210e1977c69331`; our penalty `e240a6b474727b2da1dbd6540144da37686342deb91aff2ec3a2482ec1ba0e77` (528 vB, 2 inputs) takes 797,936 of 800,000 sat |
| (d) we broadcast our revoked commitment 2 (a regtest test command) | `ce1133d8dfb5f8fe195d02737b475667f5235d8739620a6067087d5b6291c11f`; py's penalty `b9dfa90f8a3dcfa5d47010a1b44c6a333a90443fece0d969a1f19287de137cc3` takes 797,936 sat |
| (e) we hold an HTLC and force close | commitment 1 `a14896d3e92a8b60832deaa63abd994019a527b2e976e356562ff3241c7ddb17`; our HTLC-success (py's pre-signature) `c96b6ddd8c1ff10b3cf26166995796bfa881832cb1865a0af273d451acaf9a0d` (479 vB); its output swept after 6 blocks `ca25fbe56359d71afbdd4cd38ed1bffd68089364d4fdf730ee6408d1707cdd45` |
| (e) py holds an HTLC and force closes (py-pqln's own scenario 4) | commitment 1 `6ce2c1e57fdf383e5d418f73ef7caf61f997a393457f1241d4df0abce19dfea4`; py's HTLC-success with our pre-signature `9ab0a717deb7a82ca1bd77aaf40a038f6867a5e063cd9e08f0e78892959bab0f`; swept `761cb5981c7c2f6daff37285096eb3e9d2e018b28b8ab7dceec03f7eff8e76f4` |
| (e) py force closes with an HTLC we hold | commitment 1 `3a8887c20e6728343da0c4e7fb9a1d7c4797898811cdf8a37a3ef9cfb5e7f0a6`; our claim with the preimage `eb9271de01acddfee8bd381877346b538ab87f7e0f16444a5353b38224cad055` (301 vB) |
| (e) py is stopped, we force close with an HTLC we offered | commitment 1 `3b205ccd659d22846572488a577c33632c2ca50430a677bbc9a95838644102c7`; our HTLC-timeout at its expiry (height 152) `c298ee5842b2cfc46b5b41892dab808b04874c4fd35e49570a195a2dfe87ff0b` (469 vB); its output swept `a51b5a82481cac740c73113ce1d227c60b1db6518722c42827d3a828af7b410d` |

Not covered: py-pqln's HTLC-timeout against us (it needs a receiver that holds an HTLC without its preimage),
`--pq-wallet` (P2MR-funded) opens, SHRINCSNET itself (regtest only), restarts during a round (neither side
supports them).

Besides the live runs, `PqlnVectorTests` (33 cases, in the normal `dotnet test`) rebuilds from vectors py-pqln
itself wrote: both sides' keys and node ids from seeds, the funding tree, eight commitments with their HTLC
transactions, fees, leaf scripts and Merkle branches, four closing transactions, the per-commitment secrets, and
one stateful SHRINCS and one P-521 signature per side, byte for byte.

## 10. Phases

| Phase | State | Content |
|---|---|---|
| P0 crypto | built (NL-1431, NL-1432) | P-521 Schnorr, SHRINCS, the combiner, the counter port and two stores |
| node pieces | built (NL-1437, NL-1438) | the cached signer (§4), the database counter store under the write fence with the restore marks (§7); follow-ups NL-1456..NL-1458 |
| P1 scripts | built (NL-1433) | output, addresses, tree, control block, sighash, spend verifier |
| P2 wallet | built as a tool (NL-1434) | spend builder, network constants, `p2mr-probe`, live proof; follow-ups NL-1436..NL-1439 |
| P3 channel type | design (NL-1435) | §8; not scheduled |
| py-pqln interop | built (NL-1440..NL-1442) | §9: design record, the compatible peer `tools/NLightning.Pqln`, vector tests and the regtest interop harness; follow-ups NL-1443, NL-1444 |
| Hierarchical wallet | built (NL-1446) | §12: one seed, a new address per receive and change, counters after a restore, ECC exposure and sweep, live proof; follow-ups NL-1447, NL-1448 |

## 11. Open questions

1. **Which rules survive.** The network follows a sketch that is still moving. What is the trigger to re-pin and
   re-run the vectors, and who watches the branch?
2. **Stateful or stateless commitments** (§8.3): the cached signer is measured (§4: 0.15-0.2 ms stateful at any
   depth, 120-155 ms stateless), so stateful signing is fast enough for a channel and the limit is the tree's
   size and its rebuild time. Is a re-key by splice acceptable as the normal end of a tree?
3. **The ECC leaf on the funding output** (§8.1 option 2): cheaper closes against a classical spending path until
   the Tripwire. Default off?
4. **No second-level HTLC transactions** (§8.3): is the larger `cltv_expiry_delta` acceptable for an experimental
   channel type, or do we want BOLT 3's shape with its signature cost?
5. **TRUC and pay-to-anchor on SHRINCSNET**: does the fork's policy relay a zero-fee v3 parent with a P2MR child?
6. **Watchtowers**: a penalty needs a signature of our static revocation key, so a pre-signed penalty per
   commitment would cost one one-time key each. A tower key as a third leaf?
7. **Counter state and backups**: `StatelessOnly` is set by every restore path found (§7). Is that enough, or do
   we also want the peer to hold our counter (peer storage) to detect a rollback before signing (NL-1457)?
8. **Hybrid or SHRINCS-only keys** for channels: 0x07 adds 196 bytes per signature and two more keys to manage, and
   protects against a break of SHRINCS (a draft) as long as an elliptic curve holds.
9. **P-521 arithmetic**: keep the BigInteger code (slow, not constant-time), port a fixed-limb implementation, or
   take BouncyCastle for all builds?
10. **Node on SHRINCSNET**: a daemon preset (`--network shrincsnet`, as Mutinynet) needs the fork's bitcoind;
    worth it before P3 starts?

## 12. The hierarchical wallet (NL-1446)

The single-address probe of §6 reused one address and kept three random key sets in a file. This is its
replacement: `Infrastructure.Bitcoin/P2mr/Wallet/` (library, experimental, used by nothing in the node) and the
`wallet-*` commands of `tools/NLightning.P2mrProbe`. One seed, a new address for every receive and every change
output, and counters that are never guessed.

### 12.1 Key derivation (scheme version 1)

The master seed is 32 to 64 random bytes and is used as a BIP 32 seed (`HMAC-SHA512("Bitcoin seed", seed)`), so the
hierarchy is HMAC-SHA512 at every step. Every secret of the address `(account, chain, index)` comes from the private
key `k` (32 bytes) of an all-hardened path:

```
m / 360' / coin' / account' / chain' / index' / role'
```

- `360'`: the purpose step the reference wallet's examples use for hash-based keys. `coin'` is `1'` on every test
  network. `chain'` is `0'` for receive and `1'` for change.
- `role'` separates the six secrets of one address:

| role | Secret | Derived from `k` as |
|---|---|---|
| `0'` | SHRINCS key of the SHRINCS-only leaf | key generation seed = first 48 bytes of `HMAC-SHA512(key = "bdk SHRINCS seed", msg = k)` |
| `1'` | SHRINCS key of the hybrid leaf | the same, from its own `k` |
| `2'` | P-521 key of the hybrid leaf | `int(H(0x00 ‖ k) ‖ H(0x01 ‖ k)) mod n`, `H` = SHA-512 tagged `P521Schnorr/keygen`; zero refused |
| `3'` | secp256k1 key of the hybrid leaf | `k` itself |
| `4'` | P-521 key of the ECC leaf | as `2'` |
| `5'` | secp256k1 key of the ECC leaf | `k` itself |

- The 48-byte SHRINCS seed is `sk_seed ‖ sk_prf ‖ pk_seed` (16 bytes each), the draft's key generation input. The
  structure is **unbalanced, depth 8**, and is part of the scheme because the public key depends on it: 9 stateful
  signatures (548 bytes first, about 16 more each time), then the stateless path. An address signs a handful of times at most.
- No secret is shared by two leaves or two indexes: every role and every index has a hardened child of its own.
  (The probe's version 1 key file shared one P-521 and one secp256k1 key between its hybrid and ECC leaf; that key
  set is retired, §12.6.)
- An address is the tree `[SHRINCS-only leaf, hybrid leaf (type 0x07), ECC leaf (98-byte key)]`, or the first two
  only (§12.4). Both forms use the same keys and give different addresses.

**Where it comes from.** `bdk-dev` (`88a2202a`) has the two primitives and nothing else: `shrincs::seed_from_xprv`
(the HMAC label and the 48-byte cut above, with the advice to use an all-hardened path such as `m/360'/0'/0'`) and
`p521::SecretKey::from_seed` (the tagged hash above). Both say "specific to this crate". It defines no layout
for accounts, chains, indexes or leaves, and `rust-miniscript-dev` derives nothing. So the primitives match the
reference wallet and **the path layout below `360'` is NLightning's own**. The reference has no fixed vectors for
either primitive: the match is by reading its code, and a test recomputes both formulas independently.

**Vectors** (seed `000102…1f`, coin 1, account 0; fingerprint = first 4 bytes of SHA-256 of the leaf's public key;
generated by our code, so they pin the scheme and do not prove it):

| chain / index | SHRINCS leaf | hybrid leaf | ECC leaf | address with the ECC leaf |
|---|---|---|---|---|
| 0 / 0 | `1301dc07` | `3bfc10b7` | `53141250` | `tb1z84sg8rk7tv5q3z33txdz0xdarnh8gfuj2rw3naezcszyzyryaesqn8jsk5` |
| 0 / 1 | `0e97d84a` | `e46727ee` | `fcc55d94` | `tb1z8enzcxer7n5pydjurum8aqw2tvvs4edwlf6uh47v20csl03tcgns7s27fc` |
| 1 / 0 | `7c93940c` | `85cbd667` | `d060cbfd` | `tb1zcfz0mt3l8vejynr8zya4lxtrsl5pga83h7ne75ge8qepnle9h0lqhmfnhr` |

`P2mrKeyDerivationTests` also pins the addresses without the ECC leaf.

### 12.2 Addresses and coin selection

- Every receive and every change output gets the next index of its chain. The index is saved (as a stateless-only
  address) before the address is returned; then its two SHRINCS keys are recorded in the counter journal and the
  address becomes stateful. A crash in between loses an index or leaves a stateless-only address, never a repeat.
- A spend takes **whole addresses**: all outputs of one tree together, exposed addresses first, then the largest,
  until the amount and fee are covered. Change goes to a new change address, taken only when there is change.
- Inputs of several trees are signed in one transaction by `P2mrWalletSpendBuilder`, each with its own keys and
  leaf. The capacity of every SHRINCS key is checked over all of its inputs before the first counter is claimed; a
  key that runs out signs the rest statelessly.
- The signed bytes are saved before they are sent. A refused or lost broadcast is repeated with the same bytes by
  the next sync, and its inputs stay held until the chain source has seen the spend.

### 12.3 Counters after a restore

Backup is the **seed file only**. The counter journal and `wallet.json` are never copied or restored: a copied
journal is the reuse this wallet exists to prevent.

A restore (`wallet-restore`, into an empty directory) scans both chains, both address forms, until 20 indexes in a
row have no history (confirmed or mempool). Then:

- every address found is **stateless-only**, for good: its counters are unknown;
- every index below the **horizon** (the end of the scanned range, last used + gap) is stateless-only too, used or
  not. This is stricter than "used keys only": the old wallet may have handed out an address that was not paid
  yet, and may even have signed for an output that never confirmed;
- new addresses start at the horizon, are recorded in a new journal, and sign statefully from 0;
- `wallet-sweep --kind stateless` rotates the old funds to a fresh address with stateless signatures.

A key the journal does not know, or a missing journal, is an error (`ShrincsStateException`), never counter 0. The
wallet only signs statelessly where its own state file says the address is stateless-only, or when asked to.

**After a restore the old directory must never sign again.** Two directories that each believe an index is fresh
would use its one-time keys twice. `wallet-retire` writes a `RETIRED` marker, and a retired directory never opens.
The restore's safety also rests on the chain source telling the truth about history (NL-1447).

### 12.4 ECC keys: exposure, and whether to keep the ECC leaf

A spend through the SHRINCS-only leaf publishes that leaf and the hashes of its siblings: no elliptic-curve key.
The wallet uses it by default.

- A **hybrid-leaf** spend publishes that leaf's P-521 and secp256k1 keys. The leaf still needs its SHRINCS
  signature, so the address is no weaker than through its SHRINCS-only leaf. Recorded (`HybridKeysRevealed`), not
  swept.
- An **ECC-leaf** spend publishes the two keys that alone spend every other output of that address. The address is
  marked `EccLeafRevealed` in the state file **before anything is signed**, the send reports the sibling outputs,
  `wallet-status` keeps reporting them, and `wallet-sweep --kind exposed` moves them through the SHRINCS leaf to a
  new address. Whole-address spending means there is normally no sibling; one appears when an address is paid again
  later, or when single outputs are chosen by hand (`--coins`). A restore reads the exposure back from the
  witnesses of the address's past spends.
- Because keys are per index and per leaf, an exposed address says nothing about any other address.

**Keep the ECC leaf by default; allow leaving it out per address** (`wallet-receive --no-ecc-leaf`).

- For keeping it: it costs little until used (at most one more 32-byte hash in the control block of another leaf). It
  is the only spending path that stays if SHRINCS, a draft, turns out to be broken or mis-implemented before a
  quantum computer exists. It is 197 bytes of signature against 549, and consensus retires it at the Tripwire.
- Against: an unused ECC leaf is a hidden hash and exposes nothing, so the risk is only in **using** it. A wallet
  that never intends to can leave it out and lose nothing but the fallback.
- So the leaf stays, the wallet never picks it on its own, and using it is an explicit `--leaf ecc` that flags the
  address. A restore scans both address forms, so the choice needs no backup.

### 12.5 Files

`~/.nltg/shrincsnet-wallet/` by default (`--wallet-dir`), outside any repository, directory mode 0700:

| File | Content | Lose it |
|---|---|---|
| `seed` | the master seed, hex, 0600 (refused when readable by others) | the funds |
| `shrincs-counters.state` | the counter journal of §7, one line per key and per claim | every address becomes stateless-only: restore into a new directory |
| `wallet.json` | addresses (public), the output cache, pending spends, the horizon | restore into a new directory |
| `wallet.lock` | held for the life of the process: a second process is refused | nothing |
| `RETIRED` | present once the seed was restored elsewhere | - |

The seed is not encrypted (a test-coin tool; NL-1448).

### 12.6 Migration of the probe wallet

`wallet-migrate-probe` swept the probe's address `tb1zukf3…crt7a` (6 outputs) into the new wallet's first receive
address through the probe's SHRINCS-only leaf, with the probe's own journal used where it was (counters 4 to 9).
Nothing of `.p2mr-probe/` was copied. The directory is kept and marked `RETIRED` once the sweep confirmed; its
`address` and `faucet` commands now refuse.

### 12.7 Live proof on SHRINCSNET (2026-12-09)

| Step | Transaction | Block | What it shows |
|---|---|---|---|
| Migration | `1203e6e5957fa9d71e4c93f8c0d9f3f8613e29096d93232908728c396c7f60c3` | 763 | 6 probe outputs, 6 stateful signatures (613 to 694 bytes with the hash type), 1,986,910 sat to receive 0 |
| Receive | `ba3c9a34f1896842a1330776738c4516a0333b1106cfbf5bfacb746100cc283f` | 763 | faucet, 1,000,000 sat to the fresh address receive 1 |
| Spend with change | `f2d63e77efe9ef7b8f459baebf55a50f2cdc84942982141746dd6e0fcbe05afb` | 763 | receive 0 spent whole, 300,000 sat to receive 2, change to the new address change 0 |
| Second spend | `8b8c7013b8c21da104df210b1a2d2499698ef5408c8ea5e96bf571dfa10a2555` | 763 | change 0 spent, change to change 1: no address reused for change |
| Restore | - | - | a new directory from the seed file: 85 s for 2 x 23 indexes, 5 addresses with history, all 4 unspent outputs found (2,983,850 sat) on both chains, horizon receive 23 / change 22 |
| Rotation | `c7f0bcd49c6b1eedcccd04ecfc1b501b066b88fdedfb1ae5de70dfb8ee7dd09f` | 764 | the restored wallet's 4 outputs swept with 4 stateless signatures (5,777 bytes each; 23,819 bytes, 24,470 weight units) to the stateful address change 22 |
| Two outputs on one address | `3d37e4f824cb5d76caaaffa83a404ff27c30509e51dd6ff2eeec644b681984a6`, `aad515e9fb71863e285ba8028ad829e21d4f7fe3af1fa7c3596dd4d7cc6d4006` | 765 | 300,000 and 200,000 sat to receive 23 |
| ECC-leaf spend | `34fc0a3bb9cac0fd3da1a82c549b93fc635317c49bd94a2672a18f37b3996320` | 765 | one output of receive 23 through the ECC leaf (197-byte signature); the address flagged, the 200,000 sat sibling reported exposed |
| Sweep of the sibling | `5a81429af0796eb5bcb2e1e41214819964d8fe0f20c6e53ffc3294e1917b5c3e` | 765 | the exposed output through the SHRINCS leaf to the new address change 25; nothing exposed afterwards |
| Funding | `17be2b194ce512721c8b13c32f76fa4a01ecf800272eb7129834a1882130f11f` | 782 | one faucet claim of 97,100,000 sat to the fresh address receive 25 (proof of work solved at low priority); the wallet then holds 100,069,506 sat in 4 outputs, the target of about 1 BTC, so no further claim was made |

Also checked live: a second process on the wallet directory is refused while the first holds it.

Two things did not go as planned, both from my own commands. `wallet-migrate-probe` and `wallet-sweep` were first
run with a `--dry-run` they did not implement yet, so the migration and the rotation were sent for real one step
early. Both were the intended transactions, on test coins. The rotation ran from the restored directory, so by the
rule of §12.3 the original directory was retired (`~/.nltg/shrincsnet-wallet-retired-20261209`, marker written,
never opened again) and the restored one became `~/.nltg/shrincsnet-wallet/`. Both commands now have a dry run,
and a `wallet-*` command without one refuses the flag.

### 12.8 Limits

- The chain source is an Esplora index and is trusted for history at restore time (NL-1447).
- No fee bump of a pending spend, no abandoning of one that can never confirm, no descriptor export, an unencrypted
  seed, a history scan of at most 20 pages per address (NL-1448).
- P-521 signing is the BigInteger code of §7: slow and not constant-time (NL-1436).
