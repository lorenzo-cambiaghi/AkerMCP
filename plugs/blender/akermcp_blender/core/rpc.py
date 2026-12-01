# The plug's side of the `aker-mcp remote` protocol (docs/remote.md), for any engine scripted in Python: the connection
# on a thread of its own, every request run on the engine's main thread in update(), and the engine's own work in an
# object with hello() and dispatch(). Blender's addon and Unreal's plug carry a copy of this package (see README).
import io
import json
import queue
import sys
import threading
import time

from .ws import Refused, WebSocket, WebSocketError

PROTOCOL = 1


class RequestError(Exception):
    """A request the plug refuses: its message is the tool's error, as the AI reads it."""


class Deferred:
    """An answer that comes on a later update(): an engine whose work finishes over frames (a screenshot the editor takes
    on its next frame) returns one from dispatch(). `poll()` is called once per update() and returns the result when it
    is ready, or `Deferred.PENDING`; it may raise RequestError. Past `timeout_s` the request fails with `timeout_message`."""

    PENDING = object()

    def __init__(self, poll, timeout_s=15.0, timeout_message="the engine did not finish in time"):
        self.poll = poll
        self.until = time.monotonic() + timeout_s
        self.timeout_message = timeout_message


class Plug:
    """Connects to the bridge at `url` and serves it with `engine`. start() opens the connection on a thread of its own
    (retrying while the bridge is away); update(), on the engine's main thread, runs what arrived.

    The engine is an object with:
      hello() -> dict             the hello's params (engine, version, language, capabilities, project, window, pid)
      dispatch(method, params)    the result, as JSON-able values, or a Deferred; RequestError for a refusal
      tick()                      optional, called at every update() before the requests
    """

    def __init__(self, url, engine, on_status=None):
        self.url = url
        self.engine = engine
        self.status = "disconnected"
        self.error = None
        self._on_status = on_status
        self._socket = None
        self._thread = None
        self._stop = threading.Event()
        self._inbox = queue.Queue()
        self._hello = None
        self._deferred = []
        self._stderr = None
        self._logs_this_second = (0.0, 0, 0)

    # ---- life ----------------------------------------------------------------------------------------------------

    def start(self):
        if self._thread is not None and self._thread.is_alive():
            return
        self._hello = dict(self.engine.hello(), protocol=PROTOCOL)  # read here: the engine is not for the socket's thread
        self._stop.clear()
        self._thread = threading.Thread(target=self._run, name="AkerMCP plug", daemon=True)
        self._thread.start()

    def stop(self):
        self._stop.set()
        ws = self._socket
        if ws is not None:
            ws.close()
        if self._thread is not None:
            self._thread.join(timeout=2.0)
        self._thread = None
        self._uninstall_stderr()
        self._deferred.clear()
        self._set_status("disconnected")

    @property
    def stopped(self):
        return self._stop.is_set()

    def _set_status(self, status, error=None):
        self.status, self.error = status, error
        if self._on_status is not None:
            self._inbox.put(("status", None))

    # ---- the socket's thread ---------------------------------------------------------------------------------------

    def _run(self):
        delay = 1.0
        while not self._stop.is_set():
            try:
                self._set_status("connecting")
                ws = WebSocket(self.url)
                self._socket = ws
                ws.send_text(json.dumps({"jsonrpc": "2.0", "id": "hello", "method": "hello", "params": self._hello}))
                answer = json.loads(ws.recv() or "null")
                if not isinstance(answer, dict) or answer.get("error") is not None:
                    raise WebSocketError(f"the bridge refused the hello: {(answer or {}).get('error')}")
                self._set_status("connected")
                self._inbox.put(("connected", None))
                delay = 1.0
                while not self._stop.is_set():
                    text = ws.recv()
                    if text is None:
                        break
                    try:
                        self._inbox.put(("message", json.loads(text)))
                    except ValueError:
                        pass  # not JSON: nothing to answer
            except Refused as e:
                # A wrong token or origin will not get better by itself; another plug on the bridge may go away.
                self._set_status("refused", str(e))
                if e.status in (401, 403):
                    self._stop.set()
                    break
            except (OSError, WebSocketError, ValueError) as e:
                self._set_status("disconnected", str(e))
            finally:
                if self._socket is not None:
                    self._socket.close()
                    self._socket = None
                self._inbox.put(("disconnected", None))
            if self._stop.wait(delay):
                break
            delay = min(delay * 2, 10.0)

    # ---- the main thread -------------------------------------------------------------------------------------------

    def update(self, budget_s=0.05):
        """Runs what the bridge asked, on the calling (main) thread. Returns how many requests ran."""
        tick = getattr(self.engine, "tick", None)
        if tick is not None:
            tick()
        self._poll_deferred()
        ran = 0
        until = time.monotonic() + budget_s
        while time.monotonic() < until or ran == 0:
            try:
                kind, message = self._inbox.get_nowait()
            except queue.Empty:
                break
            if kind == "connected":
                self._install_stderr()
            elif kind == "disconnected":
                self._uninstall_stderr()
                self._deferred.clear()
            elif kind == "status" and self._on_status is not None:
                self._on_status(self.status, self.error)
            elif kind == "message":
                self._serve(message)
                ran += 1
        return ran

    def _serve(self, message):
        if not isinstance(message, dict) or "method" not in message or "id" not in message:
            return  # an answer or a notification: the bridge sends neither, after the hello
        try:
            result = self.engine.dispatch(message["method"], message.get("params") or {})
        except RequestError as e:
            self._reply_error(message["id"], str(e))
            return
        except Exception as e:  # the engine's own error, said as it is
            self._reply_error(message["id"], f"{type(e).__name__}: {e}")
            return
        if isinstance(result, Deferred):
            self._deferred.append((message["id"], result))
        else:
            self._send({"jsonrpc": "2.0", "id": message["id"], "result": result})

    def _poll_deferred(self):
        still = []
        for request_id, deferred in self._deferred:
            try:
                result = deferred.poll()
            except RequestError as e:
                self._reply_error(request_id, str(e))
                continue
            except Exception as e:
                self._reply_error(request_id, f"{type(e).__name__}: {e}")
                continue
            if result is not Deferred.PENDING:
                self._send({"jsonrpc": "2.0", "id": request_id, "result": result})
            elif time.monotonic() > deferred.until:
                self._reply_error(request_id, deferred.timeout_message)
            else:
                still.append((request_id, deferred))
        self._deferred = still

    def _reply_error(self, request_id, text):
        self._send({"jsonrpc": "2.0", "id": request_id, "error": {"code": -32000, "message": text}})

    def _send(self, payload):
        ws = self._socket
        if ws is None:
            return
        try:
            ws.send_text(json.dumps(payload, allow_nan=False, default=repr))
        except (OSError, ConnectionError, ValueError):
            pass  # the connection is gone; the socket's thread reconnects

    def log(self, level, text):
        """A line for get_console_logs. Past 100 a second, the rest are counted."""
        now = time.monotonic()
        start, sent, dropped = self._logs_this_second
        if now - start >= 1.0:
            if dropped:
                self._send({"jsonrpc": "2.0", "method": "log", "params": {"level": "warning", "message": f"({dropped} more lines dropped)"}})
            start, sent, dropped = now, 0, 0
        if sent >= 100:
            self._logs_this_second = (start, sent, dropped + 1)
            return
        self._logs_this_second = (start, sent + 1, dropped)
        self._send({"jsonrpc": "2.0", "method": "log", "params": {"level": level, "message": text}})

    # What the engine's Python prints on stderr (a script's traceback, an addon's error) is sent as errors too.
    def _install_stderr(self):
        if self._stderr is not None:
            return
        plug = self

        class Tee(io.TextIOBase):
            def __init__(self, inner):
                self.inner = inner
                self.line = ""
                self.busy = threading.local()

            def write(self, text):
                self.inner.write(text)
                if getattr(self.busy, "on", False):
                    return len(text)
                self.busy.on = True
                try:
                    self.line += text
                    while "\n" in self.line:
                        line, self.line = self.line.split("\n", 1)
                        if line.strip():
                            plug.log("error", line)
                finally:
                    self.busy.on = False
                return len(text)

            def flush(self):
                self.inner.flush()

        self._stderr = sys.stderr
        sys.stderr = Tee(sys.stderr)

    def _uninstall_stderr(self):
        if self._stderr is not None:
            sys.stderr = self._stderr
            self._stderr = None
