# The plug's side of the `aker-mcp remote` protocol (docs/remote.md), for any engine scripted in Python: the connection
# on a thread of its own, every request run on the engine's main thread in update(), and the engine's own work in an
# object with hello() and dispatch(). Blender's addon and Unreal's plug carry a copy of this package (see README).
import io
import json
import math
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
    is ready, or `Deferred.PENDING`; it may raise RequestError. Past `timeout_s` the request fails with `timeout_message`.
    `cleanup()`, if given, runs once whatever the end: answered, failed, timed out, or dropped with its connection."""

    PENDING = object()

    def __init__(self, poll, timeout_s=15.0, timeout_message="the engine did not finish in time", cleanup=None):
        self.poll = poll
        self.until = time.monotonic() + timeout_s
        self.timeout_message = timeout_message
        self._cleanup = cleanup

    def finish(self):
        cleanup, self._cleanup = self._cleanup, None
        if cleanup is not None:
            try:
                cleanup()
            except Exception:
                pass


def finite(value):
    """The value with every NaN and infinity as a string ("nan", "inf"): JSON has neither, and a reply that cannot be
    written is a reply the bridge waits for until its timeout."""
    if isinstance(value, float) and not math.isfinite(value):
        return str(value)
    if isinstance(value, dict):
        return {k: finite(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [finite(v) for v in value]
    return value


def hello_refusal(answer):
    """Why a hello's answer is not the bridge's acceptance, or None when it is."""
    if not isinstance(answer, dict):
        return f"the bridge answered the hello with {answer!r}, not an object"
    if answer.get("error") is not None:
        return f"the bridge refused the hello: {answer.get('error')}"
    return None


class Plug:
    """Connects to the bridge at `url` and serves it with `engine`. start() opens the connection on a thread of its own
    (retrying while the bridge is away); update(), on the engine's main thread, runs what arrived.

    The engine is an object with:
      hello() -> dict             the hello's params (engine, version, language, capabilities, project, window, pid)
      dispatch(method, params)    the result, as JSON-able values, or a Deferred; RequestError for a refusal
      tick()                      optional, called at every update() before the requests

    Every request is answered on the connection it came on: one that came before a reconnect is dropped, not answered
    on the new connection, where its id would mean nothing (or another request).
    """

    HELLO_TIMEOUT = 10.0
    STOP_WAIT = 2.0  # how long stop() waits for the socket's thread to leave

    def __init__(self, url, engine, on_status=None):
        self.url = url
        self.engine = engine
        self.status = "disconnected"
        self.error = None
        self._on_status = on_status
        # The connection, the one still waiting for the hello's answer, and the run's stop change together, under this
        # lock: stop() then closes whichever there is, and nothing is connected after it.
        self._socket_lock = threading.Lock()
        self._socket = None
        self._opening = None
        self._thread = None
        self._stop = threading.Event()
        self._inbox = queue.Queue()
        self._hello = None
        self._deferred = []
        self._stderr = None
        self._tee = None
        self._tee_for = None  # the connection the stderr Tee was put in for
        self._log_lock = threading.Lock()
        self._logs_this_second = (0.0, 0, 0)
        self._updating = False

    # ---- life ----------------------------------------------------------------------------------------------------

    def start(self):
        if self._thread is not None and self._thread.is_alive():
            return
        self._hello = dict(self.engine.hello(), protocol=PROTOCOL)  # read here: the engine is not for the socket's thread
        # A stop of its own for each run: the thread of an earlier run, if still leaving (held in a connect), keeps its
        # own, set, and does not come back to life with this one.
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, args=(self._stop,), name="AkerMCP plug", daemon=True)
        self._thread.start()

    def stop(self):
        with self._socket_lock:
            self._stop.set()
            sockets = [ws for ws in (self._socket, self._opening) if ws is not None]
            self._socket = None  # what is still in the inbox from it is not run
        for ws in sockets:
            ws.close()  # a hello the bridge is slow to answer does not hold the stop either
        if self._thread is not None:
            self._thread.join(timeout=self.STOP_WAIT)
        self._thread = None
        self._uninstall_stderr()
        self._drop_deferred()
        self._set_status("disconnected")

    @property
    def stopped(self):
        return self._stop.is_set()

    def _set_status(self, status, error=None):
        self.status, self.error = status, error
        if self._on_status is not None:
            self._inbox.put(("status", None, None))

    def _thread_status(self, stop, status, error=None):
        """A status from the socket's thread, unless its run was stopped: then stop() has said the last word, and a newer
        run may be saying its own."""
        with self._socket_lock:
            if not stop.is_set():
                self._set_status(status, error)

    # ---- the socket's thread ---------------------------------------------------------------------------------------

    def _run(self, stop):
        delay = 1.0
        while not stop.is_set():
            ws = None
            try:
                self._thread_status(stop, "connecting")
                ws = WebSocket(self.url)
                with self._socket_lock:
                    if stop.is_set():
                        break  # stopped while connecting: the bridge's one place is not taken
                    self._opening = ws
                ws.settimeout(self.HELLO_TIMEOUT)
                ws.send_text(json.dumps({"jsonrpc": "2.0", "id": "hello", "method": "hello", "params": self._hello}))
                text = ws.recv()
                if text is None:
                    raise WebSocketError("the bridge closed the connection before answering the hello")
                refusal = hello_refusal(json.loads(text))
                if refusal is not None:
                    raise WebSocketError(refusal)
                ws.settimeout(None)
                with self._socket_lock:
                    self._opening = None
                    if stop.is_set():
                        break  # stopped while the answer came: not connected, not even for a moment
                    self._socket = ws
                    self._set_status("connected")
                    self._inbox.put(("connected", ws, None))
                delay = 1.0
                while not stop.is_set():
                    text = ws.recv()
                    if text is None:
                        break
                    try:
                        self._inbox.put(("message", ws, json.loads(text)))
                    except ValueError:
                        pass  # not JSON: nothing to answer
            except Refused as e:
                # A wrong token or origin will not get better by itself; another plug on the bridge may go away.
                self._thread_status(stop, "refused", str(e))
                if e.status in (401, 403):
                    stop.set()
                    break
            except Exception as e:  # whatever the cause, the thread lives on and connects again
                self._thread_status(stop, "disconnected", f"{type(e).__name__}: {e}" if not isinstance(e, (OSError, WebSocketError)) else str(e))
            finally:
                with self._socket_lock:
                    if self._opening is ws:
                        self._opening = None
                    if self._socket is ws:
                        self._socket = None
                if ws is not None:
                    ws.close()
                    self._inbox.put(("disconnected", ws, None))  # none for a connect that failed: nothing was there
            if stop.wait(delay):
                break
            delay = min(delay * 2, 10.0)

    # ---- the main thread -------------------------------------------------------------------------------------------

    def update(self, budget_s=0.05):
        """Runs what the bridge asked, on the calling (main) thread. Returns how many requests ran. A call made while
        one is running (an editor that pumps its frame inside a long operation) does nothing: requests are not nested."""
        if self._updating:
            return 0
        self._updating = True
        try:
            tick = getattr(self.engine, "tick", None)
            if tick is not None:
                tick()
            ran = 0
            until = time.monotonic() + budget_s
            while time.monotonic() < until or ran == 0:
                try:
                    kind, ws, message = self._inbox.get_nowait()
                except queue.Empty:
                    break
                # Of the connection they name only: a thread of a stopped run may say its own late, after a newer one.
                if kind == "connected":
                    if ws is self._socket:
                        self._install_stderr(ws)
                elif kind == "disconnected":
                    if ws is self._tee_for:
                        self._uninstall_stderr()
                    self._drop_deferred(ws)
                elif kind == "status" and self._on_status is not None:
                    self._on_status(self.status, self.error)
                elif kind == "message":
                    self._serve(ws, message)
                    ran += 1
            self._poll_deferred()
            return ran
        finally:
            self._updating = False

    def _serve(self, origin, message):
        if not isinstance(message, dict) or "method" not in message or "id" not in message:
            return  # an answer or a notification: the bridge sends neither, after the hello
        if origin is not self._socket:
            return  # from a connection that is gone: its id means nothing on the new one
        try:
            result = self.engine.dispatch(message["method"], message.get("params") or {})
        except RequestError as e:
            self._reply_error(origin, message["id"], str(e))
            return
        except Exception as e:  # the engine's own error, said as it is
            self._reply_error(origin, message["id"], f"{type(e).__name__}: {e}")
            return
        if isinstance(result, Deferred):
            self._deferred.append((origin, message["id"], result))
        else:
            self._send(origin, {"jsonrpc": "2.0", "id": message["id"], "result": result})

    def _poll_deferred(self):
        still = []
        for origin, request_id, deferred in self._deferred:
            if origin is not self._socket:
                deferred.finish()
                continue
            try:
                result = deferred.poll()
            except RequestError as e:
                self._reply_error(origin, request_id, str(e))
                deferred.finish()
                continue
            except Exception as e:
                self._reply_error(origin, request_id, f"{type(e).__name__}: {e}")
                deferred.finish()
                continue
            if result is not Deferred.PENDING:
                self._send(origin, {"jsonrpc": "2.0", "id": request_id, "result": result})
                deferred.finish()
            elif time.monotonic() > deferred.until:
                self._reply_error(origin, request_id, deferred.timeout_message)
                deferred.finish()
            else:
                still.append((origin, request_id, deferred))
        self._deferred = still

    def _drop_deferred(self, ws=None):
        """The pending answers of `ws`'s connection (of every one when None), given up: their cleanup runs."""
        kept = []
        for entry in self._deferred:
            if ws is None or entry[0] is ws:
                entry[2].finish()
            else:
                kept.append(entry)
        self._deferred = kept

    def _reply_error(self, origin, request_id, text):
        self._send(origin, {"jsonrpc": "2.0", "id": request_id, "error": {"code": -32000, "message": text}})

    def _send(self, origin, payload):
        """On `origin` only, and only while it is the connection: never on a newer one."""
        if origin is None or origin is not self._socket:
            return
        try:
            text = json.dumps(payload, allow_nan=False, default=repr)
        except ValueError:
            text = json.dumps(finite(payload), allow_nan=False, default=repr)
        try:
            origin.send_text(text)
        except (OSError, ConnectionError):
            pass  # the connection is gone; the socket's thread reconnects

    def log(self, level, text):
        """A line for get_console_logs, from any thread. Past 100 a second, the rest are counted."""
        with self._log_lock:
            now = time.monotonic()
            start, sent, dropped = self._logs_this_second
            notice = None
            if now - start >= 1.0:
                if dropped:
                    notice = {"jsonrpc": "2.0", "method": "log", "params": {"level": "warning", "message": f"({dropped} more lines dropped)"}}
                start, sent, dropped = now, 0, 0
            if sent >= 100:
                self._logs_this_second = (start, sent, dropped + 1)
                return
            self._logs_this_second = (start, sent + 1, dropped)
        ws = self._socket
        if notice is not None:
            self._send(ws, notice)
        self._send(ws, {"jsonrpc": "2.0", "method": "log", "params": {"level": level, "message": text}})

    # What the engine's Python prints on stderr (a script's traceback, an addon's error) is sent as errors too.
    def _install_stderr(self, ws=None):
        if self._tee is not None:
            return
        self._tee_for = ws
        plug = self

        class Tee(io.TextIOBase):
            def __init__(self, inner):
                self.inner = inner
                self.line = ""
                self.lock = threading.Lock()
                self.busy = threading.local()
                self.detached = False  # once uninstalled: writes go through, nothing is sent

            def write(self, text):
                self.inner.write(text)
                if self.detached or getattr(self.busy, "on", False):
                    return len(text)
                self.busy.on = True
                try:
                    with self.lock:
                        self.line += text
                        lines = []
                        while "\n" in self.line:
                            line, self.line = self.line.split("\n", 1)
                            if line.strip():
                                lines.append(line)
                    for line in lines:
                        plug.log("error", line)
                finally:
                    self.busy.on = False
                return len(text)

            def flush(self):
                self.inner.flush()

        self._stderr = sys.stderr
        self._tee = Tee(sys.stderr)
        sys.stderr = self._tee

    def _uninstall_stderr(self):
        tee, self._tee, self._tee_for = self._tee, None, None
        if tee is None:
            return
        tee.detached = True
        # Only if it is still ours on top: a script that redirected stderr after us (execute does) gets back what it
        # replaced when it is done, and a stderr someone else put over ours is theirs to keep.
        if sys.stderr is tee:
            sys.stderr = self._stderr
        self._stderr = None
