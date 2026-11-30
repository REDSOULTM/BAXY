"""INST1/INST1B: instalar_reconocedor.ps1 must not hang when the `bzip2` on PATH does not advance.

System32\\tar.exe of an older Windows (bsdtar 3.5.2) has no bzip2 inside: it runs `bzip2 -d` from PATH, and with the one
of Git for Windows that pipe stalled for good on the 490 MB recognizer (4 of 6 installs on the 1650 laptop). A recent
Windows (bsdtar 3.8.9 with bz2lib) never launches it. So the tests do not depend on the tar.exe of the machine: in the copy
of the script the line that names System32\\tar.exe is replaced by a fake `tar.exe` that behaves like the old one (it runs
`bzip2 -d` from PATH and waits for it), and a stub `bzip2.exe` that never answers goes first on PATH. The script is run
end to end on a copy whose URL is a local file and whose pinned SHA-256 is the one of a small archive.
The script under test is `scripts/voice/instalar_reconocedor.ps1`, or the file named by INST1_SCRIPT (to run the same
tests against the old script: the ones about the hang, the stall and the child tree must fail there). Windows only
(PowerShell 5.1 and the .NET Framework compiler for the stubs).
"""

from __future__ import annotations

import hashlib
import io
import os
import re
import shutil
import subprocess
import sys
import tarfile
import time
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
VOICE_DIR = ROOT / "scripts" / "voice"
BUNDLE = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8"
FILES = ("encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt")
SYSTEM_PATH = r"C:\Windows\system32;C:\Windows"
CSC = Path(r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe")
STUB_SOURCE = """
using System; using System.IO; using System.Threading;
class P { static void Main() {
  var f = Environment.GetEnvironmentVariable("INST1_STUB_PIDS");
  if (f != null) File.AppendAllText(f, System.Diagnostics.Process.GetCurrentProcess().Id + "\\n");
  Thread.Sleep(Timeout.Infinite); } }
"""
FAKE_TAR_SOURCE = """
using System; using System.Diagnostics;
class P { static int Main(string[] a) {
  // Like bsdtar without bz2lib: the .bz2 is read by a `bzip2 -d` filter taken from PATH, and this waits for it.
  var info = new ProcessStartInfo("bzip2", "-d") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
  using (var p = Process.Start(info)) { p.WaitForExit(); return p.ExitCode; } } }
"""
TAR_LINE = r"Join-Path $env:SystemRoot 'System32\tar.exe'"

pytestmark = pytest.mark.skipif(
    sys.platform != "win32" or not CSC.is_file(), reason="needs Windows PowerShell and the .NET Framework compiler"
)


def _archive(path: Path, extra: tuple[tarfile.TarInfo, bytes] | None = None) -> str:
    with tarfile.open(path, "w:bz2") as tar:
        for name in FILES:
            data = os.urandom(200_000) if name.endswith(".onnx") else b"<blk>\n"
            info = tarfile.TarInfo(f"{BUNDLE}/{name}")
            info.size = len(data)
            tar.addfile(info, io.BytesIO(data))
        if extra is not None:
            tar.addfile(extra[0], io.BytesIO(extra[1]))
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _script_under_test() -> Path:
    return Path(os.environ.get("INST1_SCRIPT") or VOICE_DIR / "instalar_reconocedor.ps1")


def _script_copy(tmp: Path, archive: Path, sha: str, fake_tar: Path | None = None) -> Path:
    scripts = tmp / "scripts"
    scripts.mkdir()
    text = _script_under_test().read_text(encoding="utf-8")
    if fake_tar is not None:
        # The test pins its own tar.exe: if the script stops naming System32\tar.exe on this line, fail loudly instead
        # of silently testing the tar.exe of whatever Windows this is.
        assert text.count(TAR_LINE) == 1, "the script no longer names System32\\tar.exe where the test pins its own"
        text = text.replace(TAR_LINE, f"'{fake_tar}'")
    text = re.sub(r"\$sha256 = '[0-9a-f]{64}'", f"$sha256 = '{sha}'", text)
    text = re.sub(r"\$url = '[^']+'", f"$url = '{archive.as_uri()}'", text)
    copy = scripts / "instalar_reconocedor.ps1"
    copy.write_text(text, encoding="utf-8")
    helper = VOICE_DIR / "extraer_tar_bz2.py"
    if helper.is_file():
        shutil.copy(helper, scripts / helper.name)
    return copy


def _compile(folder: Path, name: str, source: str) -> Path:
    cs = folder / f"{name}.cs"
    cs.write_text(source, encoding="utf-8")
    exe = folder / f"{name}.exe"
    subprocess.run([str(CSC), "/nologo", f"/out:{exe}", str(cs)], check=True, capture_output=True)
    return exe


@pytest.fixture(scope="module")
def stub_dir(tmp_path_factory: pytest.TempPathFactory) -> Path:
    folder = tmp_path_factory.mktemp("stub")
    _compile(folder, "bzip2", STUB_SOURCE)
    return folder


@pytest.fixture(scope="module")
def fake_tar(tmp_path_factory: pytest.TempPathFactory) -> Path:
    return _compile(tmp_path_factory.mktemp("faketar"), "tar", FAKE_TAR_SOURCE)


def _console_encoding() -> str:
    """The code page powershell.exe writes its output in when the child's stdout is a pipe.

    PowerShell encodes with the output code page of the console it runs in. A child of a process that has a console
    inherits it (`GetConsoleOutputCP`: 65001 under a terminal that set UTF-8, 850 or 437 under a plain one); a child of a
    process with none, as in a suite launched through Win32_Process.Create or a scheduled task, gets a new console in the
    OEM page (`GetOEMCP`: 850 on a Spanish Windows). The messages of PowerShell itself ("Carácter: 9" in an error record)
    are localized, and so is the output of `tasklist`, so decoding them as UTF-8 kills the reader thread of `communicate` on such a machine and leaves
    `stdout` as None. The script's own messages are ASCII.
    """
    import ctypes

    page = ctypes.windll.kernel32.GetConsoleOutputCP() or ctypes.windll.kernel32.GetOEMCP()
    return f"cp{page}"


class Run:
    def __init__(self, tmp: Path, stub_dir: Path, archive: Path, sha: str, fake_tar: Path | None = None) -> None:
        self.tmp = tmp
        self.dest = tmp / "stt"
        self.script = _script_copy(tmp, archive, sha, fake_tar)
        self.pids_file = tmp / "stub_pids.txt"
        self.env = {
            **os.environ,
            "PATH": f"{stub_dir};{SYSTEM_PATH}",
            "BAXY_PYTHON": sys.executable,
            "INST1_STUB_PIDS": str(self.pids_file),
        }

    def go(self, *extra: str, cap: int = 90) -> tuple[int | None, str, float]:
        command = ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(self.script),
                   "-Destination", str(self.dest), *extra]
        start = time.time()
        proc = subprocess.Popen(command, env=self.env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                encoding=_console_encoding())
        try:
            out, _ = proc.communicate(timeout=cap)
            return proc.returncode, out, time.time() - start
        except subprocess.TimeoutExpired:
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(proc.pid)], capture_output=True)
            proc.communicate()
            return None, f"HUNG: still running after {cap}s", time.time() - start
        finally:
            self.kill_stubs()

    def kill_stubs(self) -> None:
        if self.pids_file.is_file():
            for pid in self.pids_file.read_text().split():
                subprocess.run(["taskkill", "/T", "/F", "/PID", pid], capture_output=True)

    def stub_pids_alive(self) -> list[str]:
        alive = []
        if self.pids_file.is_file():
            for pid in self.pids_file.read_text().split():
                listing = subprocess.run(
                    ["tasklist", "/FI", f"PID eq {pid}", "/FI", "IMAGENAME eq bzip2.exe"], capture_output=True,
                    encoding=_console_encoding(),
                ).stdout
                if f" {pid} " in listing:
                    alive.append(pid)
        return alive


def test_install_does_not_hang_on_a_bzip2_on_path_that_never_answers(
    tmp_path: Path, stub_dir: Path, fake_tar: Path
) -> None:
    archive = tmp_path / "bundle.tar.bz2"
    run = Run(tmp_path, stub_dir, archive, _archive(archive), fake_tar)
    code, out, _ = run.go()
    assert code == 0, out
    assert "stt_installed:" in out
    assert "stt_extractor: python" in out, out
    target = run.dest / BUNDLE
    for name in FILES:
        assert (target / name).is_file()
    assert "NVIDIA" in (target / "NOTICE.txt").read_text(encoding="utf-8")
    assert (target / "bundle.sha256").read_text().strip() == hashlib.sha256(archive.read_bytes()).hexdigest()
    assert not list(run.dest.glob(".instalar-reconocedor-*")), "the work folder must be removed"
    assert not run.pids_file.exists(), "the bzip2 of PATH must not be launched at all"
    code, out, _ = run.go()
    assert code == 0 and "stt_ready:" in out, out


def test_python_is_found_on_path_when_python_and_the_py_launcher_are_both_there(
    tmp_path: Path, stub_dir: Path, fake_tar: Path
) -> None:
    archive = tmp_path / "bundle.tar.bz2"
    run = Run(tmp_path, stub_dir, archive, _archive(archive), fake_tar)
    launcher = tmp_path / "launcher"
    launcher.mkdir()
    _compile(launcher, "py", "class P { static void Main() { } }")
    python_dir = str(Path(sys.executable).parent)
    run.env = {k: v for k, v in run.env.items() if k != "BAXY_PYTHON"}
    run.env["PATH"] = f"{stub_dir};{python_dir};{launcher};{SYSTEM_PATH}"
    code, out, _ = run.go(cap=60)
    assert code == 0 and "stt_installed:" in out, out
    assert "stt_extractor: python" in out, out
    assert not run.pids_file.exists(), "it fell back to tar.exe and the bzip2 of PATH"


def test_a_stalled_extractor_is_stopped_with_a_clear_message_and_installs_nothing(
    tmp_path: Path, stub_dir: Path, fake_tar: Path
) -> None:
    archive = tmp_path / "bundle.tar.bz2"
    run = Run(tmp_path, stub_dir, archive, _archive(archive), fake_tar)
    code, out, seconds = run.go("-Extractor", "Tar", "-StallSeconds", "6")
    assert code not in (0, None), out
    assert "stt_extract_stalled" in out and "Nothing was installed" in out, out
    assert "stt_extractor_not_stopped" not in out, out
    assert seconds < 60
    assert not (run.dest / BUNDLE).exists()
    assert not list(run.dest.glob(".instalar-reconocedor-*"))
    assert run.pids_file.is_file(), "the fake bzip2 never ran: the test did not exercise the stall"
    assert run.stub_pids_alive() == [], "the stalled bzip2 must be stopped by the script"


def test_wrong_hash_extracts_nothing(tmp_path: Path, stub_dir: Path) -> None:
    archive = tmp_path / "bundle.tar.bz2"
    _archive(archive)
    run = Run(tmp_path, stub_dir, archive, "0" * 64)
    code, out, _ = run.go()
    assert code not in (0, None) and "stt_hash_mismatch" in out, out
    assert not (run.dest / BUNDLE).exists()
    assert not list(run.dest.glob(".instalar-reconocedor-*"))


@pytest.mark.parametrize("name", ["../evil1.txt", "../../evil2.txt", "../../../evil3.txt", "..\\..\\evil4.txt"])
def test_a_member_outside_the_folder_stops_the_install(tmp_path: Path, stub_dir: Path, name: str) -> None:
    # Security, not wording: whatever extractor the script picks, nothing may be written outside the staging folder
    # (it is `dest\.instalar-reconocedor-<PID>\extraido`: two and three levels up are `dest` and the test folder, which
    # outlive the cleanup of the work folder) and nothing is installed.
    archive = tmp_path / "bundle.tar.bz2"
    evil = tarfile.TarInfo(name)
    evil.size = 4
    run = Run(tmp_path, stub_dir, archive, _archive(archive, (evil, b"evil")))
    code, out, _ = run.go()
    assert code not in (0, None), out
    assert "stt_installed" not in out and "stt_ready" not in out, out
    assert not (run.dest / BUNDLE).exists()
    assert not list(run.dest.glob(".instalar-reconocedor-*"))
    assert not list(tmp_path.rglob("evil*.txt")), "a member escaped the staging folder"


def _helper(tmp: Path, member: tarfile.TarInfo, payload: bytes = b"") -> subprocess.CompletedProcess[str]:
    archive = tmp / "a.tar.bz2"
    with tarfile.open(archive, "w:bz2") as tar:
        tar.addfile(member, io.BytesIO(payload))
    dest = tmp / "out"
    dest.mkdir()
    return subprocess.run(
        [sys.executable, "-I", str(VOICE_DIR / "extraer_tar_bz2.py"), str(archive), str(dest)],
        capture_output=True, text=True,
    )


@pytest.mark.parametrize(
    "name",
    ["../x.txt", "/abs.txt", "a/../../x.txt", "C:/x.txt", "a/b:stream", "a/CON", "nul.txt", "a/com1.bin", "x. ", "d/x."],
)
def test_the_extractor_refuses_unsafe_names(tmp_path: Path, name: str) -> None:
    info = tarfile.TarInfo(name)
    info.size = 1
    result = _helper(tmp_path, info, b"x")
    assert result.returncode == 3 and "stt_unsafe_member" in result.stderr, result.stderr
    assert not list((tmp_path / "out").rglob("*"))
    assert sorted(p.name for p in tmp_path.rglob("*")) == ["a.tar.bz2", "out"], "something was written outside the folder"


def test_the_extractor_refuses_links(tmp_path: Path) -> None:
    info = tarfile.TarInfo("ln")
    info.type = tarfile.SYMTYPE
    info.linkname = "../../target"
    result = _helper(tmp_path, info)
    assert result.returncode == 3 and "stt_unsafe_member" in result.stderr, result.stderr


def test_the_extractor_extracts_plain_files(tmp_path: Path) -> None:
    info = tarfile.TarInfo("d/f.txt")
    info.size = 3
    result = _helper(tmp_path, info, b"abc")
    assert result.returncode == 0, result.stderr
    assert (tmp_path / "out" / "d" / "f.txt").read_bytes() == b"abc"


# INST1B C2: the `finally` of Invoke-Extractor stops the extractor through Stop-ProcessTree. It is pulled out of the
# script by its syntax tree and run alone under ErrorActionPreference=Stop, as the script runs it.
STOP_HARNESS = r"""
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ast = [Management.Automation.Language.Parser]::ParseFile($env:INST1_PS1, [ref]$null, [ref]$null)
$fn = $ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Stop-ProcessTree' }, $true)
if (-not $fn) { 'NOFUNCTION'; exit 4 }
. ([scriptblock]::Create($fn.Extent.Text))
try { $r = Stop-ProcessTree ([int]$env:INST1_PID); "result=$r" } catch { "THREW: $($_.Exception.Message)"; exit 5 }
"""


def _stop_process_tree(tmp: Path, pid: int) -> subprocess.CompletedProcess[str]:
    harness = tmp / "stop.ps1"
    harness.write_text(STOP_HARNESS, encoding="utf-8")
    env = {**os.environ, "INST1_PS1": str(_script_under_test()), "INST1_PID": str(pid)}
    return subprocess.run(
        ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(harness)],
        env=env, capture_output=True, encoding=_console_encoding(), timeout=60,
    )


def _alive(pid: int) -> bool:
    listing = subprocess.run(["tasklist", "/FI", f"PID eq {pid}"], capture_output=True, encoding=_console_encoding()).stdout
    return f" {pid} " in listing


def test_stopping_an_extractor_that_is_already_gone_does_not_throw(tmp_path: Path) -> None:
    # Under ErrorActionPreference=Stop, Windows PowerShell 5.1 raises when taskkill writes "process not found" to
    # stderr; from the `finally` that replaced stt_extract_stalled / stt_extract_failed.
    gone = subprocess.Popen([sys.executable, "-c", "pass"])
    gone.wait()
    result = _stop_process_tree(tmp_path, gone.pid)
    assert result.returncode == 0 and "result=True" in result.stdout, result.stdout + result.stderr


def test_taskkill_on_a_missing_pid_does_throw_under_the_scripts_preference(tmp_path: Path) -> None:
    # The premise of the test above, measured on this Windows: the old inline `taskkill ... 2>&1 | Out-Null` raises.
    gone = subprocess.Popen([sys.executable, "-c", "pass"])
    gone.wait()
    snippet = (
        "$ErrorActionPreference = 'Stop'; try { & \"$env:SystemRoot\\System32\\taskkill.exe\" /T /F /PID "
        f"{gone.pid} 2>&1 | Out-Null; 'NOTHROW' }} catch {{ 'THREW' }}"
    )
    out = subprocess.run(
        ["powershell.exe", "-NoProfile", "-Command", snippet], capture_output=True, encoding=_console_encoding(), timeout=60
    ).stdout
    assert "THREW" in out, out


def test_stopping_an_extractor_kills_it_and_its_children_by_pid(tmp_path: Path) -> None:
    code = (
        "import subprocess, sys, time\n"
        "child = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(300)'])\n"
        "print(child.pid, flush=True)\n"
        "time.sleep(300)\n"
    )
    parent = subprocess.Popen([sys.executable, "-c", code], stdout=subprocess.PIPE, text=True)
    child_pid = 0
    try:
        child_pid = int((parent.stdout.readline() or "0").strip())
        assert child_pid and _alive(child_pid) and _alive(parent.pid)
        result = _stop_process_tree(tmp_path, parent.pid)
        assert result.returncode == 0 and "result=True" in result.stdout, result.stdout + result.stderr
        assert not _alive(parent.pid) and not _alive(child_pid), "the tree was not stopped"
    finally:
        for pid in (parent.pid, child_pid):
            if pid:
                subprocess.run(["taskkill", "/T", "/F", "/PID", str(pid)], capture_output=True)
        parent.stdout.close()
        parent.wait()
