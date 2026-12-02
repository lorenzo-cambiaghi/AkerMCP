# The Python plugs' shared core (plugs/python/akermcp_core), in plain CPython: no editor, no network beyond loopback.
#   python -m unittest discover -s plugs/python/test -v
import json
import os
import socket
import sys
import threading
import time
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))

from akermcp_core import rpc, script, ws  # noqa: E402


def run(code, timeout_ms=200):
    return script.execute(code, timeout_ms, lambda log: {"log": log}, lambda v: v)


class Execute(unittest.TestCase):
    def test_last_expression_is_returned_and_prints_are_output(self):
        r = run("print('hi')\n1 + 1")
        self.assertTrue(r["success"])
        self.assertEqual(r["returnValue"], 2)
        self.assertIn("hi", r["output"])

    def test_a_loop_that_never_ends_is_stopped(self):
        started = time.monotonic()
        r = run("while True:\n    pass")
        self.assertFalse(r["success"])
        self.assertIn("ran past", r["error"])
        self.assertLess(time.monotonic() - started, 2.0)

    def test_the_timeout_is_not_swallowed_by_except_exception(self):
        # A TimeoutError (an Exception) was caught here; Python then stopped tracing the thread, and the rest ran unbounded.
        code = ("try:\n    while True:\n        pass\nexcept Exception:\n    pass\n"
                "import time\nt = time.monotonic()\nwhile time.monotonic() - t < 2:\n    pass\n'done'")
        started = time.monotonic()
        r = run(code)
        self.assertFalse(r["success"], r)
        self.assertLess(time.monotonic() - started, 1.5)

    def test_sys_exit_ends_the_script_not_the_editor(self):
        r = run("import sys\nsys.exit(3)")
        self.assertFalse(r["success"])
        self.assertIn("sys.exit(3)", r["error"])


class Evaluate(unittest.TestCase):
    def test_one_budget_for_all_the_probes(self):
        started = time.monotonic()
        out = script.evaluate(["sum(1 for _ in iter(int, 1))", "1 + 1"], 200, {}, lambda v: v)
        self.assertIn("ran past", out[0]["error"])
        self.assertIn("not evaluated", out[1]["error"])
        self.assertLess(time.monotonic() - started, 1.5)

    def test_each_probe_its_own_error(self):
        out = script.evaluate(["1 / 0", "2 * 3"], 500, {}, lambda v: v)
        self.assertIn("ZeroDivisionError", out[0]["error"])
        self.assertEqual(out[1]["value"], 6)

    def test_timeout_of(self):
        self.assertEqual(script.timeout_of({}), 5000)
        self.assertEqual(script.timeout_of({"timeoutMs": 0}), 5000)
        self.assertEqual(script.timeout_of({"timeoutMs": "inf"}), 5000)
        self.assertEqual(script.timeout_of({"timeoutMs": 250.0}), 250)


class FakeSocket:
    def __init__(self):
        self.sent = []

    def send_text(self, text):
        self.sent.append(json.loads(text))

    def close(self):
        pass


class Engine:
    def __init__(self, answer=lambda method, params: {"ok": True}):
        self.answer = answer
        self.calls = []

    def hello(self):
        return {"engine": "Test"}

    def dispatch(self, method, params):
        self.calls.append(method)
        return self.answer(method, params)


class Plug(unittest.TestCase):
    def test_a_request_of_a_connection_that_went_is_not_even_run(self):
        # An execute whose connection is gone has nobody to answer, and its effects would be nobody's.
        engine = Engine()
        plug = rpc.Plug("ws://127.0.0.1:1/", engine)
        old, new = FakeSocket(), FakeSocket()
        plug._socket = new
        plug._inbox.put(("message", old, {"jsonrpc": "2.0", "id": 1, "method": "execute"}))
        plug._inbox.put(("message", new, {"jsonrpc": "2.0", "id": 2, "method": "scene.roots"}))
        plug.update()
        self.assertEqual(engine.calls, ["scene.roots"])

    def test_stop_cleans_what_was_still_waiting(self):
        cleaned = []
        plug = rpc.Plug("ws://127.0.0.1:1/", Engine(lambda m, p: rpc.Deferred(lambda: rpc.Deferred.PENDING,
                                                                              cleanup=lambda: cleaned.append(True))))
        sock = FakeSocket()
        plug._socket = sock
        plug._inbox.put(("message", sock, {"jsonrpc": "2.0", "id": 1, "method": "capture"}))
        plug.update()
        plug.stop()
        self.assertEqual(cleaned, [True])

    def test_a_request_is_answered_on_its_own_connection_only(self):
        plug = rpc.Plug("ws://127.0.0.1:1/", Engine())
        old, new = FakeSocket(), FakeSocket()
        plug._socket = new
        plug._inbox.put(("message", old, {"jsonrpc": "2.0", "id": 1, "method": "scene.roots"}))
        plug._inbox.put(("message", new, {"jsonrpc": "2.0", "id": 2, "method": "scene.roots"}))
        plug.update()
        self.assertEqual(old.sent, [])
        self.assertEqual([m["id"] for m in new.sent], [2])

    def test_a_deferred_of_a_connection_that_went_is_dropped_and_cleaned(self):
        cleaned = []
        deferred = rpc.Deferred(lambda: rpc.Deferred.PENDING, cleanup=lambda: cleaned.append(True))
        plug = rpc.Plug("ws://127.0.0.1:1/", Engine(lambda m, p: deferred))
        old, new = FakeSocket(), FakeSocket()
        plug._socket = old
        plug._inbox.put(("message", old, {"jsonrpc": "2.0", "id": 1, "method": "capture"}))
        plug.update()
        plug._socket = new
        plug.update()
        self.assertEqual(cleaned, [True])
        self.assertEqual(old.sent + new.sent, [])

    def test_a_deferred_past_its_time_is_an_error_and_cleaned(self):
        cleaned = []
        plug = rpc.Plug("ws://127.0.0.1:1/", Engine(lambda m, p: rpc.Deferred(lambda: rpc.Deferred.PENDING, timeout_s=0,
                                                                              cleanup=lambda: cleaned.append(True))))
        sock = FakeSocket()
        plug._socket = sock
        plug._inbox.put(("message", sock, {"jsonrpc": "2.0", "id": 7, "method": "capture"}))
        plug.update()
        time.sleep(0.05)  # Windows' monotonic clock moves in steps of about 15 ms
        plug.update()
        self.assertEqual(cleaned, [True])
        self.assertEqual(sock.sent[0]["id"], 7)
        self.assertIn("error", sock.sent[0])

    def test_a_nan_in_an_answer_is_sent_not_lost(self):
        plug = rpc.Plug("ws://127.0.0.1:1/", Engine(lambda m, p: {"z": float("nan"), "v": [1.0, float("inf")]}))
        sock = FakeSocket()
        plug._socket = sock
        plug._inbox.put(("message", sock, {"jsonrpc": "2.0", "id": 3, "method": "node.get"}))
        plug.update()
        self.assertEqual(sock.sent[0]["result"], {"z": "nan", "v": [1.0, "inf"]})

    def test_update_does_not_nest(self):
        inner = []
        plug = None

        def answer(method, params):
            inner.append(plug.update())
            return None

        plug = rpc.Plug("ws://127.0.0.1:1/", Engine(answer))
        sock = FakeSocket()
        plug._socket = sock
        for i in range(2):
            plug._inbox.put(("message", sock, {"jsonrpc": "2.0", "id": i, "method": "execute"}))
        plug.update()
        self.assertEqual(inner, [0, 0])
        self.assertEqual(len(sock.sent), 2)

    def test_a_hello_answer_that_is_not_an_object_is_a_refusal_not_a_crash(self):
        self.assertIn("not an object", rpc.hello_refusal(["unexpected"]))
        self.assertIn("refused", rpc.hello_refusal({"error": {"message": "bad"}}))
        self.assertIsNone(rpc.hello_refusal({"result": {"protocol": 1}}))

    def test_a_stderr_put_over_ours_is_left_in_place(self):
        plug = rpc.Plug("ws://127.0.0.1:1/", Engine())
        original = sys.stderr
        try:
            plug._install_stderr()
            theirs = open(os.devnull, "w")
            sys.stderr = theirs
            plug._uninstall_stderr()
            self.assertIs(sys.stderr, theirs)
            theirs.close()
        finally:
            sys.stderr = original


class WebSocketTests(unittest.TestCase):
    def test_the_mask_is_xor_with_the_repeated_key(self):
        payload = os.urandom(10007)
        mask = os.urandom(4)
        masked = ws.mask_payload(payload, mask)
        self.assertEqual(masked, bytes(b ^ mask[i & 3] for i, b in enumerate(payload)))
        self.assertEqual(ws.mask_payload(masked, mask), payload)

    def test_a_refusal_without_content_length_still_says_why(self):
        server = socket.socket()
        server.bind(("127.0.0.1", 0))
        server.listen(1)
        port = server.getsockname()[1]

        def bridge():
            conn, _ = server.accept()
            conn.recv(4096)
            conn.sendall(b"HTTP/1.1 401 Unauthorized\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n")
            time.sleep(0.2)  # the body after the headers, as a network may deliver it: it must be read, not found
            conn.sendall(b"wrong token\r\n")
            conn.close()

        thread = threading.Thread(target=bridge)
        thread.start()
        try:
            with self.assertRaises(ws.Refused) as caught:
                ws.WebSocket(f"ws://127.0.0.1:{port}/?token=x")
            self.assertEqual(caught.exception.status, 401)
            self.assertIn("wrong token", str(caught.exception))
        finally:
            thread.join(5)
            server.close()

    def test_close_is_not_held_by_a_send_that_never_ends(self):
        sock = ws.WebSocket.__new__(ws.WebSocket)
        sock._sock, peer = socket.socketpair()
        sock._buffer = bytearray()
        sock._send_lock = threading.Lock()
        sock.closed = False
        sock._send_lock.acquire()  # a send blocked on a full socket holds it
        try:
            done = threading.Event()
            threading.Thread(target=lambda: (sock.close(), done.set()), daemon=True).start()
            self.assertTrue(done.wait(3.0))
            self.assertTrue(sock.closed)
        finally:
            sock._send_lock.release()
            peer.close()


if __name__ == "__main__":
    unittest.main()
