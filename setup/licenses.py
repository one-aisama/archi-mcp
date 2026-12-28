"""Collects the notices that go with the program: python -I licenses.py <Cargo.lock> <out folder>

The texts of the Rust libraries are taken from the registry of cargo on the computer that built the program.
"""
import glob, os, re, shutil, sys, tomllib

lock, out = sys.argv[1], sys.argv[2]
here = os.path.dirname(os.path.abspath(__file__))
os.makedirs(out, exist_ok=True)
registries = glob.glob(os.path.join(os.environ.get("CARGO_HOME", os.path.expanduser("~/.cargo")), "registry", "src", "*"))
with open(lock, "rb") as f:
    packages = [p for p in tomllib.load(f)["package"] if "source" in p]

listed, texts, absent = [], {}, []
for p in packages:
    name = f"{p['name']}-{p['version']}"
    folder = next((os.path.join(r, name) for r in registries if os.path.isfile(os.path.join(r, name, "Cargo.toml"))), None)
    if folder is None:
        absent.append(name)  # built for other systems only, so never downloaded here
        continue
    with open(os.path.join(folder, "Cargo.toml"), "rb") as f:
        about = tomllib.load(f)["package"]
    listed.append(f"{name}: {about.get('license', 'see the license file')}  {about.get('repository', '')}")
    for file in sorted(os.listdir(folder)):
        path = os.path.join(folder, file)
        if re.match(r"(LICEN|COPYING|NOTICE|UNLICEN|COPYRIGHT)", file, re.I) and os.path.isfile(path):
            with open(path, encoding="utf-8", errors="replace") as f:
                texts.setdefault(f.read().strip(), []).append(f"{name}/{file}")

with open(os.path.join(out, "rust.txt"), "w", encoding="utf-8") as f:
    f.write("Rust libraries inside archi.exe\n\n" + "\n".join(listed) + "\n")
    for text, owners in texts.items():
        f.write("\n" + "=" * 100 + "\n" + ", ".join(owners) + "\n" + "=" * 100 + "\n" + text + "\n")
for file in glob.glob(os.path.join(here, "licenses", "*.txt")):
    shutil.copy(file, out)
print(f"rust: {len(listed)} libraries, {len(texts)} texts; not on this computer: {len(absent)} ({', '.join(absent)})")
