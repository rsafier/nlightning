# P2MR, SHRINCS and P-521 Schnorr test vectors

Verbatim copies, not edited (NL-1430, `docs/agents/P2MR_PQC_PLAN.md`). Loaded by `P2mrVectorKit`.

Source: `https://github.com/shrincsnet/bitcoin-dev`, branch `26-12-08-p2mr-shrincs-p521`, commit
`d8b78453361927175ce9c3c4465bd9294659f26a` (fetched 2026-12-09), folder `src/test/data/`. The node's own unit tests
(`p2mr_tests`, `shrincs_tests`, `p521_tests`) check these files against its consensus code.

| File | SHA-256 | Tests |
|---|---|---|
| `p2mr_script_vectors.json` | `295e6a38f73a44c6d6d401bad8e6062d53a54319fe747e76b351f2a89ffda5e1` | `P2mrScriptVectorTests` (152 spends, consensus and standardness result) |
| `p2mr_hybrid_secp256k1_vectors.json` | `f69b0c18d29d092cb0a710fcbc001994cf7366bd855c065f751f96eb47e122c3` | `P2mrHybridVectorTests` (keys, scripts, sighash, every signature part) |
| `p521_schnorr_vectors.json` | `c8ebfd879fe49fa59d124d576483df552bdea61f198f93dbb9960b4e4e69a440` | `P521SchnorrVectorTests` (64 verifications) |
| `shrincs_vectors.json` | `d059dde3bba7b656e95b059866f5c094914ae93817d8eae2fd8cfd27c556387c` | `ShrincsVectorTests` (41 verifications) |

The SHRINCS specification (`https://github.com/SHRINCS/shrincs-bip`, commit
`f6ec72bce4835a4b881a759c464c34c1aeb6d7a8`, the one the node pins) publishes its key generation and signature
vectors only as SHA-256 fingerprints of two CSV files (`test_vectors/keygen.csv.fp`,
`test_vectors/signatures_valid.csv.fp`) that `gen_test_vectors.py` writes. `ShrincsVectorTests` regenerates both
files from that script's inputs with our implementation and compares the fingerprints.
