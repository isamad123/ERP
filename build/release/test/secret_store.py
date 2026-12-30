#!/usr/bin/env python3
"""The encrypted secret store of a test installation (slice X2, R-3340), for the install and upgrade tests only: never prints a value.

  ERP_SECRETS_KEY=... secret_store.py names --file <store>
  ERP_SECRETS_KEY=... FROM_KEY=... secret_store.py copy --file <store> --source <other store> --name <reference>
      puts one entry of another store into this one, as an older release kept it
"""
import argparse
import base64
import json
import os
import secrets
import sys

from cryptography.hazmat.primitives.ciphers.aead import AESGCM  # python3-cryptography; on the runners and on a prepared server (machine.sh)


def read(path, key):
    raw = open(path, "rb").read()
    magic, nonce, tag, cipher = raw[:5], raw[5:17], raw[17:33], raw[33:]
    return magic, json.loads(AESGCM(base64.b64decode(key)).decrypt(nonce, cipher + tag, magic))


def main():
    p = argparse.ArgumentParser()
    p.add_argument("action", choices=["names", "copy"])
    p.add_argument("--file", required=True)
    p.add_argument("--source")
    p.add_argument("--name")
    a = p.parse_args()
    key = os.environ["ERP_SECRETS_KEY"]
    magic, store = read(a.file, key)
    if a.action == "names":
        print("\n".join(sorted(store)))
        return 0
    store[a.name] = read(a.source, os.environ["FROM_KEY"])[1][a.name]
    nonce = secrets.token_bytes(12)
    sealed = AESGCM(base64.b64decode(key)).encrypt(nonce, json.dumps(store).encode(), magic)
    with open(a.file, "r+b") as f:  # the same file: owner and rights stay
        f.write(magic + nonce + sealed[-16:] + sealed[:-16])
        f.truncate()
    return 0


if __name__ == "__main__":
    sys.exit(main())
