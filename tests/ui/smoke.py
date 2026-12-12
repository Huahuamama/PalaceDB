"""Quick sanity check on the real application.

The full suite (`test_ui.py`, 600+ checks) takes minutes, so it is run only when a
change can plausibly break the grid, the host protocol, undo, or saving. This script
is the everyday alternative: launch the built exe, load a sample database, render
rows, edit a cell, undo/redo it, save, and fail on any page-level JavaScript
exception. About twenty seconds, and it catches the "the window is blank / the grid
is empty / the build is stale" class of breakage.

Usage:
    python tests/ui/smoke.py [path-to-cdb]

The exe path defaults to the Debug build; set PALACEDB_EXE to check another one
(the published build under dist/, for example). Exit codes: 0 pass, 1 failure,
3 no sample database to open.
"""
import ctypes, json, os, shutil, subprocess, sys, time, urllib.request
import websocket

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.environ.get("PALACEDB_EXE") or os.path.join(
    ROOT, "src", "PalaceDB.App", "bin", "Debug", "net8.0-windows", "PalaceDB.exe")
PORT = os.environ.get("PALACEDB_CDP_PORT", "9334")
FIXTURES = os.path.join(ROOT, "tests", "fixtures")

WORK = os.path.join(ROOT, ".ui-test-work", "smoke-" + time.strftime("%Y%m%d-%H%M%S"))
os.makedirs(WORK, exist_ok=True)
CDB = os.path.join(WORK, "smoke.cdb")

if len(sys.argv) > 1:
    SOURCE = sys.argv[1]
elif os.path.exists(os.path.join(FIXTURES, "TestData2.cdb")):
    SOURCE = os.path.join(FIXTURES, "TestData2.cdb")
elif os.path.exists(os.path.join(ROOT, "samples", "demo.cdb")):
    SOURCE = os.path.join(ROOT, "samples", "demo.cdb")
else:
    print("SKIP: no sample database (tests/fixtures/TestData2.cdb or samples/demo.cdb)")
    sys.exit(3)

if not os.path.exists(EXE):
    print("FAIL: not built yet:", EXE)
    print("      run: dotnet build src/PalaceDB.App/PalaceDB.App.csproj")
    sys.exit(1)

shutil.copy(SOURCE, CDB)
DATA_DIR = os.path.join(WORK, "appdata")
os.makedirs(DATA_DIR, exist_ok=True)


def park_windows(pid, offset=-4000):
    """Moves the window off the desktop: it keeps rendering, but does not cover the screen."""
    try:
        from ctypes import wintypes

        user32 = ctypes.windll.user32
        found = []

        @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
        def collect(hwnd, _):
            owner = wintypes.DWORD()
            user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
            if owner.value == pid and user32.IsWindowVisible(hwnd):
                found.append(hwnd)
            return True

        user32.EnumWindows(collect, 0)
        for hwnd in found:
            # SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
            user32.SetWindowPos(hwnd, 0, offset, offset, 0, 0, 0x0001 | 0x0004 | 0x0010)
    except Exception as error:  # pragma: no cover - cosmetic only
        print("note: could not park the window:", error)


started = time.time()
env = dict(os.environ, PALACEDB_CDP=PORT, PALACEDB_AUTOMATION="1", PALACEDB_DATA_DIR=DATA_DIR)
proc = subprocess.Popen([EXE, CDB], env=env)

ws = None
for _ in range(60):
    time.sleep(0.4)
    park_windows(proc.pid)
    try:
        with urllib.request.urlopen("http://127.0.0.1:%s/json/list" % PORT, timeout=2) as response:
            pages = [target for target in json.load(response) if target.get("type") == "page"]
        if pages:
            ws = websocket.create_connection(pages[0]["webSocketDebuggerUrl"], timeout=15)
            break
    except Exception:
        continue

if ws is None:
    print("FAIL: the app never exposed a DevTools target")
    proc.terminate()
    sys.exit(1)

counter = [0]
page_errors = []


def call(method, params=None):
    """Sends one command and returns its result, collecting page errors on the way."""
    counter[0] += 1
    ws.send(json.dumps({"id": counter[0], "method": method, "params": params or {}}))
    while True:
        message = json.loads(ws.recv())
        if message.get("method") == "Runtime.exceptionThrown":
            details = (message.get("params") or {}).get("exceptionDetails") or {}
            text = (details.get("exception") or {}).get("description") or details.get("text")
            page_errors.append(str(text))
        if message.get("id") == counter[0]:
            return message.get("result", {})


def evaluate(expression):
    result = call("Runtime.evaluate", {"expression": expression, "returnByValue": True})
    return result.get("result", {}).get("value")


def wait_for(expression, timeout=10):
    end = time.time() + timeout
    while time.time() < end:
        try:
            if evaluate(expression):
                return True
        except Exception:
            pass
        time.sleep(0.2)
    return False


results = []


def check(name, ok, detail=""):
    results.append((name, bool(ok)))
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else "  -> " + str(detail)))


def finish():
    """Prints the tally and exits, so a dead window does not sit through every timeout."""
    passed = sum(1 for _, ok in results if ok)
    print("\nSMOKE: %d / %d passed in %.1fs" % (passed, len(results), time.time() - started))
    proc.terminate()
    sys.exit(0 if passed == len(results) else 1)


try:
    call("Runtime.enable")

    # --- the window came up and the host handed over a document
    check("the page loaded", wait_for("!!window.__palacedb && !!__palacedb.state", 20))
    # Without a document every check below is meaningless, and each one would sit out its
    # own timeout - so a dead window stops here.
    if not wait_for("!!__palacedb.state.document", 15):
        check("a document arrived", False, evaluate("document.title"))
        finish()
    check("a document arrived", True, evaluate("document.title"))
    check("the host sent the app info", evaluate("!!__palacedb.state.appInfo") is True)

    # --- rows are on screen and the geometry is not broken
    check("rows rendered", wait_for("__palacedb.grid.cache.size > 0", 10),
          evaluate("__palacedb.grid.cache.size"))
    check("the grid has columns", evaluate("__palacedb.grid.columns.length") > 0,
          evaluate("__palacedb.grid.columns.length"))
    check("a row is where its row number is", evaluate("""(() => {
        const cell = document.querySelector('#gridRows .cell[data-row="0"]');
        const gutter = document.querySelector('#gridGutter .gutter-cell[data-row="0"]');
        if (!cell || !gutter) return false;
        return Math.abs(cell.getBoundingClientRect().top - gutter.getBoundingClientRect().top) < 2;
      })()""") is True)

    # --- editing, undo, redo
    text_col = evaluate("__palacedb.grid.columns.findIndex(c => c.type === 'Text')")
    check("the sample has a text column", text_col is not None and text_col >= 0, text_col)

    evaluate("__palacedb.grid.moveCursor(0,%d)" % text_col)
    evaluate("__palacedb.grid.onEditRequest(0,%d,'')" % text_col)
    check("the editor opens", wait_for("!!document.querySelector('.editor-input')", 8))
    evaluate("""(() => {
      const input = document.querySelector('.editor-input');
      input.value = 'SMOKE_EDIT';
      input.dispatchEvent(new KeyboardEvent('keydown', {key: 'Enter', bubbles: true}));
    })()""")
    check("the edit lands in the cell",
          wait_for("__palacedb.grid.cellValue(0,%d) && __palacedb.grid.cellValue(0,%d).t === 'SMOKE_EDIT'"
                   % (text_col, text_col), 8),
          evaluate("(__palacedb.grid.cellValue(0,%d) || {}).t" % text_col))
    check("the document is marked unsaved", evaluate("__palacedb.state.document.dirty") is True)

    evaluate("__palacedb.send('undo')")
    check("undo takes the edit back",
          wait_for("__palacedb.grid.cellValue(0,%d) && __palacedb.grid.cellValue(0,%d).t !== 'SMOKE_EDIT'"
                   % (text_col, text_col), 8),
          evaluate("(__palacedb.grid.cellValue(0,%d) || {}).t" % text_col))
    evaluate("__palacedb.send('redo')")
    check("redo puts it back",
          wait_for("__palacedb.grid.cellValue(0,%d) && __palacedb.grid.cellValue(0,%d).t === 'SMOKE_EDIT'"
                   % (text_col, text_col), 8))

    # --- saving reaches the file, not just the screen
    evaluate("document.body.dispatchEvent(new KeyboardEvent('keydown', {key:'s', ctrlKey:true, bubbles:true}))")
    check("the document is clean after saving", wait_for("__palacedb.state.document.dirty === false", 10))
    saved = ""
    if os.path.exists(CDB):
        with open(CDB, encoding="utf-8") as handle:
            saved = handle.read()
    check("the saved file holds the edit", "SMOKE_EDIT" in saved, saved[:120])

    # Any exception raised since the last command is still queued on the socket, so ask the
    # page something harmless first: that drains the queue into `page_errors`.
    evaluate("0")
    check("no page-level JavaScript errors", not page_errors, page_errors[:2])
    finish()
except SystemExit:
    raise
except Exception as error:  # pragma: no cover - a broken window, not a broken check
    check("the smoke run itself finished", False, "%s: %s" % (type(error).__name__, error))
    finish()
finally:
    proc.terminate()
