"""DeskMonitor LocalSend v2 transport. Talks newline-delimited JSON to the panel."""
import argparse
import hashlib
import hmac
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ipaddress
import json
import mimetypes
import os
from pathlib import Path, PureWindowsPath
import re
import secrets
import select
import socket
import ssl
import stat
import sys
import tempfile
import threading
import time
from datetime import datetime, timedelta, timezone
from urllib.parse import parse_qs, urlencode, urlsplit

API = "/api/localsend/v2/"
GROUP, PORT = "224.0.0.167", 53317
MAX_JSON, MAX_FILES, MAX_BYTES = 1024**2, 256, 64 * 1024**3
CHUNK, CONSENT_TIMEOUT, IDLE_TIMEOUT = 256 * 1024, 90, 120
OUTPUT = threading.Lock()


def emit(kind, **fields):
    with OUTPUT:
        print(json.dumps(dict(event=kind, protocol="localsend", **fields), ensure_ascii=False), flush=True)


def label(value, limit):
    # Discovery names are untrusted; don't let them forge extra UI lines.
    return re.sub(r"[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069\ud800-\udfff]", "", value[:limit]).strip()


def matches(expected, value):
    return isinstance(value, str) and value.isascii() and hmac.compare_digest(expected, value)


def safe_name(value):
    if not isinstance(value, str) or not value or len(value) > 180:
        raise ValueError("文件名无效")
    if (value != value.rstrip(" .") or value in (".", "..")
            or re.search(r'[<>:"/\\|?*\x00-\x1f\u202a-\u202e\u2066-\u2069\ud800-\udfff]', value) or PureWindowsPath(value).is_reserved()):
        raise ValueError("文件名包含不支持的字符")
    return value


def random_id():
    return secrets.token_hex(24)


def make_tls(directory):
    from cryptography import x509
    from cryptography.hazmat.primitives import hashes, serialization
    from cryptography.hazmat.primitives.asymmetric import rsa
    from cryptography.x509.oid import NameOID

    directory.mkdir(parents=True, exist_ok=True)
    identity = directory / "localsend-identity.pem"
    if not identity.exists():
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        now = datetime.now(timezone.utc)
        name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "DeskMonitor LocalSend")])
        cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key())
                .serial_number(x509.random_serial_number()).not_valid_before(now - timedelta(days=1))
                .not_valid_after(now + timedelta(days=3650)).sign(key, hashes.SHA256()))
        pem = cert.public_bytes(serialization.Encoding.PEM) + key.private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption())
        fd, temporary = tempfile.mkstemp(dir=directory, suffix=".tmp")
        try:
            with os.fdopen(fd, "wb") as out:
                out.write(pem)
            os.replace(temporary, identity)
        finally:
            if os.path.exists(temporary):
                os.unlink(temporary)
    pem = identity.read_bytes()
    certificate = x509.load_pem_x509_certificate(pem)
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.sslsocket_class = TransferSocket
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    ctx.load_cert_chain(identity)
    return ctx, certificate.fingerprint(hashes.SHA256()).hex().upper(), identity


class StopTransfer(Exception):
    pass


class BadChecksum(ValueError):
    pass


class TransferSocket(ssl.SSLSocket):
    """Interrupt TLS operations without cross-thread socket destruction.

    On Windows shutdown() doesn't reliably wake a pending SSL read. Retry
    inside the socket, before a timeout poisons HTTP's buffered file object.
    """
    stop = None

    def watch(self, transfer):
        if transfer is not None:
            self.stop = transfer.stop
            self.operation_timeout = self.gettimeout()
            self.settimeout(.25)
        elif self.stop is not None:
            self.stop = None
            self.settimeout(self.operation_timeout)

    def interruptible(self, operation, args):
        if self.stop is None:
            return operation(*args)
        deadline = time.monotonic() + self.operation_timeout
        while not self.stop.is_set():
            try:
                return operation(*args)
            except TimeoutError:
                if time.monotonic() >= deadline:
                    raise
        raise StopTransfer

    def read(self, length=1024, buffer=None):
        return self.interruptible(super().read, (length, buffer))

    def send(self, data, flags=0):
        return self.interruptible(super().send, (data, flags))


class Transfer:
    def __init__(self, id, address=None, files=None):
        self.id, self.address, self.files = id, address, files or {}
        self.answer = threading.Event()
        self.stop = threading.Event()
        self.accepted = False
        self.tokens = {}
        self.claimed = set()
        self.saved = {}
        self.progress = {}
        self.total = sum(item["size"] for item in self.files.values())
        self.touched = time.monotonic()
        self.reported = 0

    def cancel(self):
        self.stop.set()
        self.answer.set()


class Server(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, addr, app):
        self.app = app
        self.slots = threading.BoundedSemaphore(12)
        super().__init__(addr, Handler)

    def get_request(self):
        sock, addr = super().get_request()
        try:
            sock.settimeout(15)
            return self.app.tls.wrap_socket(sock, server_side=True, do_handshake_on_connect=False), addr
        except Exception:
            sock.close()
            raise

    def process_request(self, request, addr):
        if not self.slots.acquire(False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, addr)
        except Exception:
            self.slots.release()
            raise

    def process_request_thread(self, request, addr):
        try:
            super().process_request_thread(request, addr)
        finally:
            self.slots.release()


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass  # Addresses, names, and upload tokens do not go into logs.

    def reply(self, status, payload=None):
        body = b"" if payload is None else json.dumps(payload, ensure_ascii=False).encode()
        self.send_response(status)
        if payload is not None:
            self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if body:
            self.wfile.write(body)

    def read_json(self):
        count = int(self.headers.get("Content-Length", "-1"))
        if not 0 < count <= MAX_JSON:
            raise ValueError("Invalid request length")
        obj = json.loads(self.rfile.read(count))
        if not isinstance(obj, dict):
            raise ValueError("Invalid object")
        return obj

    def wait_for_answer(self, t):
        # Before approval the sender has no session ID to POST /cancel with.
        # A dropped prepare request must release the prompt too.
        deadline = time.monotonic() + CONSENT_TIMEOUT
        while not t.answer.wait(.2):
            if time.monotonic() >= deadline:
                return "等待确认超时"
            try:
                if select.select([self.connection], [], [], 0)[0]:
                    self.connection.settimeout(.1)
                    # No pipelined requests on this one-request connection.
                    self.connection.recv(1)
                    return "cancelled"
            except TimeoutError:
                pass  # A TLS control record, no application data.
            except OSError:
                return "cancelled"
            finally:
                self.connection.settimeout(15)
        return None if t.accepted and not t.stop.is_set() else "cancelled"

    def do_GET(self):
        app = self.server.app
        if app.active.is_set() and app.network_peer(self.client_address[0]) and self.path.partition("?")[0] == API + "info":
            self.reply(200, app.info)
        else:
            self.reply(404)

    def do_POST(self):
        app = self.server.app
        source = self.client_address[0]
        if not app.active.is_set() or not app.network_peer(source):
            self.reply(403)
            return
        try:
            route = urlsplit(self.path)
            query = {k: v[0] for k, v in parse_qs(route.query, max_num_fields=12).items()}
        except ValueError:
            self.reply(400)
            return
        if route.path == API + "register":
            try:
                app.remember(self.read_json(), source)
            except (ValueError, OSError, RecursionError):
                self.reply(400)
            else:
                self.reply(200, app.info)
        elif route.path == API + "prepare-upload":
            try:
                t = app.offer(self.read_json(), source)
            except (ValueError, OSError, RecursionError):
                self.reply(400); return
            if t is None:
                self.reply(409); return
            try:
                reason = self.wait_for_answer(t)
                if reason:
                    app.finish_in(t, reason)
                    self.reply(403); return
                self.reply(200, {"sessionId": t.id, "files": t.tokens})
            except OSError:
                app.finish_in(t, "连接已断开")
        elif route.path == API + "upload":
            args = [query.get(key) for key in ("sessionId", "fileId", "token")]
            if not all(args):
                self.reply(400); return
            t, item = app.claim(source, *args)
            if item is None:
                self.reply(403); return
            try:
                declared = self.headers.get("Content-Length")
                encoding = self.headers.get("Transfer-Encoding", "").strip().lower()
                if encoding:
                    if encoding != "chunked" or declared is not None:
                        raise ValueError("不支持的传输格式")
                elif declared is None or int(declared) != item["size"]:
                    raise ValueError("文件大小不一致")
                self.connection.watch(t)
                try:
                    app.receive(t, args[1], item, self.rfile, encoding == "chunked")
                finally:
                    self.connection.watch(None)
            except StopTransfer:
                return  # Cancellation has already been reported to the panel.
            except (ValueError, OSError) as exc:
                app.finish_in(t, str(exc) if isinstance(exc, ValueError) else "连接中断或无法写入接收目录")
                self.reply(422 if isinstance(exc, BadChecksum) else 400 if isinstance(exc, ValueError) else 500)
            else:
                self.reply(200)
        elif route.path == API + "cancel":
            with app.lock:
                t = app.inbound
                if (t is None or t.address != source
                        or not matches(t.id, query.get("sessionId"))):
                    t = None
            if t:
                app.finish_in(t, "cancelled")
            self.reply(200 if t else 403)
        else:
            self.reply(404)


class LocalSend:
    def __init__(self, address, prefix, alias, destination, identity, port=PORT):
        self.address, self.destination = address, Path(destination)
        self.network = ipaddress.IPv4Network(f"{address}/{prefix}", strict=False)
        self.lock = threading.RLock()
        self.active = threading.Event()
        self.closed = threading.Event()
        self.inbound = self.outbound = None
        self.peers = {}
        self.tls, fp, pem = make_tls(identity)
        self.client_tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        self.client_tls.sslsocket_class = TransferSocket
        self.client_tls.check_hostname = False
        self.client_tls.verify_mode = ssl.CERT_NONE  # Discovery identity is pinned for file transfers.
        self.client_tls.minimum_version = ssl.TLSVersion.TLSv1_2
        self.client_tls.load_cert_chain(pem)
        self.registrations = {}
        self.registration_slots = threading.BoundedSemaphore(4)
        try:
            self.server = Server((address, port), self)
        except OSError as exc:
            if not port or (getattr(exc, "winerror", None) != 10048 and exc.errno not in (48, 98)):
                raise
            self.server = Server((address, 0), self)
        self.info = dict(alias=alias[:64], version="2.2", deviceModel="Windows", deviceType="desktop",
                         fingerprint=fp, port=self.server.server_port, protocol="https", download=False)
        self.multicast = None

    def network_peer(self, address):
        try:
            candidate = ipaddress.IPv4Address(address)
            return (candidate in self.network and candidate not in
                    (self.network.network_address, self.network.broadcast_address))
        except ipaddress.AddressValueError:
            return False

    def remember(self, data, source):
        fp, alias, port = data.get("fingerprint"), data.get("alias"), data.get("port")
        protocol = data.get("protocol")
        if (not self.active.is_set() or not self.network_peer(source)
                or not isinstance(fp, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", fp)
                or not isinstance(alias, str) or not alias.strip() or protocol != "https"
                or type(port) is not int or not 0 < port <= 65535
                or not str(data.get("version", "")).startswith("2.")):
            return None
        alias = label(alias, 64)
        if not alias:
            return None
        fp = fp.lower()
        if fp == self.info["fingerprint"].lower():
            return None
        kind = data.get("deviceType")
        descriptor = {"mobile": "手机", "desktop": "电脑", "tablet": "平板"}.get(kind, "设备") if isinstance(kind, str) else "设备"
        model = data.get("deviceModel")
        descriptor += " · " + label(model, 50) if isinstance(model, str) and model else ""
        with self.lock:
            if not self.active.is_set():
                return None
            old = self.peers.get(fp)
            if old is None and len(self.peers) >= 128:
                return None
            self.peers[fp] = (source, port, alias[:64], descriptor, time.monotonic())
            if old is None or old[:4] != self.peers[fp][:4]:
                emit("peer", id=fp, name=alias, model=descriptor, address=source)
        return fp

    def announce(self, needs_reply):
        self.multicast.sendto(json.dumps(dict(self.info, announce=needs_reply)).encode(), (GROUP, PORT))

    def discover(self):
        last = 0
        while not self.closed.is_set():
            now = time.monotonic()
            if self.active.is_set() and now - last >= 12:
                last = now
                try:
                    self.announce(True)
                except OSError:
                    pass
            try:
                packet, (source, _) = self.multicast.recvfrom(4096)
                data = json.loads(packet)
                fp = self.remember(data, source) if isinstance(data, dict) else None
                if fp and data.get("announce") is True:
                    self.announce(False)
                    self.register(fp)
            except (ValueError, OSError, RecursionError):
                pass
            with self.lock:
                for fingerprint, peer in list(self.peers.items()):
                    if now - peer[4] > 65:
                        del self.peers[fingerprint]
                        self.registrations.pop(fingerprint, None)
                        emit("peer_gone", id=fingerprint)
                t = self.inbound
                if t and t.accepted and now - t.touched > IDLE_TIMEOUT:
                    self.finish_in(t, "等待文件超时")

    def register(self, fp):
        with self.lock:
            peer = self.peers.get(fp)
            now = time.monotonic()
            if not peer or now - self.registrations.get(fp, -100) < 10 or not self.registration_slots.acquire(False):
                return
            self.registrations[fp] = now

        def reply_to_peer():
            try:
                self.request(peer, fp, "register", json.dumps(self.info).encode(), timeout=3)
            except (OSError, ValueError, http.client.HTTPException):
                pass
            finally:
                self.registration_slots.release()

        threading.Thread(target=reply_to_peer, daemon=True).start()

    def offer(self, data, source):
        info, raw = data.get("info"), data.get("files")
        if (not isinstance(info, dict) or not isinstance(info.get("alias"), str)
                or not isinstance(raw, dict) or not 0 < len(raw) <= MAX_FILES):
            raise ValueError("无效的文件请求")
        sender = label(info["alias"], 80) or "未知设备"
        files = {}
        for id, file in raw.items():
            if not isinstance(file, dict) or not 0 < len(id) <= 128 or file.get("id") != id or label(id, 128) != id:
                raise ValueError("无效的文件标识")
            name, size, digest = safe_name(file.get("fileName")), file.get("size"), file.get("sha256")
            if (type(size) is not int or not 0 <= size <= MAX_BYTES
                    or digest is not None and (not isinstance(digest, str)
                                               or not re.fullmatch(r"[0-9A-Fa-f]{64}", digest))):
                raise ValueError("无效的文件信息")
            files[id] = {"name": name, "size": size, "sha256": digest}
        t = Transfer(random_id(), source, files)
        if t.total > MAX_BYTES:
            raise ValueError("文件超出单次上限")
        with self.lock:
            if not self.active.is_set() or self.inbound or self.outbound:
                return None
            t.tokens = {id: random_id() for id in files}
            self.inbound = t
            emit("asked", id=t.id, sender=sender, address=source, total=t.total,
                 files=[{"name": item["name"]} for item in files.values()])
        return t

    def finish_in(self, t, reason=None):
        with self.lock:
            if self.inbound is not t:
                return
            self.inbound = None
            if reason:
                t.cancel()
                emit("lost", id=t.id, reason=reason, names=list(t.saved.values()))
            else:
                emit("stored", id=t.id, names=list(t.saved.values()), total=t.total)

    def claim(self, source, session, file_id, token):
        with self.lock:
            t = self.inbound
            if (not t or not t.accepted or t.stop.is_set() or t.address != source or t.id != session
                    or file_id not in t.tokens or file_id in t.claimed
                    or not matches(t.tokens[file_id], token)):
                return None, None
            t.claimed.add(file_id)
            t.touched = time.monotonic()
            return t, t.files[file_id]

    def receive(self, t, file_id, item, source, chunked):
        def read_exact(limit):
            while limit:
                if t.stop.is_set():
                    raise StopTransfer
                block = source.read(min(limit, CHUNK))
                if not block:
                    raise ValueError("文件未传完")
                limit -= len(block)
                yield block

        def blocks():
            if not chunked:
                yield from read_exact(item["size"])
                return
            remaining = item["size"]
            while True:
                line = source.readline(128)
                if not line.endswith(b"\r\n") or not re.fullmatch(rb"[0-9A-Fa-f]{1,16}", line[:-2]):
                    raise ValueError("无效的数据块")
                size = int(line, 16)
                if size == 0:
                    if remaining or source.read(2) != b"\r\n":
                        raise ValueError("文件大小不一致")
                    return
                if size > remaining:
                    raise ValueError("文件超出声明大小")
                yield from read_exact(size)
                if source.read(2) != b"\r\n":
                    raise ValueError("无效的数据块")
                remaining -= size

        self.destination.mkdir(parents=True, exist_ok=True)
        fd, temp = tempfile.mkstemp(prefix=".localsend-", suffix=".part", dir=self.destination)
        count, digest = 0, hashlib.sha256()
        try:
            with os.fdopen(fd, "wb") as out:
                for block in blocks():
                    out.write(block)
                    digest.update(block)
                    count += len(block)
                    with self.lock:
                        if t.stop.is_set():
                            raise StopTransfer
                        t.progress[file_id] = count
                        t.touched = time.monotonic()
                        if t.touched - t.reported >= .15:
                            t.reported = t.touched
                            emit("incoming", id=t.id, done=sum(t.progress.values()), total=t.total)
            if item["sha256"] and not hmac.compare_digest(item["sha256"].lower(), digest.hexdigest()):
                raise BadChecksum("文件校验失败")
            with self.lock:
                if self.inbound is not t or t.stop.is_set():
                    raise StopTransfer
                name = Path(item["name"])
                for suffix in range(10000):
                    target = self.destination / (name.name if not suffix else f"{name.stem} ({suffix}){name.suffix}")
                    try:
                        if os.name == "nt":
                            os.rename(temp, target)  # Windows rename will not overwrite.
                        else:
                            os.link(temp, target)
                        break
                    except FileExistsError:
                        pass
                else:
                    raise OSError("No available destination name")
                t.saved[file_id] = target.name
                if len(t.saved) == len(t.files):
                    self.finish_in(t)
        finally:
            if os.path.exists(temp):
                os.unlink(temp)

    def request(self, peer, fingerprint, path, payload=b"", stream=None, size=0, on_block=None,
                timeout=15, transfer=None):
        from cryptography import x509

        # Keep the TCP/TLS timeout independent of the long consent timeout.
        conn = http.client.HTTPSConnection(peer[0], peer[1], timeout=min(3, timeout), context=self.client_tls,
                                           source_address=(self.address, 0))
        try:
            if transfer and transfer.stop.is_set():
                raise StopTransfer
            conn.connect()
            sock = conn.sock
            cert = sock.getpeercert(binary_form=True)
            if not cert or not matches(hashlib.sha256(cert).hexdigest(), fingerprint):
                raise ValueError("对方证书与发现时不一致，请重新发现设备")
            identity = x509.load_der_x509_certificate(cert)
            if not identity.not_valid_before_utc <= datetime.now(timezone.utc) <= identity.not_valid_after_utc:
                raise ValueError("对方证书不在有效期内，请检查双方系统时间")
            sock.settimeout(timeout)
            sock.watch(transfer)
            conn.putrequest("POST", API + path)
            conn.putheader("Content-Type", "application/octet-stream" if stream else "application/json")
            conn.putheader("Content-Length", str(size if stream else len(payload)))
            conn.endheaders()
            if stream:
                remaining = size
                while remaining:
                    on_block(0)
                    data = stream.read(min(remaining, CHUNK))
                    if not data:
                        raise ValueError("发送文件在传输前后发生变化")
                    conn.send(data)
                    remaining -= len(data)
                    on_block(len(data))
            elif payload:
                conn.send(payload)
            with conn.getresponse() as response:
                response_body = response.read(MAX_JSON + 1)
                if len(response_body) > MAX_JSON:
                    raise ValueError("响应超出限制")
                if response.length:
                    raise ValueError("对方响应不完整")
                return response.status, response_body
        finally:
            conn.close()

    def send_files(self, t, fp, paths):
        from contextlib import ExitStack

        session = peer = None
        acknowledged = []
        outcome, reason = "failed", None
        try:
            with self.lock:
                peer = self.peers.get(fp)
            if not peer or not isinstance(paths, list) or not 0 < len(paths) <= MAX_FILES:
                raise ValueError("设备已离线或文件数量超出限制")
            with ExitStack() as stack:
                ordered = []
                for filename in paths:
                    if t.stop.is_set():
                        raise StopTransfer
                    path = Path(filename)
                    name = safe_name(path.name)
                    stream = stack.enter_context(path.open("rb"))
                    file_stat = os.fstat(stream.fileno())
                    if not stat.S_ISREG(file_stat.st_mode):
                        raise ValueError("只支持发送普通文件")
                    id, size = random_id(), file_stat.st_size
                    t.total += size
                    ordered.append((id, name, size, stream))
                if t.total > MAX_BYTES:
                    raise ValueError("文件超出单次上限")
                if t.stop.is_set():
                    raise StopTransfer
                emit("send", id=t.id, state="waiting", total=t.total)
                files = {id: dict(id=id, fileName=name, size=size,
                                  fileType=mimetypes.guess_type(name)[0] or "application/octet-stream")
                         for id, name, size, _ in ordered}
                content = json.dumps(dict(info=self.info, files=files)).encode()
                status, result = self.request(peer, fp, "prepare-upload", content, timeout=100, transfer=t)
                if status in (204, 403):
                    outcome = "declined"; return
                if status == 401:
                    raise ValueError("对方要求 PIN；本版不支持，不能发送")
                if status == 409:
                    raise ValueError("对方正忙")
                if status == 429:
                    raise ValueError("对方请求过多，请稍后再试")
                if status != 200:
                    raise ValueError(f"对方未接受文件请求（HTTP {status}）")
                answer = json.loads(result)
                remote_id, tokens = answer["sessionId"], answer["files"]
                if not isinstance(remote_id, str) or not 0 < len(remote_id) <= 512 or label(remote_id, 512) != remote_id:
                    raise ValueError("对方返回无效的会话")
                session = remote_id
                if (not isinstance(tokens, dict) or not tokens or not tokens.keys() <= files.keys()
                        or any(not isinstance(v, str) or not 0 < len(v) < 513 for v in tokens.values())):
                    raise ValueError("对方返回无效的会话")
                t.total = sum(size for id, _, size, _ in ordered if id in tokens)
                moved = 0
                report = 0

                def progress(count):
                    nonlocal moved, report
                    if t.stop.is_set():
                        raise StopTransfer
                    moved += count
                    now = time.monotonic()
                    if now - report >= .15 or moved == t.total:
                        report = now
                        emit("send", id=t.id, state="sending", done=moved, total=t.total)

                for id, name, size, stream in ordered:
                    if id not in tokens:
                        continue
                    progress(0)
                    route = "upload?" + urlencode(dict(sessionId=session, fileId=id, token=tokens[id]))
                    status, _ = self.request(peer, fp, route, stream=stream, size=size, on_block=progress, transfer=t)
                    if status == 422:
                        raise ValueError("对方文件校验失败，请重新发送")
                    if status != 200:
                        raise ValueError(f"对方未确认收到文件（HTTP {status}）")
                    acknowledged.append(name)
                outcome = "sent"
        except StopTransfer:
            outcome = "cancelled"
        except (ValueError, KeyError, TypeError, OSError, http.client.HTTPException, RecursionError) as exc:
            if t.stop.is_set():
                outcome = "cancelled"
            elif isinstance(exc, (FileNotFoundError, PermissionError, IsADirectoryError)):
                reason = "文件已移动或无权读取，请重新选择文件"
            elif isinstance(exc, TimeoutError):
                reason = "等待对方响应超时，请确认对方已打开 LocalSend"
            elif isinstance(exc, ssl.SSLError):
                reason = "加密连接失败，请确认对方已开启 HTTPS"
            elif isinstance(exc, (ConnectionError, http.client.RemoteDisconnected)):
                reason = "连接已断开，请检查双方网络并重新发现设备"
            elif isinstance(exc, (UnicodeError, json.JSONDecodeError, KeyError, TypeError, RecursionError)):
                reason = "对方响应格式无效"
            elif isinstance(exc, ValueError):
                reason = str(exc)
            else:
                reason = "设备无法连接或文件不可读取"
        finally:
            if peer and session and outcome not in ("sent", "declined"):
                try:
                    self.request(peer, fp, "cancel?" + urlencode({"sessionId": session}), timeout=2)
                except (ValueError, OSError, http.client.HTTPException):
                    pass
            with self.lock:
                if self.outbound is t:
                    self.outbound = None
                emit("send", id=t.id, state=outcome, reason=reason, total=t.total, names=acknowledged)

    def command(self, data):
        kind, id = data.get("do"), data.get("id")
        with self.lock:
            t = self.inbound
            if kind == "look":
                if data.get("on") is True:
                    self.active.set()
                    try:
                        self.announce(True)
                    except OSError:
                        pass
                    print("localsend: discovery on", file=sys.stderr, flush=True)
                else:
                    self.active.clear()
                    if t:
                        self.finish_in(t, "cancelled")
                    if self.outbound:
                        self.outbound.cancel()
                    for fp in self.peers:
                        emit("peer_gone", id=fp)
                    self.peers.clear()
                    self.registrations.clear()
                    print("localsend: discovery off", file=sys.stderr, flush=True)
            elif kind == "answer" and t and t.id == id and not t.answer.is_set():
                t.accepted = data.get("accept") is True
                t.touched = time.monotonic()
                t.answer.set()
            elif kind == "cancel":
                if t and t.id == id:
                    self.finish_in(t, "cancelled")
                if self.outbound and self.outbound.id == id:
                    self.outbound.cancel()
            elif kind == "send":
                if not self.active.is_set() or t or self.outbound:
                    emit("send", id=id, state="failed", reason="未开始发现或当前正忙")
                    return
                self.outbound = Transfer(id)
                threading.Thread(target=self.send_files,
                                 args=(self.outbound, data.get("peer"), data.get("files")), daemon=True).start()

    def start(self):
        udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
        try:
            udp.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            udp.bind(("", PORT))
            network = socket.inet_aton(self.address)
            udp.setsockopt(socket.IPPROTO_IP, socket.IP_ADD_MEMBERSHIP, socket.inet_aton(GROUP) + network)
            udp.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, network)
            udp.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_TTL, 1)
            udp.settimeout(1)
        except OSError:
            udp.close()
            self.server.server_close()
            raise
        self.multicast = udp
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        threading.Thread(target=self.discover, daemon=True).start()

    def close(self):
        self.active.clear()
        self.closed.set()
        with self.lock:
            if self.inbound:
                self.finish_in(self.inbound, "cancelled")
            if self.outbound:
                self.outbound.cancel()
        if self.multicast:
            self.multicast.close()
        self.server.shutdown()
        self.server.server_close()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--address", required=True)
    parser.add_argument("--prefix", type=int, required=True)
    parser.add_argument("--name", required=True)
    parser.add_argument("--folder", required=True)
    args = parser.parse_args()
    # The Windows panel sets this to its private plugin data directory.
    app = LocalSend(args.address, args.prefix, args.name, args.folder, Path(os.environ["LOCALAPPDATA"]))
    app.start()
    try:
        for line in sys.stdin:
            try:
                cmd = json.loads(line)
                if isinstance(cmd, dict):
                    app.command(cmd)
            except (ValueError, OSError):
                print("localsend: invalid panel command", file=sys.stderr, flush=True)
    finally:
        app.close()


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError) as exc:
        print(f"localsend: {type(exc).__name__} ({getattr(exc, 'winerror', None) or getattr(exc, 'errno', None)})",
              file=sys.stderr, flush=True)
        sys.exit(1)
