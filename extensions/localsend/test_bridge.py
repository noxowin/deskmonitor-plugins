"""Loopback-only protocol smoke tests; no firewall or DeskMonitor changes."""
import contextlib
import hashlib
import io
import json
import socket
import ssl
from pathlib import Path
import tempfile
import threading
import time
import unittest
from urllib.parse import urlencode

from bridge import API, Handler, LocalSend


class ProtocolTests(unittest.TestCase):
    def setUp(self):
        self.messages = io.StringIO()
        redirect = contextlib.redirect_stdout(self.messages)
        redirect.__enter__()
        self.addCleanup(redirect.__exit__, None, None, None)
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = Path(self.tmp.name)
        self.sender = self.endpoint(root, "sender")
        self.receiver = self.endpoint(root, "receiver")
        self.peer = self.sender.remember(self.receiver.info, "127.0.0.1")
        self.addCleanup(self.receiver.close)
        self.addCleanup(self.sender.close)

    def endpoint(self, root, role):
        base = root / role
        app = LocalSend("127.0.0.1", 8, role, base / "received", base / "identity", 0)
        app.active.set()
        threading.Thread(target=app.server.serve_forever, args=(.05,), daemon=True).start()
        return app

    def post(self, route, message=b"", **kwargs):
        body = message if isinstance(message, bytes) else json.dumps(message).encode()
        return self.sender.request(self.sender.peers[self.peer], self.peer, route, body, **kwargs)

    def offer(self, files, accept):
        result = []
        worker = threading.Thread(target=lambda: result.append(self.post("prepare-upload", {
            "info": self.sender.info, "files": files,
        })), daemon=True)
        worker.start()
        for _ in range(200):
            with self.receiver.lock:
                transfer = self.receiver.inbound
            if transfer:
                self.receiver.command({"do": "answer", "id": transfer.id, "accept": accept})
                break
            if not worker.is_alive():
                break
            time.sleep(.01)
        worker.join(5)
        self.assertFalse(worker.is_alive())
        return result[0]

    @staticmethod
    def file(id, name, body):
        return dict(id=id, fileName=name, size=len(body), fileType="application/octet-stream",
                    sha256=hashlib.sha256(body).hexdigest())

    def upload(self, session, id, token, body):
        return self.post("upload?" + urlencode({"sessionId": session, "fileId": id, "token": token}),
                         stream=io.BytesIO(body), size=len(body), on_block=lambda _: None)[0]

    def test_metadata_and_traversal(self):
        status, body = self.post("register", self.sender.info)
        self.assertEqual(status, 200)
        self.assertEqual(json.loads(body)["fingerprint"], self.receiver.info["fingerprint"])
        files = {"a": self.file("a", "..\\private.txt", b"x")}
        self.assertEqual(self.offer(files, True)[0], 400)
        self.assertIsNone(self.receiver.inbound)

    def test_explicit_decline(self):
        files = {"a": self.file("a", "declined.txt", b"x")}
        self.assertEqual(self.offer(files, False)[0], 403)
        self.assertFalse(self.receiver.destination.exists())

    def test_two_files_token_and_no_overwrite(self):
        dst = self.receiver.destination
        dst.mkdir()
        (dst / "report.txt").write_bytes(b"original")
        files = {"a": self.file("a", "report.txt", b"new"),
                 "b": self.file("b", "empty.bin", b"")}
        status, body = self.offer(files, True)
        self.assertEqual(status, 200)
        answer = json.loads(body)
        session, tokens = answer["sessionId"], answer["files"]
        self.assertEqual(self.upload(session, "a", "invalid", b"new"), 403)
        self.assertEqual(self.upload(session, "a", tokens["a"], b"new"), 200)
        self.assertEqual(self.upload(session, "b", tokens["b"], b""), 200)
        self.assertEqual((dst / "report.txt").read_bytes(), b"original")
        self.assertEqual((dst / "report (1).txt").read_bytes(), b"new")
        self.assertEqual((dst / "empty.bin").read_bytes(), b"")
        self.assertIsNone(self.receiver.inbound)

    def test_checksum_mismatch_discards_partial(self):
        files = {"a": self.file("a", "invalid.txt", b"x")}
        status, body = self.offer(files, True)
        self.assertEqual(status, 200)
        answer = json.loads(body)
        self.assertEqual(self.upload(answer["sessionId"], "a", answer["files"]["a"], b"y"), 422)
        self.assertEqual(list(self.receiver.destination.iterdir()), [])

    def test_endpoint_identity_is_pinned(self):
        with self.assertRaisesRegex(ValueError, "证书"):
            self.sender.request(self.sender.peers[self.peer], "0" * 64, "register")

    def wait_until(self, predicate, seconds=3):
        deadline = time.monotonic() + seconds
        while not predicate():
            if time.monotonic() > deadline:
                self.fail("Timed out waiting for a loopback transfer event")
            time.sleep(.01)

    def start_send(self, *items):
        paths = []
        for name, data in items:
            path = Path(self.tmp.name) / name
            path.write_bytes(data)
            paths.append(str(path))
        self.sender.command({"do": "send", "id": "s", "peer": self.peer, "files": paths})

    def finish_send(self):
        self.wait_until(lambda: self.sender.outbound is None)
        # outbound is cleared immediately before emitting the terminal event.
        with self.sender.lock:
            messages = [json.loads(line) for line in self.messages.getvalue().splitlines()]
        return [msg for msg in messages if msg["event"] == "send"][-1]

    def test_client_presents_advertised_certificate(self):
        # LocalSend 1.19.1 requests the client's cert and compares its actual
        # SHA-256 fingerprint against the identity in the register DTO.
        pem = (Path(self.tmp.name) / "sender/identity/localsend-identity.pem").read_text("ascii")
        self.receiver.tls.load_verify_locations(cadata=pem.split("-----BEGIN PRIVATE KEY")[0])
        self.receiver.tls.verify_mode = ssl.CERT_REQUIRED
        seen = []

        class RecordCertificate(Handler):
            def do_POST(handler):
                cert = handler.connection.getpeercert(binary_form=True)
                seen.append(hashlib.sha256(cert).hexdigest().upper())
                super().do_POST()

        self.receiver.server.RequestHandlerClass = RecordCertificate
        self.assertEqual(self.post("register", self.sender.info)[0], 200)
        self.assertEqual(seen, [self.sender.info["fingerprint"]])

    def test_cancel_during_consent_releases_both_peers(self):
        self.start_send(("waiting.txt", b"x"))
        self.wait_until(lambda: self.receiver.inbound is not None)
        self.sender.command({"do": "cancel", "id": "s"})
        end = self.finish_send()
        self.assertEqual(end["state"], "cancelled")
        self.assertEqual(end["names"], [])
        self.wait_until(lambda: self.receiver.inbound is None)
        self.assertFalse(self.receiver.destination.exists())
        self.assertEqual(self.post("register", self.sender.info)[0], 200)

    def test_cancel_while_waiting_for_response_body(self):
        stalled, release = threading.Event(), threading.Event()
        self.addCleanup(release.set)

        class StallAfterHeaders(Handler):
            def do_POST(handler):
                handler.read_json()
                handler.send_response(200)
                handler.send_header("Connection", "close")
                handler.send_header("Content-Length", "30")
                handler.end_headers()
                stalled.set()
                release.wait(6)

        self.receiver.server.RequestHandlerClass = StallAfterHeaders
        self.start_send(("stalled.txt", b"x"))
        self.assertTrue(stalled.wait(3))
        self.sender.command({"do": "cancel", "id": "s"})
        self.assertEqual(self.finish_send()["state"], "cancelled")

    def test_partial_acceptance_only_reports_acknowledged_names(self):
        self.start_send(("未选.txt", b"skip"), ("保留.txt", b""))
        self.wait_until(lambda: self.receiver.inbound is not None)
        with self.receiver.lock:
            t = self.receiver.inbound
            skipped = next(key for key, value in t.files.items() if value["name"] == "未选.txt")
            t.files.pop(skipped)
            t.tokens.pop(skipped)
            t.total = 0
            self.receiver.command({"do": "answer", "id": t.id, "accept": True})
        end = self.finish_send()
        self.assertEqual((end["state"], end["names"], end["total"]), ("sent", ["保留.txt"], 0))
        self.assertEqual([p.name for p in self.receiver.destination.iterdir()], ["保留.txt"])

    def test_no_selected_files_is_not_a_successful_upload(self):
        # v1.19.1 server/v2.rs returns HTTP 204 when no files are selected.
        class NoSelection(Handler):
            def do_POST(handler):
                handler.read_json()
                handler.reply(204)

        self.receiver.server.RequestHandlerClass = NoSelection
        self.start_send(("skipped.txt", b"skip"))
        end = self.finish_send()
        self.assertEqual((end["state"], end["names"]), ("declined", []))

    def test_partial_failure_notifies_remote_and_keeps_first_ack(self):
        class RejectSecond(Handler):
            def do_POST(handler):
                t = handler.server.app.inbound
                if "/upload?" in handler.path and t and t.saved:
                    handler.rfile.read(int(handler.headers["Content-Length"]))
                    handler.reply(422)
                    return
                super().do_POST()

        self.receiver.server.RequestHandlerClass = RejectSecond
        self.start_send(("first.txt", b"first"), ("second.txt", b"second"))
        self.wait_until(lambda: self.receiver.inbound is not None)
        self.receiver.command({"do": "answer", "id": self.receiver.inbound.id, "accept": True})
        end = self.finish_send()
        self.assertEqual((end["state"], end["names"]), ("failed", ["first.txt"]))
        self.assertIn("校验", end["reason"])
        self.assertIsNone(self.receiver.inbound)
        self.assertEqual([p.name for p in self.receiver.destination.iterdir()], ["first.txt"])
        self.assertIn('"event": "lost"', self.messages.getvalue())

    def test_chunked_body_and_cancellation_of_stalled_receive(self):
        files = {"a": self.file("a", "chunked.txt", b"abc"), "b": self.file("b", "stalled.txt", b"xyz")}
        status, body = self.offer(files, True)
        self.assertEqual(status, 200)
        reply = json.loads(body)

        def open_upload(key):
            stream = self.sender.client_tls.wrap_socket(socket.socket(), server_hostname="127.0.0.1")
            self.addCleanup(stream.close)
            stream.settimeout(3)
            stream.connect(("127.0.0.1", self.receiver.info["port"]))
            query = urlencode(dict(sessionId=reply["sessionId"], fileId=key, token=reply["files"][key]))
            stream.sendall((f"POST {API}upload?{query} HTTP/1.1\r\nHost: localhost\r\n"
                            "Transfer-Encoding: chunked\r\n\r\n").encode())
            return stream

        first = open_upload("a")
        first.sendall(b"1\r\na\r\n2\r\nbc\r\n0\r\n\r\n")
        self.assertIn(b" 200 ", first.recv(1024))
        stalled = open_upload("b")
        stalled.sendall(b"3\r\nx")
        dest = self.receiver.destination
        self.wait_until(lambda: list(dest.glob("*.part")))
        self.receiver.command({"do": "cancel", "id": reply["sessionId"]})
        self.wait_until(lambda: not list(dest.glob("*.part")))
        self.assertEqual((dest / "chunked.txt").read_bytes(), b"abc")
        self.assertFalse((dest / "stalled.txt").exists())

    def test_untrusted_names_tokens_and_offline_discovery(self):
        files = {"a": self.file("a", "test\u202etxt.exe", b"x")}
        self.assertEqual(self.offer(files, True)[0], 400)
        files = {"a": self.file("a", "test.txt", b"x")}
        _, body = self.offer(files, True)
        session = json.loads(body)["sessionId"]
        self.assertEqual(self.upload(session, "a", "错误", b"x"), 403)
        self.assertEqual(self.post("cancel?" + urlencode({"sessionId": "错误"}))[0], 403)
        self.assertEqual(self.post("cancel?" + urlencode({"sessionId": session}))[0], 200)
        self.receiver.command({"do": "look", "on": False})
        self.assertEqual(self.post("register", self.sender.info)[0], 403)

    def test_outbound_uses_prepare_and_confirmation(self):
        path = Path(self.tmp.name) / "from-panel.txt"
        data = b"from panel" * 30000
        path.write_bytes(data)
        messages = io.StringIO()
        with contextlib.redirect_stdout(messages):
            self.sender.command({"do": "send", "id": "s", "peer": self.peer, "files": [str(path)]})
            for _ in range(300):
                t = self.receiver.inbound
                if t:
                    self.receiver.command({"do": "answer", "id": t.id, "accept": True})
                    break
                time.sleep(.01)
            for _ in range(600):
                if self.sender.outbound is None:
                    break
                time.sleep(.01)
        self.assertEqual((self.receiver.destination / path.name).read_bytes(), data)
        self.assertIn('"state": "sent"', messages.getvalue())


if __name__ == "__main__":
    unittest.main(verbosity=2)
