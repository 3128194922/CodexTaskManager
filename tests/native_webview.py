"""Launch the actual WPF WebView2 host on a private Windows desktop for smoke testing."""
import argparse
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import time
import uuid

import pywintypes
import win32con
import win32event
import win32gui
import win32process
import win32service


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--cli", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    options = parser.parse_args()
    repo = Path(__file__).resolve().parent.parent
    exe, cli = options.exe.resolve(), options.cli.resolve()
    output = options.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    state = output / ("state-" + uuid.uuid4().hex[:8])
    state.mkdir()
    settings = state / "startup.json"
    settings.write_text('{"reconcileOnStartup":false}', encoding="utf-8")
    subprocess.run([cli, "settings", "save", "--file", settings, "--state-dir", state],
                   check=True, capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)
    desktop_name = "CTM_Smoke_" + uuid.uuid4().hex
    desktop = win32service.CreateDesktop(desktop_name, 0, 0x1ff, None)
    startup = win32process.STARTUPINFO()
    startup.lpDesktop = "WinSta0\\" + desktop_name
    env = os.environ.copy()
    env["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] = (
        "--remote-debugging-port=0 --remote-debugging-address=127.0.0.1 "
        "--disable-background-networking --no-first-run --disable-gpu"
    )
    command = subprocess.list2cmdline([str(exe), "--ui", "--state-dir", str(state)])
    process, thread, pid, _ = win32process.CreateProcess(
        str(exe), command, None, None, False, 0, env, str(exe.parent), startup
    )
    thread.Close()
    try:
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            ports = sorted((state / "webview").rglob("DevToolsActivePort"))
            if ports:
                port = ports[0].read_text(encoding="utf-8").splitlines()[0]
                break
            if win32event.WaitForSingleObject(process, 0) == win32event.WAIT_OBJECT_0:
                raise RuntimeError("The WPF process exited during startup.")
            time.sleep(0.2)
        else:
            raise TimeoutError("WebView2 did not expose its ephemeral loopback debug endpoint.")
        smoke = subprocess.run(["node", repo / "web/tests/native-smoke.mjs", port, output, state],
                               capture_output=True, encoding="utf-8", errors="replace",
                               creationflags=subprocess.CREATE_NO_WINDOW, timeout=75)
        print(smoke.stdout, end="")
        print(smoke.stderr, end="", file=sys.stderr)
        smoke.check_returncode()
        with sqlite3.connect((state / "state.db").as_uri() + "?mode=ro", uri=True) as db:
            assert db.execute("select count(*) from jobs").fetchone()[0] == 1
            assert db.execute("select count(*) from runs").fetchone()[0] == 0
        print(f"PASS WPF WebView2 process {pid}: actual bridge, SQLite write and no model invocation")
    finally:
        try:
            try:
                windows = desktop.EnumDesktopWindows()
            except pywintypes.error:
                windows = []
            for hwnd in windows:
                if win32process.GetWindowThreadProcessId(hwnd)[1] == pid:
                    win32gui.PostMessage(hwnd, win32con.WM_CLOSE, 0, 0)
        finally:
            if win32event.WaitForSingleObject(process, 6000) == win32event.WAIT_TIMEOUT:
                win32process.TerminateProcess(process, 2)
            process.Close()
            desktop.CloseDesktop()
        subprocess.run([cli, "scheduler", "uninstall", "--state-dir", state], check=True,
                       capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)


if __name__ == "__main__":
    main()
