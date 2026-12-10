# py-pqln reference vectors

`pqln_vectors.json` is written by `gen_pqln_vectors.py` with py-pqln's own code (`pqln/keys.py`, `scripts.py`,
`channel.py`), not edited: the keys two fixed seeds give, the funding tree, eight commitments (both holders; no
HTLC, both balances, five HTLCs with one trimmed and two of the same amount and expiry, a counterparty balance under
the dust limit) with their HTLC transactions, fees and signature messages, four closing transactions (both leaves),
and one stateful SHRINCS and one P-521 signature per side. `PqlnVectorTests` rebuilds every byte with
`tools/NLightning.Pqln`.

Sources (fetched 2026-12-09): `https://github.com/ZeusLN/py-pqln` at
`d5737a3c4f7448cd0bc81eddb061c688c2c88959` and the functional test framework of
`https://github.com/shrincsnet/bitcoin-dev` at `d8b78453361927175ce9c3c4465bd9294659f26a`.

Regenerate (two runs give the same file):

    PQLN_BITCOIN_DEV=<bitcoin-dev checkout> python3 gen_pqln_vectors.py <py-pqln checkout> <scratch dir> > pqln_vectors.json

SHA-256 of `pqln_vectors.json`: see `git log`; the generator is deterministic.
