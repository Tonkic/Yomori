#!/usr/bin/env python3
"""Opt-in, Windows x64 only: validate the pinned public RDP runtime, no native build."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.request

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
LOCK = HERE / "rdp-prebuilt.lock.json"
NATIVE = REPO / "winui3/src/Yomori.RdpNative/build/Release"
PATCHES = REPO / "winui3/native-deps/patches"
RELEASE_MARKER = "rdp-runtime-0.1.0-rc.2-win-x64.zip"


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def jread(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def fetch(url, file, wanted, limit, expected_size=None):
    require(url.startswith("https://"), "release transport must use HTTPS")
    req = urllib.request.Request(url, headers={"User-Agent": "Yomori-RDP-prebuilt-probe/1"})
    with urllib.request.urlopen(req, timeout=45) as stream:
        require(stream.geturl().startswith("https://"), "download redirected away from HTTPS")
        data = stream.read(limit + 1)
    require(len(data) <= limit and (expected_size is None or len(data) == expected_size),
            f"{file.name}: unexpected download size")
    require(sha(data) == wanted, f"{file.name}: pinned SHA-256 mismatch")
    file.write_bytes(data)


def python(script, *args):
    subprocess.run([sys.executable, "-B", str(script), *(str(a) for a in args)], check=True)


def check_recipe(lock):
    for relative, wanted in lock["consumer_recipe_lf_sha256"].items():
        path = REPO / relative
        require(path.is_file() and not path.is_symlink(), f"native input missing or linked: {relative}")
        data = path.read_bytes().replace(b"\r\n", b"\n")
        require(sha(data) == wanted,
                f"native source/recipe changed: {relative}; update the explicit release lock")


def inspect_origin(unpacked, lock):
    receipt = jread(unpacked / "build-origin.json")
    expected = {
        "ci_repository": lock["producer_repository"],
        "ci_run_id": lock["build_run"],
        "packager": lock["packager_commit"],
        "yomori": f"https://github.com/AITNR/Yomori/tree/{lock['native_producer_commit']}",
    }
    require(all(receipt.get(key) == value for key, value in expected.items()),
            "release origin differs from the pinned producer")
    require(jread(unpacked / "native-deps.lock.json") == jread(REPO / "winui3/native-deps/native-deps.lock.json"),
            "native dependency versions differ from the consumer's lock")
    return receipt


def producer_line_endings(receipt, target):
    # A Windows checkout and a git archive can differ only in EOL. Recreate the exact
    # producer patch bytes in scratch; never weaken the producer SHA comparison or modify source.
    hashes = {item["path"]: item["sha256"] for item in receipt["recipe_hashes"]}
    paths = sorted(PATCHES.glob("*.patch"))
    expected = {path for path in hashes if path.startswith("winui3/native-deps/patches/")}
    require({path.relative_to(REPO).as_posix() for path in paths} == expected,
            "consumer patch inventory differs from producer")
    target.mkdir()
    for path in paths:
        pin = hashes[path.relative_to(REPO).as_posix()]
        raw = path.read_bytes()
        lf = raw.replace(b"\r\n", b"\n")
        exact = next((data for data in (raw, lf, lf.replace(b"\n", b"\r\n")) if sha(data) == pin), None)
        require(exact is not None, f"patch differs from producer: {path.name}")
        (target / path.name).write_bytes(exact)


def stage(args, lock):
    require(not NATIVE.exists() and not NATIVE.is_symlink() and not NATIVE.is_junction(),
            "RDP output directory already exists; use a clean clone")
    args.work.mkdir(parents=True, exist_ok=False)
    trusted = args.work / "trusted"
    trusted.mkdir()
    archive = args.work / RELEASE_MARKER
    if args.archive:
        original = args.archive
        require(original.is_file() and not original.is_symlink(), "local archive unavailable")
        require(original.stat().st_size == lock["binary_bytes"], "local archive has unexpected size")
        data = original.read_bytes()
        require(sha(data) == lock["binary_sha256"],
                "local archive differs from pinned published size/SHA-256")
        archive.write_bytes(data)
    else:
        fetch(lock["binary_url"], archive, lock["binary_sha256"], lock["binary_bytes"], lock["binary_bytes"])
    for name, spec in lock["tools"].items():
        fetch(spec["url"], trusted / name, spec["sha256"], 64 * 1024)
        if name == "abi-lock.json":
            # CI packed the exact Windows checkout bytes. Raw Git serves LF.
            abi = (trusted / name).read_bytes().replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
            require(sha(abi) == spec["producer_sha256"], "unexpected producer ABI lock bytes")
            (trusted / name).write_bytes(abi)
    unpacked = args.work / "verified-sdk"
    python(trusted / "runtime.py", "stage", "--bundle", archive, "--sha256", lock["binary_sha256"],
           "--layout", "sdk", "--out", unpacked)
    receipt = inspect_origin(unpacked, lock)
    producer_line_endings(receipt, args.work / "verified-patches")
    runtime_dir = unpacked / "runtime"
    python(HERE / "verify_native_runtime.py", "--dir", runtime_dir,
           "--require-ffmpeg", "--expect-hwaccel", "--expect-ycn-h264-api",
           "--forbid-system-gpu", "--allow-vc-runtime-external", "--clean-load",
           "--capabilities", runtime_dir / "ycn_rdp.capabilities.json",
           "--lock", REPO / "winui3/native-deps/native-deps.lock.json",
           "--patches-dir", args.work / "verified-patches")
    python(HERE / "verify_native_symbols.py", runtime_dir / "ycn_rdp.dll", runtime_dir / "ycn_rdp.pdb")
    NATIVE.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=".verified-runtime-", dir=NATIVE.parent) as temp:
        pending = Path(temp) / "native"
        shutil.copytree(runtime_dir, pending)
        python(trusted / "runtime.py", "verify-stage", "--bundle", archive, "--sha256", lock["binary_sha256"],
               "--layout", "yomori", "--out", pending)
        pending.rename(NATIVE)
    print(f"Yomori x64 uses the pinned public runtime {lock['version']} ({lock['binary_sha256']})",
          flush=True)


def verify_app(args, lock):
    trusted = args.work / "trusted"
    for name, spec in lock["tools"].items():
        path = trusted / name
        pinned_sha = spec.get("producer_sha256", spec["sha256"])
        require(path.is_file() and sha(path.read_bytes()) == pinned_sha,
                f"trusted validator changed: {name}")
    require(args.app.is_dir() and not args.app.is_symlink(), "missing application output")
    python(trusted / "runtime.py", "verify-stage",
           "--bundle", args.work / RELEASE_MARKER, "--sha256", lock["binary_sha256"],
           "--layout", "app", "--out", args.app)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    subs = p.add_subparsers(dest="operation", required=True)
    a = subs.add_parser("stage")
    a.add_argument("--work", type=Path, required=True)
    a.add_argument("--archive", type=Path, help="optional offline copy; exact same size and SHA required")
    v = subs.add_parser("verify-app")
    v.add_argument("--work", type=Path, required=True)
    v.add_argument("--app", type=Path, required=True)
    args = p.parse_args()
    lock = jread(LOCK)
    require(os.name == "nt" and sys.maxsize > 2**32 and os.environ.get("PROCESSOR_ARCHITECTURE", "").lower() == "amd64",
            "this audited lock only supports Windows x64")
    require(lock["schema"] == 1 and lock["arch"] == "win-x64"
            and re.fullmatch(r"[0-9a-f]{64}", lock["binary_sha256"])
            and set(lock["tools"]) == {"runtime.py", "abi-lock.json"},
            "invalid prebuilt runtime lock")
    check_recipe(lock)
    if args.operation == "stage":
        stage(args, lock)
    else:
        verify_app(args, lock)


if __name__ == "__main__":
    main()
