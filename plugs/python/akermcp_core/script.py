# execute and evaluate for an engine scripted in Python: the code run as a function body (so `return x` works and a last
# bare expression is returned), its prints captured, and a deadline that stops a script past its timeout.
import ast
import contextlib
import io
import sys
import time
import traceback

OUTPUT_LIMIT = 64 * 1024


class ScriptTimeout(BaseException):
    """Raised into a script past its timeout. A BaseException, as KeyboardInterrupt is: the `except Exception` a script
    wraps its own work in does not swallow it and run on. (A bare `except:` still can: Python stops tracing a thread
    whose trace function raised, so such a script then runs to its end.)"""


def as_function(code, filename="<execute>"):
    """The code as the body of a function: 'return x' works, and a last bare expression is returned too."""
    tree = ast.parse(code, filename, "exec")
    body = tree.body or [ast.Pass()]
    last = body[-1]
    if isinstance(last, ast.Expr):
        body[-1] = ast.copy_location(ast.Return(value=last.value), last)
    extra = {"type_params": []} if "type_params" in ast.FunctionDef._fields else {}
    func = ast.FunctionDef(name="__aker_execute__", args=ast.arguments(posonlyargs=[], args=[], vararg=None, kwonlyargs=[],
                                                                       kw_defaults=[], kwarg=None, defaults=[]),
                           body=body, decorator_list=[], returns=None, **extra)
    module = ast.Module(body=[func], type_ignores=[])
    ast.fix_missing_locations(module)
    return compile(module, filename, "exec")


@contextlib.contextmanager
def deadline(until, timeout_ms):
    """Until the monotonic time `until` (None: no limit), a trace function checks the time at every line and raises
    ScriptTimeout past it. Python has no other way to stop a thread; a call into the engine's C or C++ code (a render, a
    build) runs to its end, and the line after it stops."""
    if until is None:
        yield
        return
    previous = sys.gettrace()

    def tracer(frame, event, arg):
        if time.monotonic() > until:
            raise ScriptTimeout(f"the script ran past its {timeout_ms} ms (timeout_ms)")
        return tracer

    sys.settrace(tracer)
    try:
        yield
    finally:
        sys.settrace(previous)


def _until(timeout_ms):
    return time.monotonic() + timeout_ms / 1000.0 if timeout_ms and timeout_ms > 0 else None


def execute(code, timeout_ms, scope_for, to_json):
    """Runs `code`; `scope_for(log)` gives its globals (log prints into the output). {success, returnValue, output, error}."""
    output = io.StringIO()

    def log(*parts):
        print(*parts, file=output)

    started = time.monotonic()
    try:
        compiled = as_function(code)
    except SyntaxError as e:
        return {"success": False, "returnValue": None, "output": "", "error": f"SyntaxError: {e.msg} (line {e.lineno})"}
    scope = scope_for(log)
    try:
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(output), deadline(_until(timeout_ms), timeout_ms):
            exec(compiled, scope)
            value = scope["__aker_execute__"]()
        result = {"success": True, "returnValue": to_json(value), "error": None}
    except ScriptTimeout as e:
        result = {"success": False, "returnValue": None, "error": f"TimeoutError: {e}"}
    except SystemExit as e:
        # sys.exit() in a script ends the script, not the editor: past here it would reach the editor's own loop.
        result = {"success": False, "returnValue": None, "error": f"the script called sys.exit({e.code!r})"}
    except Exception as e:  # the script's own error is the answer, not the plug's
        frames = [f for f in traceback.extract_tb(e.__traceback__) if f.filename == "<execute>"]
        where = f" (line {frames[-1].lineno})" if frames else ""
        result = {"success": False, "returnValue": None, "error": f"{type(e).__name__}: {e}{where}"}
    text = output.getvalue()
    if len(text) > OUTPUT_LIMIT:
        text = text[:OUTPUT_LIMIT] + f"\n... ({len(text) - OUTPUT_LIMIT} more characters)"
    result["output"] = text
    result["elapsedMs"] = int((time.monotonic() - started) * 1000)
    return result


def evaluate(expressions, timeout_ms, scope, to_json):
    """Every expression in the same frame, each its own error, all within one `timeout_ms`. Each is traced on its own: a
    probe that ran past the time is that probe's error, and the ones after it are not evaluated."""
    until = _until(timeout_ms)
    out = []
    for expression in expressions:
        if until is not None and time.monotonic() > until:
            out.append({"error": f"not evaluated: the probes ran past their {timeout_ms} ms"})
            continue
        try:
            with deadline(until, timeout_ms):
                value = eval(compile(str(expression), "<probe>", "eval"), scope)
            out.append({"value": to_json(value)})
        except ScriptTimeout as e:
            out.append({"error": f"TimeoutError: {e}"})
        except SystemExit as e:
            out.append({"error": f"the probe called sys.exit({e.code!r})"})
        except Exception as e:
            out.append({"error": f"{type(e).__name__}: {e}"})
    return out


def timeout_of(params, default=5000):
    """The request's timeoutMs. Missing, 0, negative or not a finite number is the default: never no limit, since the
    bridge waits only timeoutMs plus 5 s, and a script left without one would hold the editor past it."""
    try:
        value = int(float(params.get("timeoutMs")))
    except (TypeError, ValueError, OverflowError):
        return default
    return value if value > 0 else default
