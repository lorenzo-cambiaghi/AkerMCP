# A WebSocket client in the standard library alone: Blender's Python ships no WebSocket package, and an addon that
# needs a pip install is one most users never get working. Client side of RFC 6455, text messages, ws:// only (the
# bridge listens on loopback).
import base64
import hashlib
import os
import socket
import struct
import threading
from urllib.parse import urlsplit

_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
# The bridge's own limit: a larger message ends the session there too.
MAX_MESSAGE = 64 * 1024 * 1024


def mask_payload(payload, mask):
    """The payload XORed with the 4-byte mask, repeated: as one big integer, in C, not a byte at a time in Python (a
    2 MB screenshot took half a second on the editor's main thread)."""
    length = len(payload)
    if length == 0:
        return b""
    key = (mask * (length // 4 + 1))[:length]
    return (int.from_bytes(payload, "big") ^ int.from_bytes(key, "big")).to_bytes(length, "big")


class WebSocketError(Exception):
    pass


class Refused(WebSocketError):
    """The bridge answered the handshake with an HTTP error (401 token, 403 origin, 409 another plug)."""

    def __init__(self, status, text):
        super().__init__(f"the bridge refused the connection: {status} {text}".strip())
        self.status = status


class WebSocket:
    def __init__(self, url, timeout=10.0):
        parts = urlsplit(url)
        if parts.scheme != "ws":
            raise WebSocketError("only ws:// addresses: the bridge listens on 127.0.0.1")
        host = parts.hostname or "127.0.0.1"
        port = parts.port or 80
        target = (parts.path or "/") + ("?" + parts.query if parts.query else "")
        self._sock = socket.create_connection((host, port), timeout=timeout)
        self._buffer = bytearray()
        self._send_lock = threading.Lock()
        self.closed = False
        try:
            key = base64.b64encode(os.urandom(16)).decode("ascii")
            host_header = f"[{host}]:{port}" if ":" in host else f"{host}:{port}"
            request = (
                f"GET {target} HTTP/1.1\r\nHost: {host_header}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n"
            )
            self._sock.sendall(request.encode("ascii"))
            status, reason, headers = self._read_head()
            if status != 101:
                raise Refused(status, self._refusal_body(headers) or reason)
            accept = base64.b64encode(hashlib.sha1((key + _GUID).encode("ascii")).digest()).decode("ascii")
            if headers.get("sec-websocket-accept") != accept or headers.get("upgrade", "").lower() != "websocket":
                raise WebSocketError("the answer to the handshake is not a WebSocket's")
            # Reads block from here on: close() or interrupt() from another thread ends them.
            self._sock.settimeout(None)
        except BaseException:
            self._sock.close()
            raise

    # ---- handshake -------------------------------------------------------------------------------------------------

    def _read_head(self):
        while b"\r\n\r\n" not in self._buffer:
            if len(self._buffer) > 16384:
                raise WebSocketError("the handshake's answer has no end")
            chunk = self._sock.recv(4096)
            if not chunk:
                raise WebSocketError("the bridge closed the connection during the handshake")
            self._buffer += chunk
        end = self._buffer.index(b"\r\n\r\n")
        head = bytes(self._buffer[:end]).decode("latin-1")
        del self._buffer[: end + 4]
        lines = head.split("\r\n")
        first = lines[0].split(" ", 2)
        status = int(first[1]) if len(first) > 1 and first[1].isdigit() else 0
        reason = first[2] if len(first) > 2 else ""
        headers = {}
        for line in lines[1:]:
            if ":" in line:
                name, value = line.split(":", 1)
                headers[name.strip().lower()] = value.strip()
        return status, reason, headers

    def _refusal_body(self, headers):
        # The bridge says why in a short body: by its Content-Length, or up to the close it announces without one. A
        # second at most, 4 KB at most, then whatever came.
        try:
            declared = headers.get("content-length")
            length = min(int(declared), 4096) if declared is not None else 4096
            self._sock.settimeout(1.0)
            while len(self._buffer) < length:
                chunk = self._sock.recv(4096)
                if not chunk:
                    break
                self._buffer += chunk
        except (OSError, ValueError):
            pass
        return bytes(self._buffer[:4096]).decode("utf-8", "replace").strip()

    def settimeout(self, seconds):
        """A limit on each read (None: none). The plug uses it for the hello's answer."""
        self._sock.settimeout(seconds)

    # ---- frames ------------------------------------------------------------------------------------------------------

    def _read_exact(self, count):
        while len(self._buffer) < count:
            # A megabyte a read at most: a 64 MB frame header must not size one buffer for it before a byte came.
            chunk = self._sock.recv(min(1 << 20, max(65536, count - len(self._buffer))))
            if not chunk:
                raise ConnectionError("the connection was closed")
            self._buffer += chunk
        data = bytes(self._buffer[:count])
        del self._buffer[:count]
        return data

    def recv(self):
        """The next text message, or None once the connection is closed (by either side)."""
        message = bytearray()
        kind = None
        try:
            while True:
                b0, b1 = self._read_exact(2)
                fin, opcode = b0 & 0x80, b0 & 0x0F
                if b0 & 0x70:
                    raise WebSocketError("a frame with reserved bits set")
                if b1 & 0x80:
                    raise WebSocketError("a frame from the server must not be masked")
                length = b1 & 0x7F
                if length == 126:
                    length = struct.unpack(">H", self._read_exact(2))[0]
                elif length == 127:
                    length = struct.unpack(">Q", self._read_exact(8))[0]
                if opcode >= 8 and (length > 125 or not fin):
                    raise WebSocketError("a control frame longer than 125 bytes, or fragmented")
                if length > MAX_MESSAGE or len(message) + length > MAX_MESSAGE:
                    raise WebSocketError("a message larger than 64 MB")
                payload = self._read_exact(length)
                if opcode == 0x8:  # close: answered with its own code, then the connection is over
                    self._send_frame(0x8, payload[:2], ignore_errors=True)
                    self._shutdown()
                    return None
                if opcode == 0x9:  # ping
                    self._send_frame(0xA, payload)
                    continue
                if opcode == 0xA:  # pong
                    continue
                if opcode in (0x1, 0x2):
                    if kind is not None:
                        raise WebSocketError("a new message before the last one ended")
                    kind = opcode
                elif opcode == 0x0:
                    if kind is None:
                        raise WebSocketError("a continuation with no message to continue")
                else:
                    raise WebSocketError(f"unknown opcode {opcode}")
                message += payload
                if fin:
                    if kind == 0x1:
                        return message.decode("utf-8")
                    message, kind = bytearray(), None  # binary: not part of the protocol, skipped
        except (ConnectionError, OSError):
            self._shutdown()
            return None

    def send_text(self, text):
        self._send_frame(0x1, text.encode("utf-8"))

    def _send_frame(self, opcode, payload, ignore_errors=False):
        header = bytearray([0x80 | opcode])
        length = len(payload)
        if length < 126:
            header.append(0x80 | length)
        elif length < 65536:
            header.append(0x80 | 126)
            header += struct.pack(">H", length)
        else:
            header.append(0x80 | 127)
            header += struct.pack(">Q", length)
        mask = os.urandom(4)
        header += mask
        masked = mask_payload(payload, mask)
        with self._send_lock:
            if self.closed:
                if ignore_errors:
                    return
                raise ConnectionError("the connection is closed")
            try:
                self._sock.sendall(bytes(header) + masked)
            except OSError:
                # A frame half-sent leaves the stream unreadable: the connection is over.
                self._shutdown()
                if not ignore_errors:
                    raise ConnectionError("the connection was lost while sending")

    def close(self, code=1000):
        # The Close frame only if nothing else is being sent: a send blocked on a full socket holds the lock, and
        # waiting for it would hold close() too. Shutting the socket down is what ends that send.
        if self._send_lock.acquire(timeout=1.0):
            try:
                if not self.closed:
                    payload = struct.pack(">H", code)
                    mask = os.urandom(4)
                    self._sock.sendall(bytes([0x88, 0x80 | len(payload)]) + mask + mask_payload(payload, mask))
            except OSError:
                pass
            finally:
                self._send_lock.release()
        self._shutdown()

    def _shutdown(self):
        self.closed = True
        try:
            self._sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        try:
            self._sock.close()
        except OSError:
            pass
