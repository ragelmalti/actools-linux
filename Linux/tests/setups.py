#!/usr/bin/env python3
"""Checks that Steam, AC, its prefix and Proton are found in different setups (native, Flatpak, Snap, several drives,
Valve's Proton and custom ones), using fake home folders and "actools-cli info". Nothing is started or downloaded.

    Linux/tests/setups.py [command to run instead of the built actools-cli, e.g. Content_Manager.AppImage --cli]
"""
import os, pathlib, subprocess, sys, tempfile
from concurrent.futures import ThreadPoolExecutor

linux = pathlib.Path(__file__).resolve().parent.parent
command = sys.argv[1:] or ["dotnet", str(linux / "AcTools.Cli/bin/Debug/net10.0/actools-cli.dll")]
NATIVE = ".local/share/Steam"
FLATPAK = ".var/app/com.valvesoftware.Steam/.local/share/Steam"
SNAP = "snap/steam/common/.local/share/Steam"
VALVE = ("Proton 3.16", "Proton 6.3", "Proton 8.0", "Proton 9.0 (Beta)", "Proton 10.0", "Proton - Experimental", "Proton Hotfix")
cases = []


def write(path, text=""):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text)


def steam(root, *more_libraries):
    (root / "steamapps/common").mkdir(parents=True)
    items = "".join(f'"{i}"\n{{\n"path"\t\t"{p}"\n}}\n' for i, p in enumerate((root,) + more_libraries))
    write(root / "steamapps/libraryfolders.vdf", '"libraryfolders"\n{\n' + items + "}\n")
    return root


def ac(library, prefix_proton=None):
    game = library / "steamapps/common/assettocorsa"
    for d in ("apps", "content/cars", "content/tracks", "system"):
        (game / d).mkdir(parents=True)
    for f in ("acs.exe", "AssettoCorsa.exe"):
        write(game / f)
    compat = library / "steamapps/compatdata/244210"
    (compat / "pfx/drive_c/users/steamuser/Documents").mkdir(parents=True)
    if prefix_proton:
        write(compat / "config_info", f"10.0-200\n{prefix_proton}/files/share/fonts/\n{prefix_proton}/files/lib/\n")
    write(library / "steamapps/appmanifest_244210.acf", '"AppState"\n{\n"installdir"\t\t"assettocorsa"\n}\n')


def valve(library, *names):
    for name in names or VALVE:
        write(library / "steamapps/common" / name / "proton")


def custom(root, folder, name):
    write(root / "compatibilitytools.d" / folder / "proton")
    write(root / "compatibilitytools.d" / folder / "compatibilitytool.vdf",
          '"compatibilitytools"\n{\n"compat_tools"\n{\n"%s"\n{\n}\n}\n}\n' % name)


def choose(root, tool, app="244210"):
    write(root / "config/config.vdf",
          '"InstallConfigStore"\n{\n"CompatToolMapping"\n{\n"%s"\n{\n"name"\t\t"%s"\n}\n}\n}\n' % (app, tool))


def case(name, home, **expected):
    cases.append((name, home, expected))


with tempfile.TemporaryDirectory(prefix="AC setups ") as tmp:
    base = pathlib.Path(tmp).resolve()

    def native(name):
        return base / name, steam(base / name / NATIVE)

    for tool, folder in (("proton_experimental", "Proton - Experimental"), ("proton_hotfix", "Proton Hotfix"), ("proton_10", "Proton 10.0"),
                         ("proton_9", "Proton 9.0 (Beta)"), ("proton_8", "Proton 8.0"), ("proton_63", "Proton 6.3"),
                         ("proton_316_beta", "Proton 3.16")):
        home, root = native("Valve " + tool)
        ac(root); valve(root); choose(root, tool)
        case(home.name, home, AC=f"{NATIVE}/steamapps/common/assettocorsa", Proton=f"{NATIVE}/steamapps/common/{folder}/proton", Start="steam")

    home, root = native("Valve Proton for all games")
    ac(root); valve(root); choose(root, "proton_9", "0")
    case(home.name, home, Proton=f"{NATIVE}/steamapps/common/Proton 9.0 (Beta)/proton")

    home, root = native("GE-Proton")
    ac(root); valve(root); custom(root, "GE-Proton10-4", "GE-Proton10-4"); choose(root, "GE-Proton10-4")
    case(home.name, home, Proton=f"{NATIVE}/compatibilitytools.d/GE-Proton10-4/proton")

    home, root = native("No choice in Steam, prefix made by Proton 8")
    ac(root, root / "steamapps/common/Proton 8.0"); valve(root)
    case(home.name, home, Proton=f"{NATIVE}/steamapps/common/Proton 8.0/proton")

    home, root = native("Chosen Proton removed, prefix made by Experimental")
    ac(root, root / "steamapps/common/Proton - Experimental"); valve(root); choose(root, "GE-Proton9-1")
    case(home.name, home, Proton=f"{NATIVE}/steamapps/common/Proton - Experimental/proton")

    home = base / "Second drive"; drive = home / "mnt/Games Drive"; drive.mkdir(parents=True)
    root = steam(home / NATIVE, drive); ac(drive); valve(drive); choose(root, "proton_9")
    case(home.name, home, Steam=NATIVE, AC="mnt/Games Drive/steamapps/common/assettocorsa", Prefix="mnt/Games Drive/steamapps/compatdata/244210/pfx",
         Proton="mnt/Games Drive/steamapps/common/Proton 9.0 (Beta)/proton")

    for name, where, start in (("Flatpak", FLATPAK, "flatpak run com.valvesoftware.Steam"), ("Snap", SNAP, "snap run steam")):
        home = base / name; root = steam(home / where); ac(root); valve(root); choose(root, "proton_9")
        case(name, home, Steam=where, AC=f"{where}/steamapps/common/assettocorsa", Start=start)
        home = base / f"{name} and an empty native Steam"; steam(home / NATIVE); root = steam(home / where); ac(root); valve(root); choose(root, "proton_9")
        case(home.name, home, Steam=where, AC=f"{where}/steamapps/common/assettocorsa", Start=start,
             Proton=f"{where}/steamapps/common/Proton 9.0 (Beta)/proton")

    home = base / "No Steam"; home.mkdir()
    case(home.name, home, Steam="?", AC="?", Prefix="?", Documents="Documents")

    def run(item):
        name, home, expected = item
        env = {k: v for k, v in os.environ.items() if not k.startswith(("ACTOOLS_", "XDG_"))}
        env["HOME"] = str(home)
        out = subprocess.run(command + ["info"], env=env, cwd=tmp, capture_output=True, text=True, timeout=60)
        found = dict(l.split(": ", 1) for l in out.stdout.splitlines() if ": " in l)
        wrong = []
        for key, value in expected.items():
            actual = found.get(key, "(nothing)").split(" (Steam mapping")[0]
            wanted = value if value == "?" or key == "Start" else str(home / value)
            if actual != wanted:
                wrong.append(f"      {key}: {actual}\n      expected: {wanted}")
        return name, wrong, out.stderr[-500:] if wrong else ""

    with ThreadPoolExecutor(4) as pool:
        results = list(pool.map(run, cases))

for name, wrong, errors in results:
    print("FAIL " if wrong else "ok   ", name)
    if wrong:
        print("\n".join(wrong), errors)
failed = sum(1 for r in results if r[1])
print(f"\n{failed} of {len(results)} setups failed." if failed else f"\nAll {len(results)} setups passed.")
sys.exit(1 if failed else 0)
