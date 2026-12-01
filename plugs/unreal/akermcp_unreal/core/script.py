# execute and evaluate for an engine scripted in Python: the code run as a function body (so `return x` works and a last
# bare expression is returned), its prints captured, and a deadline that stops a script past its timeout.
import ast
import contextlib
import io
import sys
import time
import traceback

OUTPUT_LIMIT = 64 * 1024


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
def deadline(timeout_ms):
    """Python has no way to stop a thread: a trace function checks the time at every line and raises past it. A call
    into the engine's C or C++ code (a render, a build) runs to its end; the line after it stops."""
    if not timeout_ms or timeout_ms <= 0:
        yield
        return
    until = time.monotonic() + timeout_ms / 1000.0
    previous = sys.gettrace()

    def tracer(frame, event, arg):
        if time.monotonic() > until:
            raise TimeoutError(f"the script ran past its {timeout_ms} ms (timeout_ms)")
        return tracer

    sys.settrace(tracer)
    try:
        yield
    finally:
        sys.settrace(previous)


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
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(output), deadline(timeout_ms):
            exec(compiled, scope)
            value = scope["__aker_execute__"]()
        result = {"success": True, "returnValue": to_json(value), "error": None}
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
    """Every expression in the same frame, each its own error."""
    out = []
    with deadline(timeout_ms):
        for expression in expressions:
            try:
                out.append({"value": to_json(eval(compile(str(expression), "<probe>", "eval"), scope))})
            except Exception as e:
                out.append({"error": f"{type(e).__name__}: {e}"})
    return out


def timeout_of(params, default=5000):
    try:
        return max(0, int(float(params.get("timeoutMs") or default)))
    except (TypeError, ValueError):
        return default
