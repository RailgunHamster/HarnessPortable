"""Select a native Rust UI in a disposable copy of the actual Windows/macOS host."""
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile


def verify(source, fixture):
    platform = {"darwin": "macos", "win32": "windows"}[sys.platform]
    if platform == "macos":
        bundle = fixture / source.name
        subprocess.run(["ditto", str(source), str(bundle)], check=True)
        host = bundle / "Contents/MacOS/HarnessPortable"
        manifest = bundle / "Contents/Resources/ui-plugins.json"
        entry = "FixtureUi.framework"
        framework = bundle / "Contents/Frameworks" / entry
        framework.mkdir()
        (framework / "Info.plist").write_bytes(plistlib.dumps({
            "CFBundleIdentifier": "com.harness.fixture.ui", "CFBundlePackageType": "FMWK",
            "CFBundleExecutable": "FixtureUi", "CFBundleVersion": "1",
        }))
        library = framework / "FixtureUi"
    else:
        app = fixture / "app"
        shutil.copytree(source.parent, app)
        host = app / source.name
        manifest = app / "ui-plugins.json"
        entry = "FixtureUi.dll"
        library = app / entry

    probe = fixture / "probe.rs"
    probe.write_text('#[no_mangle]\npub extern "C" fn hp_ui_run_v1() -> i32 { 37 }\n')
    subprocess.run(["rustc", "--crate-type", "cdylib", str(probe), "-o", str(library)], check=True)
    profile = json.loads(manifest.read_text(encoding="utf-8"))
    profile["plugins"].append(dict(id="qa.native", service="ui", platform=platform, abi=1, entry=entry))
    profile["profiles"][platform]["ui"] = "qa.native"
    manifest.write_text(json.dumps(profile), encoding="utf-8")
    if platform == "macos":
        subprocess.run(["codesign", "--force", "--deep", "--sign", "-", str(bundle)], check=True)
    data = fixture / "isolated-data"
    data.mkdir()
    run = subprocess.run([str(host)], cwd=fixture, timeout=30,
                         env=dict(os.environ, HARNESS_PORTABLE_DATA_DIRECTORY=str(data)))
    if run.returncode != 37:
        raise RuntimeError(f"Plugin returned {run.returncode}, expected 37")
    print(f"PASS {platform} host selected and ran the replacement UI provider")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="hp-ui-plugin-") as directory:
        verify(Path(sys.argv[1]).resolve(strict=True), Path(directory))
