# P2MR and post-quantum signatures (SHRINCSNET): plan and spike record

Epic **NL-1430**. Status: P0, P1 and P2 built as experimental library code and a console tool (wave `p2mr-spike`,
2026-12-09); P3 is a design section only. Nothing here is used by the node, and nothing is on by default.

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
  is not constant-time and cannot be wiped. SHRINCS wipes buffers on a best-effort basis.
- Speed (Apple silicon, `p2mr-probe bench`): P-521 verify 40 ms and sign 140 ms (the node: 0.9 ms); SHRINCS
  stateless sign 1.0 s; stateful sign 28 ms (unbalanced 32), 80 ms (balanced 8), 1.1 s (balanced 12), 20 s
  (balanced 16), because the authentication path is recomputed from the seed for every signature and nothing is
  cached; key generation 0.25 s to 22 s the same way; SHRINCS verify 0.3 ms.
- `P2mrSpendVerifier` implements the opcodes of the wallet's templates and of the vectors. Any other opcode is
  `UnsupportedOpcode`, never a pass. It is a self-check, not a consensus implementation.
- The stateful tree is capped at 2^16 one-time keys (`ShrincsConstants.DefaultMaxLeaves`).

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
| After the last code change: ECC leaf again, and the hybrid leaf at counter 1 (761-byte signature) | `0d30bd4c323950cf69aa3adca9d2e88c94dd1e87488842b127253844f9947654`, `29d3e4e4493892569d7a9afea6a3980649bbe69e1ad6f2c3483bd695315bb9f4` | accepted by the mempool when recorded |

Finding: the explorer's address endpoints (`/address/<addr>`, `/utxo`, `/txs`, `/scripthash/...`) timed out on
that day while transaction endpoints answered in 5 to 15 s. The tool therefore keeps its own record of outputs
(`coins.json`: learned from the faucet's txid, `import --txid`, and its own change) and never trusts a listing: an
output is used only when the raw transaction served under its id hashes to that id and pays the wallet's script.

## 7. The never-reuse counter

`IShrincsCounterStore.ClaimNextAsync(publicKey, capacity)` returns a counter only after the claim is committed. The
port `IShrincsService` has no method that takes a counter, so a stateful signature cannot be made without a claim;
`ShrincsService` also refuses a counter that is out of range or not above every counter it already signed with for
that key in the process. A claimed counter that is never used is lost on purpose.

### How it fits the node (P3 work, not built)

It is the pattern of `IChannelSignerGuardStore` (NL-1345) and `IChannelKeyIndexStore` (NL-1388):

- A table `ShrincsKeyCounters` (`PublicKey` primary key, `NextCounter`, `Capacity`, `StatelessOnly`, owner columns),
  a `ShrincsCounterDbRepository` behind the Domain port, forwarded by every `IUnitOfWork` wrapper (the interface
  default throws, as for the signer guards, so a signer over a wrapper that forgot it refuses to sign).
- A claim is one conditional update (`NextCounter = NextCounter + 1 WHERE NextCounter = expected`) in its own
  transaction, **checked by the node write fence before the commit** (`FencedWrite`, NL-1342) and committed before
  the signature leaves the signer. A fenced or failed write refuses the signature. The mark never goes down.
- A second process over the same database cannot hand out the same counter: the conditional update fails and the
  claim is retried from the new value (as the `LedgerSeq` concurrency token does for the accounting sealer).
- **Restore is the dangerous case.** Counters must never come back from a backup. `restorechanbackup`, a restored
  database and a key file moved to another machine must set `StatelessOnly` for every key before the node signs
  (the spec's rule: without current state, sign statelessly). The start-up check that today raises the channel key
  index past `channel.backup` (`BackupFileKeyIndexGuard`) is the place for it.
- For channel keys the stronger form in §8.3 ties the counter to the commitment number and records the digest.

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

## 9. Phases

| Phase | State | Content |
|---|---|---|
| P0 crypto | built (NL-1431, NL-1432) | P-521 Schnorr, SHRINCS, the combiner, the counter port and two stores |
| P1 scripts | built (NL-1433) | output, addresses, tree, control block, sighash, spend verifier |
| P2 wallet | built as a tool (NL-1434) | spend builder, network constants, `p2mr-probe`, live proof; follow-ups NL-1436..NL-1439 |
| P3 channel type | design (NL-1435) | §8; not scheduled |

## 10. Open questions

1. **Which rules survive.** The network follows a sketch that is still moving. What is the trigger to re-pin and
   re-run the vectors, and who watches the branch?
2. **Stateful or stateless commitments** (§8.3): needs a measured cached-tree signer and a tuned stateless signer
   before deciding. Is a re-key by splice acceptable as the normal end of a tree?
3. **The ECC leaf on the funding output** (§8.1 option 2): cheaper closes against a classical spending path until
   the Tripwire. Default off?
4. **No second-level HTLC transactions** (§8.3): is the larger `cltv_expiry_delta` acceptable for an experimental
   channel type, or do we want BOLT 3's shape with its signature cost?
5. **TRUC and pay-to-anchor on SHRINCSNET**: does the fork's policy relay a zero-fee v3 parent with a P2MR child?
6. **Watchtowers**: a penalty needs a signature of our static revocation key, so a pre-signed penalty per
   commitment would cost one one-time key each. A tower key as a third leaf?
7. **Counter state and backups**: is `StatelessOnly` after any restore enough, or do we also want the peer to hold
   our counter (peer storage) to detect a rollback before signing?
8. **Hybrid or SHRINCS-only keys** for channels: 0x07 adds 196 bytes per signature and two more keys to manage, and
   protects against a break of SHRINCS (a draft) as long as an elliptic curve holds.
9. **P-521 arithmetic**: keep the BigInteger code (slow, not constant-time), port a fixed-limb implementation, or
   take BouncyCastle for all builds?
10. **Node on SHRINCSNET**: a daemon preset (`--network shrincsnet`, as Mutinynet) needs the fork's bitcoind;
    worth it before P3 starts?
