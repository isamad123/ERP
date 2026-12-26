#!/usr/bin/env python3
"""TEST ONLY (slice S1.76d): answers the virus scanner's INSTREAM command and finds nothing, so an install test without ClamAV can store files.
A real installation runs ClamAV (docs/runbooks/file-store.md); this file is not part of the release archive.

  scanner_stand_in.py --port 13310
"""
import argparse
import socketserver
import struct


class Handler(socketserver.StreamRequestHandler):
    def handle(self):
        command = b""
        while not command.endswith((b"\0", b"\n")):
            byte = self.rfile.read(1)
            if not byte:
                return
            command += byte
        end = command[-1:]
        name = command.strip(b"\0\n").lstrip(b"zn")
        if name == b"INSTREAM":
            while True:
                size = self.rfile.read(4)
                if len(size) < 4:
                    return
                length = struct.unpack(">I", size)[0]
                if length == 0:
                    break
                self.rfile.read(length)
            self.wfile.write(b"stream: OK" + end)
        elif name == b"PING":
            self.wfile.write(b"PONG" + end)
        else:
            self.wfile.write(b"ClamAV stand-in (test)" + end)


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, required=True)
    with Server(("127.0.0.1", parser.parse_args().port), Handler) as server:
        server.serve_forever()
