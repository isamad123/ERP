#!/usr/bin/env python3
"""Test helper of the install test (slice S1.53b): a plain SMTP server on 127.0.0.1 that accepts every message and writes it to a folder
(one file per message), so the test can read the activation link the console e-mails to a new platform person. Standard library only.

  smtp_sink.py --port 2525 --out <folder>      (runs until killed)
"""
import argparse
import os
import socketserver
import time


class Handler(socketserver.StreamRequestHandler):
    def send(self, line):
        self.wfile.write((line + "\r\n").encode())

    def handle(self):
        self.send("220 sink ESMTP")
        data, in_data = [], False
        while True:
            raw = self.rfile.readline()
            if not raw:
                return
            line = raw.decode("utf-8", "replace").rstrip("\r\n")
            if in_data:
                if line == ".":
                    name = os.path.join(self.server.out, f"{time.time_ns()}.eml")
                    with open(name, "w", encoding="utf-8") as f:
                        f.write("\n".join(data))
                    data, in_data = [], False
                    self.send("250 queued")
                else:
                    data.append(line[1:] if line.startswith("..") else line)
                continue
            verb = line.split(" ", 1)[0].upper()
            if verb in ("EHLO", "HELO"):
                self.send("250 sink")
            elif verb == "DATA":
                in_data = True
                self.send("354 end with .")
            elif verb == "QUIT":
                self.send("221 bye")
                return
            else:
                self.send("250 ok")


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, required=True)
    parser.add_argument("--out", required=True)
    a = parser.parse_args()
    os.makedirs(a.out, exist_ok=True)
    with Server(("127.0.0.1", a.port), Handler) as server:
        server.out = a.out
        server.serve_forever()


if __name__ == "__main__":
    main()
