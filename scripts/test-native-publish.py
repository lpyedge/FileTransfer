import argparse
import json
import os
import subprocess
import time
from contextlib import contextmanager
from pathlib import Path
from tempfile import TemporaryDirectory


@contextmanager
def service(executable, config, output_path):
    with output_path.open("wb") as output:
        process = subprocess.Popen(
            [str(executable), "--config", str(config)],
            stdout=output,
            stderr=subprocess.STDOUT,
        )
        try:
            yield process
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=10)
                    raise


def wait_for(process, output, condition, description):
    deadline = time.monotonic() + 15
    while process.poll() is None and time.monotonic() < deadline:
        if condition():
            return
        time.sleep(0.05)
    raise RuntimeError(f"{description}\n{output.read_text(errors='replace')}")


def quote_path(path):
    return "'" + str(path).replace("'", "''") + "'"


def journal_contains(path, name):
    return path.is_file() and name in path.read_text(encoding="utf-8-sig")


def check_service(executable, root):
    source = root / "source"
    target = root / "target"
    state = root / "state"
    logs = root / "logs"
    source.mkdir()
    target.mkdir()
    config = root / "appsettings.yaml"
    config_text = f"""version: 2
paths:
  stateDir: {quote_path(state)}
  logDir: {quote_path(logs)}
rules:
  - id: native-smoke
    sourceRoots: [{quote_path(source)}]
    targetRoots: [{quote_path(target)}]
    watcher: off
    skipInitialScan: true
    reconciliationIntervalMs: 1000
    readySignal:
      mode: RenameOnly
    pathRules:
      - matchPattern: '^(?<path>.+)$'
        targetTemplate: '{{guid:N}}/{{path}}'
logging:
  language: en
  file:
    path: native.log
    fileSizeLimitBytes: 256
    maxRollingFiles: 3
    minLevel: Information
"""
    config.write_text(config_text, encoding="utf-8")
    historical = source / "historical.txt"
    historical.write_text("skip", encoding="utf-8")
    past = time.time() - 60
    os.utime(historical, (past, past))
    skip_journal = state / "native-smoke" / "initial-scan-skipped-files.journal"
    path_journal = state / "native-smoke" / "resolved-target-paths.journal"
    output = root / "first-run.log"

    with service(executable, config, output) as process:
        wait_for(process, output, lambda: journal_contains(skip_journal, historical.name), "Startup skip journal")
        (source / "new.txt").write_text("native copy", encoding="utf-8")
        wait_for(
            process,
            output,
            lambda: any(target.rglob("new.txt")) and journal_contains(path_journal, "new.txt"),
            "Copy and dynamic path journal",
        )
        destination = next(target.rglob("new.txt"))
        assert destination.read_text(encoding="utf-8") == "native copy"
        assert not list(target.rglob(historical.name))
        wait_for(process, output, lambda: len(list(logs.glob("native*.log"))) >= 2, "File log rotation")

    assert len(list(logs.glob("native*.log"))) <= 3
    records = [json.loads(line) for line in path_journal.read_text(encoding="utf-8-sig").splitlines()]
    recorded_paths = [Path(record["path"]) for record in records if record.get("path")]
    assert any(path.is_file() and path.samefile(destination) for path in recorded_paths), (
        f"Journal does not identify the copied destination {destination!s}. Recorded paths: {recorded_paths!r}"
    )
    destination.unlink()

    config.write_text(config_text.replace("skipInitialScan: true", "skipInitialScan: false"), encoding="utf-8")
    output = root / "restart.log"
    with service(executable, config, output) as process:
        wait_for(process, output, destination.exists, "Restore original destination after restart")
        assert list(target.rglob("new.txt")) == [destination]
        assert not list(target.rglob(historical.name))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("publish_dir", type=Path)
    directory = parser.parse_args().publish_dir.resolve()
    executable = directory / ("FileTransfer.exe" if os.name == "nt" else "FileTransfer")
    subprocess.run([str(executable), "--version"], check=True, timeout=15)
    repo = Path(__file__).resolve().parent.parent
    configs = [
        directory / "appsettings.yaml",
        directory / "appsettings.full.yaml",
        *sorted((repo / "examples").glob("*.yaml")),
    ]
    for config in configs:
        subprocess.run([str(executable), "--validate", "--config", str(config)], check=True, timeout=15)
    for language, expected in (("ja", "設定は有効"), ("zh-Hant", "設定有效")):
        validation = subprocess.run(
            [str(executable), "--validate", "--config", str(configs[1])],
            env={**os.environ, "Logging__Language": language},
            check=True,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=15,
        )
        assert expected in validation.stdout, validation.stdout

    with TemporaryDirectory(prefix="filetransfer-native-") as scratch:
        check_service(executable, Path(scratch))
    print("Native publish smoke test passed.")


if __name__ == "__main__":
    main()
