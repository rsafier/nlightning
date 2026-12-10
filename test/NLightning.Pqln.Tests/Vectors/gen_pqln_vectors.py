#!/usr/bin/env python3
"""Writes pqln_vectors.json: keys, script trees and transactions as py-pqln itself builds them.

Usage: PQLN_BITCOIN_DEV=<bitcoin-dev checkout> gen_pqln_vectors.py <py-pqln checkout> <scratch dir> > pqln_vectors.json

Everything is deterministic (fixed seeds, no signatures but two stateful ones at counter 0)."""
import hashlib
import json
import os
import sys

sys.path.insert(0, sys.argv[1])
scratch = sys.argv[2]

from pqln import scripts  # noqa: E402
from pqln.channel import Channel, sighash  # noqa: E402
from pqln.fw import SIGHASH_ALL  # noqa: E402
from pqln.keys import ChannelKeys  # noqa: E402

SEEDS = {"opener": hashlib.sha256(b"nltg pqln vectors: opener").digest(),
         "accepter": hashlib.sha256(b"nltg pqln vectors: accepter").digest()}
INDEX = {"opener": 3, "accepter": 7}
keys = {p: ChannelKeys(SEEDS[p], os.path.join(scratch, p), INDEX[p]) for p in SEEDS}
FUNDING_TXID = hashlib.sha256(b"nltg pqln vectors: funding").hexdigest()
PARAMS = {"funding_sat": 1_000_000, "feerate": 2, "dust_limit": 546, "funding_txid": FUNDING_TXID, "funding_vout": 1,
          "opener_delay": 6, "accepter_delay": 144}


def data(me):
    them = "accepter" if me == "opener" else "opener"
    return {"is_opener": me == "opener", "local_keys": keys[me].public(), "remote_keys": keys[them].public(),
            "local_delay": PARAMS[me + "_delay"], "remote_delay": PARAMS[them + "_delay"],
            "funding_sat": PARAMS["funding_sat"], "feerate": PARAMS["feerate"], "dust_limit": PARAMS["dust_limit"],
            "funding_txid": FUNDING_TXID, "funding_vout": PARAMS["funding_vout"]}


def htlc(i, offerer, msat, cltv):
    return {"id": i, "offerer": offerer, "amount_msat": msat,
            "payment_hash": hashlib.sha256(b"payment %d" % i).hexdigest(), "cltv_expiry": cltv}


SNAPS = [
    {"bal": {"opener": 1_000_000_000, "accepter": 0}, "htlcs": []},
    {"bal": {"opener": 700_000_000, "accepter": 300_000_000}, "htlcs": []},
    {"bal": {"opener": 400_000_999, "accepter": 149_000_001},
     "htlcs": [htlc(0, "opener", 250_000_000, 500), htlc(1, "accepter", 100_000_000, 16), htlc(2, "opener", 100_000_000, 70000),
               htlc(3, "accepter", 1_000_000, 300), htlc(4, "opener", 100_000_000, 70000)]},
    {"bal": {"opener": 999_600_000, "accepter": 400_000}, "htlcs": []},
]

ch = Channel(data("opener"), keys["opener"])
out = {"comment": "Written by gen_pqln_vectors.py with py-pqln's own code. Transactions are unsigned.",
       "seeds": {p: SEEDS[p].hex() for p in SEEDS}, "index": INDEX, "params": PARAMS,
       "node_ids": {p: hashlib.sha256(SEEDS[p] + b"pqln/node_id").hexdigest() for p in SEEDS},
       "keys": {p: keys[p].public() for p in SEEDS},
       "funding_script_pubkey": bytes(ch.funding_info().scriptPubKey).hex(),
       "funding_leaves": {n: {"script": bytes(l.script).hex(), "version": l.version, "branch": l.merklebranch.hex()}
                          for n, l in ch.funding_info().leaves.items()},
       "obscure": ch.obscure(), "commitments": [], "closings": []}

for holder_party in ("opener", "accepter"):
    for n, snap in enumerate(SNAPS):
        holder = "local" if holder_party == "opener" else "remote"
        rev = keys[holder_party].revocation_hash(n)
        tx, outs = ch.commitment(holder, n, snap, rev)
        case = {"holder": holder_party, "n": n, "snap": snap, "revocation_hash": rev.hex(),
                "per_commitment_secret": keys[holder_party].per_commitment_secret(n).hex(),
                "tx": tx.serialize().hex(), "txid": tx.txid_hex, "sighash": ch.commitment_sighash(tx).hex(),
                "outputs": [{"kind": o["kind"], "amount": o["amount"], "htlc_id": o["htlc"]["id"] if o["kind"] == "htlc" else None,
                             "leaves": {name: {"script": bytes(l.script).hex(), "branch": l.merklebranch.hex()}
                                        for name, l in o["tree"].leaves.items()}} for o in outs],
                "htlc_txs": {}}
        for hid, htx in ch.htlc_txs(holder, tx, outs, rev).items():
            case["htlc_txs"][str(hid)] = {"tx": htx["tx"].serialize().hex(), "sighash": ch.htlc_sighash(htx).hex(),
                                          "offered": htx["offered"], "fee": ch.htlc_tx_fee(holder, htx["htlc"], rev)}
        out["commitments"].append(case)

ch.d["shutdown"] = {"opener": "5120" + "11" * 32, "accepter": bytes(scripts.to_remote_tree(
    bytes.fromhex(keys["accepter"].public()["payment"]), bytes.fromhex(keys["accepter"].public()["payment_ecc"])).scriptPubKey).hex()}
out["shutdown"] = ch.d["shutdown"]
for i in (1, 3):
    ch.d["snap"] = SNAPS[i]
    for leaf in ("pqc", "ecc"):
        fee = ch.closing_fee(leaf)
        tx = ch.closing_tx(fee)
        out["closings"].append({"snap": i, "leaf": leaf, "fee": fee, "tx": tx.serialize().hex(),
                                "sighash": sighash(tx, [ch.funding_txout()], 0, ch.funding_info().leaves[leaf]).hex()})

# One stateful signature per side at counter 0, over the first commitment's signature message.
m = bytes.fromhex(out["commitments"][0]["sighash"])
out["signatures"] = {p: (keys[p].shrincs["funding"].sign(m) + bytes([SIGHASH_ALL])).hex() for p in SEEDS}
out["p521_signatures"] = {p: (keys[p].p521["funding_ecc"].sign(m) + bytes([SIGHASH_ALL])).hex() for p in SEEDS}
json.dump(out, sys.stdout, indent=1)
sys.stdout.write("\n")
