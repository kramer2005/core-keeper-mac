"""Burst AOT compilation for the macOS arm64 player (what the Unity editor does during a player build).

Compiles the [BurstCompile] jobs/functions of the game's own assemblies into lib_burst_generated.bundle using
the Burst package version the game shipped with (read from the game, downloaded and checksum-verified), running
the package's bcl.exe under the Unity editor's Mono. Without this library every Burst job runs as slow managed
code. Adapted from Schedule-I-macport (MIT) tools/py/burst_aot.py.

usage: python3 -I burst_aot.py <player Data folder> <work dir> [<original Managed folder for the cache key>]
Prints the path of the (cached) bundle.
"""
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request

TARGET = "ARMV8A_AARCH64_HALFFP"  # the editor's choice for Apple Silicon players
SCRIPTING_ASSEMBLY_USER = 16
REGISTRY = "https://download.packages.unity.com/com.unity.burst/-/com.unity.burst-%s.tgz"
# sha1 of the registry tarball, from https://packages.unity.com/com.unity.burst (dist.shasum)
KNOWN_SHA1 = {"1.8.25": "1df634d836b8106f13dc82401a91b336d615a874"}


def log(msg):
    print("burst: " + msg, flush=True)


def burst_version(data_dir):
    """The Burst package version recorded in the player's resources.assets."""
    found = set()
    for name in ("resources.assets", "globalgamemanagers", "globalgamemanagers.assets"):
        p = os.path.join(data_dir, name)
        if os.path.exists(p):
            with open(p, "rb") as f:
                found |= {m.decode() for m in re.findall(rb"com\.unity\.burst@(\d+\.\d+\.\d+)", f.read())}
    if not found:
        raise RuntimeError("could not find the Burst version in the game's data files")
    return sorted(found)[-1]


def fetch_package(version, work):
    """Downloads and unpacks com.unity.burst@version; returns the package's .Runtime folder."""
    root = os.path.join(work, "burst-" + version)
    runtime = os.path.join(root, "pkg", "package", ".Runtime")
    if os.path.exists(os.path.join(runtime, "bcl.exe")):
        return runtime
    expected = KNOWN_SHA1.get(version)
    if not expected:
        raise RuntimeError("Burst %s has no pinned checksum; add it to KNOWN_SHA1 after checking packages.unity.com" % version)
    os.makedirs(root, exist_ok=True)
    tgz = os.path.join(root, "pkg.tgz")
    log("downloading com.unity.burst %s (~480 MB)" % version)
    urllib.request.urlretrieve(REGISTRY % version, tgz)  # follows the registry's redirect to the CDN
    h = hashlib.sha1()
    with open(tgz, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    if h.hexdigest() != expected:
        raise RuntimeError("checksum mismatch for the Burst package: %s != %s" % (h.hexdigest(), expected))
    pkg = os.path.join(root, "pkg")
    shutil.rmtree(pkg, ignore_errors=True)
    with tarfile.open(tgz) as t:
        t.extractall(pkg, filter="data")
    return runtime


def cache_key(version, roots, key_managed):
    """Hash of the inputs that decide the Burst output. key_managed (the ORIGINAL game assemblies) is used when given: our
    IL patches never touch [BurstCompile] code, so patching must not invalidate a 10 minute compile."""
    h = hashlib.sha1(version.encode() + TARGET.encode())
    for p in roots:
        h.update(os.path.basename(p).encode())
        src = os.path.join(key_managed, os.path.basename(p)) if key_managed else p
        with open(src, "rb") as f:
            h.update(hashlib.sha1(f.read()).digest())
    return h.hexdigest()[:16]


def compile_burst(data_dir, work, mono, key_folder, key_managed=None):
    """Returns the path of lib_burst_generated.bundle for a player Data folder (cached by input hash)."""
    version = burst_version(data_dir)
    runtime = fetch_package(version, work)
    managed = os.path.join(data_dir, "Managed")
    with open(os.path.join(data_dir, "ScriptingAssemblies.json")) as f:
        d = json.load(f)
    roots = sorted(os.path.join(managed, n) for n, t in zip(d["names"], d["types"])
                   if t == SCRIPTING_ASSEMBLY_USER and os.path.exists(os.path.join(managed, n)))
    out_dir = os.path.join(work, "burst-out", cache_key(version, roots, key_managed))
    lib = os.path.join(out_dir, "lib_burst_generated.bundle")
    if os.path.exists(lib):
        return lib

    with tempfile.TemporaryDirectory(prefix="burst_aot_") as tmp:
        options = ["--key-folder=" + key_folder, "--decode-folder=" + os.path.join(tmp, "decode"), "--platform=macOS"]
        options += ["--root-assembly=" + p for p in roots]
        options += ["--output=" + os.path.join(tmp, "out", "lib_burst_generated"), "--temp-folder=" + os.path.join(tmp, "temp"),
                    "--target=" + TARGET, "--assembly-folder=" + managed,
                    "--generate-link-xml=" + os.path.join(tmp, "burst.link.xml"), "--opt-level=2"]
        resp = os.path.join(tmp, "options.rsp")
        with open(resp, "w") as f:
            f.write("\n".join(options) + "\n")
        log("compiling %d assemblies for %s (this takes a while)" % (len(roots), TARGET))
        r = subprocess.run([mono, os.path.join(runtime, "bcl.exe"), "+burstc", "@" + resp],
                           cwd=tmp, capture_output=True, text=True)
        built = os.path.join(tmp, "out", "lib_burst_generated.bundle")
        if r.returncode != 0 or not os.path.exists(built):
            raise RuntimeError("burst compilation failed (%d):\n%s%s" % (r.returncode, r.stdout[-4000:], r.stderr[-4000:]))
        os.makedirs(out_dir, exist_ok=True)
        shutil.copy2(os.path.join(tmp, "out", "lib_burst_generated.txt"), out_dir)
        shutil.copy2(built, lib)  # last, so an interrupted run is never mistaken for a cache hit
    return lib


if __name__ == "__main__":
    data, work = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
    key_managed = os.path.abspath(sys.argv[3]) if len(sys.argv) > 3 else None
    unity = os.path.join(work, "cache", "player-6000.0.59f2", "Unity", "Unity.app", "Contents")
    print(compile_burst(data, os.path.join(work, "cache"), os.path.join(unity, "MonoBleedingEdge", "bin", "mono"),
                        os.path.join(unity, "PlaybackEngines", "MacStandaloneSupport"), key_managed))
