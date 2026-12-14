#!/usr/bin/env python3
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at http://mozilla.org/MPL/2.0/.
#
# As a special exception to the Mozilla Public License, version 2.0, if you
# compile your application source code and portions of this software are
# embedded into the generated object code or executable form as a normal
# consequence of the compilation process (such as inline functions,
# templates, generics, or macros), you may redistribute such embedded portions
# in such object code or executable form without complying with the source code
# availability requirements or notice obligations of Section 3 of the MPL 2.0.

import os
import sys
import json
import time
import fcntl
import shutil
import subprocess
import glob
import re
import hashlib
import itertools
import random
import argparse
import threading
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

# Fix dotnet first-time use experience in read-only sandbox
os.environ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
os.environ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
os.environ["DOTNET_NOLOGO"] = "1"
os.environ["DOTNET_CLI_HOME"] = "/tmp"

# The installation the tests compile against: this tree, unless
# BJOLANG_HOME names another. An installed bjoc otherwise uses the standard
# library and runtime of its own install (install.sh in bjoc).
os.environ.setdefault("BJOLANG_HOME", str(Path(__file__).resolve().parent))

# Color definitions
RED = '\033[0;31m'
GREEN = '\033[0;32m'
YELLOW = '\033[0;33m'
BLUE = '\033[0;34m'
NC = '\033[0m' # No Color

def print_color(color, text):
    print(f"{color}{text}{NC}")

ap = argparse.ArgumentParser(
    description="Builds the compiler and the standard library, then runs the test suite.",
    epilog="With no options, everything runs.")
ap.add_argument("--only", choices=["programs"],
                help="programs: the numbered tests, the error, warning and codegen tests, and "
                     "nothing that tests the toolchain. For a change to the standard library.")
ap.add_argument("--touching", action="append", default=[], metavar="MODULE",
                help="only the tests that import MODULE, directly or through another module. "
                     "MODULE is std/compress, '(std compress)' or a path to a .bjo file. "
                     "Repeatable, or comma-separated. Implies --only programs.")
ap.add_argument("--no-opt", action="store_true",
                help="compiles the tests with BJOLANG_NO_OPT=1, which skips the passes that only "
                     "make a program faster. A program must mean the same without them. The "
                     "standard library and the fixture libraries are built as usual, and the "
                     "codegen tests, which check optimized C#, are skipped. Implies --only programs.")
ARGS = ap.parse_args()
TOUCHING = [m for arg in ARGS.touching for m in arg.split(",") if m.strip()]
NO_OPT = ARGS.no_opt
PROGRAMS_ONLY = ARGS.only == "programs" or bool(TOUCHING) or NO_OPT

print_color(BLUE, "=== Bjolang Optimized Parallel Test Runner (Python) ===")
print("")

MAX_JOBS = min(32, (os.cpu_count() or 8))

class CompilerSlots:
    """At most `n` batch compilers at once, whoever started them.

    - Batches of different kinds of test run at the same time (see "Run
      everything"), and each kind asks for MAX_JOBS compilers. A compiler
      holds a few hundred MB, and three kinds at once would be three times
      the cores.
    - A free slot goes to a waiter of priority 0 before one of priority 1.
      The numbered tests compile at 0: their programs still have to run
      after the compile, so the other batches fill in around them.
    """

    def __init__(self, n):
        self._free = n
        self._waiting = [0, 0]
        self._cond = threading.Condition()

    def acquire(self, priority):
        with self._cond:
            self._waiting[priority] += 1
            while self._free == 0 or any(self._waiting[p] for p in range(priority)):
                self._cond.wait()
            self._waiting[priority] -= 1
            self._free -= 1

    def release(self):
        with self._cond:
            self._free += 1
            self._cond.notify_all()


COMPILER_SLOTS = CompilerSlots(MAX_JOBS)

# Manage Lock
lock_fd = None
try:
    lock_fd = os.open(".test-lock", os.O_CREAT | os.O_RDWR)
    try:
        fcntl.flock(lock_fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        # On stderr, and flushed: stdout is block-buffered when it is redirected
        # to a file, so this message would sit in the buffer for as long as the
        # wait lasts — and a run blocked on the lock is then indistinguishable
        # from a run that has hung. Anything still holding the lock counts,
        # including a REPL left open in this working tree.
        print("Another test runner is using this working tree. Waiting for it...",
              file=sys.stderr, flush=True)
        fcntl.flock(lock_fd, fcntl.LOCK_EX)
except Exception as e:
    print_color(RED, f"Failed to acquire lock: {e}")
    sys.exit(1)

# Ensure dotnet subprocesses don't inherit the lock fd
os.set_inheritable(lock_fd, False)

# `build_compiler.sh` vet var kompilatorn ligger och bygger den när något den
# är gjord av är nyare än den. Den skriver ingenting när kompilatorn är
# aktuell, vilket är hur utskriften nedan vet om något byggdes.
# `BJOLANG_COMPILER`, when set, is the compiler the tests are built with
# instead, such as bjoc, as it is for `bjo`.
COMPILER_DLL = Path(os.environ.get("BJOLANG_COMPILER")
                    or subprocess.run(["./build_compiler.sh", "--path"],
                                      capture_output=True, text=True, check=True).stdout.strip())

# Whether the compiler writes C# (`--emit-cs`, `--emit-cs-beside`): the F#
# compiler does. bjoc writes IL, and rejects the flags as deprecated. Only
# the codegen tests read the C#; the other checks compare the assemblies.
EMITS_CS = COMPILER_DLL.name == "Bjolang.dll"

# Whether the compiler reads `BJOLANG_NAME_ORDER=scrambled` (Name.fs): the F#
# compiler does. bjoc does not, so for it the name-order check would compare
# two identical builds of lib/, and is skipped.
SCRAMBLES_NAMES = COMPILER_DLL.name == "Bjolang.dll"


def built_hashes(path):
    """The MD5 of each of the `.exe`, `.dll` and `.pdb` built from `path`."""
    built = {}
    for ext in (".exe", ".dll", ".pdb"):
        f = Path(path).with_suffix(ext)
        if f.exists():
            built[ext] = hashlib.md5(f.read_bytes()).hexdigest()
    return built

print_color(BLUE, "Checking if compiler needs rebuilding...")
result = subprocess.run(["./build_compiler.sh"], capture_output=True, text=True)
if result.returncode != 0:
    print_color(RED, "Compiler build failed!")
    print(result.stdout)
    print(result.stderr)
    sys.exit(1)
if result.stdout.strip():
    print_color(GREEN, "Compiler build succeeded.\n")
else:
    print_color(GREEN, "Compiler is up to date, skipping build.\n")

if not COMPILER_DLL.exists():
    print_color(RED, f"Could not find compiler binary at {COMPILER_DLL}")
    sys.exit(1)

# Create a temporary directory for logs in the workspace
LOG_DIR = Path("TestFiles/.test-logs")
if LOG_DIR.exists():
    shutil.rmtree(LOG_DIR)
LOG_DIR.mkdir(parents=True)


# --- Batchkompilering ---------------------------------------------------
#
# En kall kompilatorprocess kostar omkring en halv sekund innan den har gjort
# någonting alls — värdstart, JIT av frontenden, reflektion över körtidens
# assemblies — och omkring 70 ms per modul därefter. Sviten har närmare 400
# rotfiler att kompilera, så en process per fil betalar det första talet 400
# gånger.
#
# `--batch` lämnar över många filer till en process, som isolerar dem från
# varandra med `Session.isolated` och svarar med en JSON-rad per fil. Det som
# behövs här är alltså inte längre en kompilator per fil utan en per klunga.

_batch_seq = itertools.count()

def chunk(items, n):
    """Delar upp `items` i högst `n` listor, varvat så att de blir jämnstora."""
    buckets = [[] for _ in range(n)]
    for i, item in enumerate(items):
        buckets[i % n].append(item)
    return [b for b in buckets if b]

def compile_one(bjo_file, lib=False, debug=False):
    """Kompilerar en ensam fil, i formen ett batchsvar har.

    Reserv för filer som en batch inte hann svara om — en kompilator som dör
    mitt i tar med sig resten av sin klunga, och ett testfall som aldrig
    kördes ska inte kunna se ut som ett som gick igenom.
    """
    path = Path(bjo_file)
    cmd = ["dotnet", str(COMPILER_DLL)]
    if lib:
        cmd.append("--lib")
    if debug:
        cmd.append("--debug")
        if EMITS_CS:
            # The place the batch's --emit-cs-beside chooses, so that whoever
            # reads the generated C# finds it in one place.
            cmd += ["--emit-cs", str(path.with_suffix(".out.cs"))]
    cmd.append(str(path))

    res = subprocess.run(cmd, capture_output=True, text=True)

    artifact = ""
    for ext in (".exe", ".dll"):
        candidate = path.with_suffix(ext)
        if candidate.exists():
            artifact = str(candidate.resolve())
            break

    return {"file": str(path.resolve()), "status": res.returncode,
            "output": res.stdout + res.stderr, "artifact": artifact}

def batch_compile(files, lib=False, debug=False, if_stale=False, tag="batch", priority=1):
    """Kompilerar `files` i en kompilatorprocess.

    Ger en tabell från absolut sökväg till batchsvaret, så att den som frågade
    kan slå upp vilken fil som helst av dem den bad om oavsett hur den stavade
    sökvägen.

    Filerna går via `--files-from` snarare än som argument: listorna blir
    hundratals poster långa, och en fil på disk håller sig utanför skalets
    citeringsregler och argumentlängdsgräns.
    """
    files = [str(f) for f in files]
    if not files:
        return {}

    n = next(_batch_seq)
    list_file = LOG_DIR / f"{tag}_{n}.files"
    report_file = LOG_DIR / f"{tag}_{n}.report"
    list_file.write_text("\n".join(files) + "\n")

    cmd = ["dotnet", str(COMPILER_DLL), "--batch",
           "--files-from", str(list_file), "--report", str(report_file)]
    if lib:
        cmd.append("--lib")
    if debug:
        cmd.append("--debug")
        if EMITS_CS:
            # Each input's C# beside it, for the codegen tests to read.
            cmd.append("--emit-cs-beside")
    if if_stale:
        cmd.append("--if-stale")

    COMPILER_SLOTS.acquire(priority)
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True)
    finally:
        COMPILER_SLOTS.release()

    results = {}
    if report_file.exists():
        for line in report_file.read_text().splitlines():
            if line.strip():
                entry = json.loads(line)
                results[entry["file"]] = entry

    # En batch som dog innan sista filen lämnar ett kortare svar än frågan.
    # Resten kompileras var för sig hellre än att rapporteras som något —
    # långsamt, men bara i det läget, och det är ett läge som annars göms.
    missing = [f for f in files if str(Path(f).resolve()) not in results]
    if missing:
        print_color(YELLOW,
                    f"  Batch '{tag}' answered for {len(results)}/{len(files)} files "
                    f"(exit {proc.returncode}); recompiling {len(missing)} individually.")
        for f in missing:
            results[str(Path(f).resolve())] = compile_one(f, lib=lib, debug=debug)

    return results

def batch_compile_parallel(chunks, lib=False, debug=False, if_stale=False, tag="batch", priority=1):
    """Kör en batch per klunga, klungorna samtidigt."""
    results = {}
    with ThreadPoolExecutor(max_workers=MAX_JOBS) as executor:
        futures = [executor.submit(batch_compile, c, lib=lib, debug=debug,
                                   if_stale=if_stale, tag=tag, priority=priority)
                   for c in chunks]
        for future in as_completed(futures):
            results.update(future.result())
    return results

def result_for(results, bjo_file):
    return results[str(Path(bjo_file).resolve())]

def remove_artifacts(bjo_file, extra=()):
    """Raderar det en kompilering av `bjo_file` lämnar efter sig."""
    path = Path(bjo_file)
    for suffix in (".exe", ".dll", ".bjoi", ".runtimeconfig.json", ".deps.json", ".pdb") + tuple(extra):
        path.with_suffix(suffix).unlink(missing_ok=True)


# Standard library
STD_DIR = Path("lib/std")
print_color(BLUE, "Checking the standard library...")
with open(LOG_DIR / "std.log", "w") as std_log:
    result = subprocess.run(["./build_std.sh"], stdout=std_log, stderr=subprocess.STDOUT)

if result.returncode != 0:
    print_color(RED, "Standard library build failed!")
    with open(LOG_DIR / "std.log") as f:
        print(f.read())
    sys.exit(1)

with open(LOG_DIR / "std.log") as f:
    std_out = f.read()
std_built = std_out.count("Built library:")
std_current = std_out.count("Up to date:")
print_color(GREEN, f"Standard library: {std_built} built, {std_current} already current.")

# --- Fixture libraries ---
#
# `--if-stale` ställer samma fråga som en import gör: finns det en aktuell
# `.dll`? Kompilatorn svarar på den redan, och svarar också på följdfrågan om
# vilken ordning de ska byggas i — den som är ett beroende till en annan byggs
# när den nås. Det som stod här förut var en egen kopia av båda: en
# regexavläsning av importerna och en vågschemaläggare ovanpå den.
print("")
INC_DIR = Path("TestFiles/inc")
FIXTURE_STAMP = INC_DIR / ".built-from"
fixtures_built = 0
fixtures_current = 0

def fixture_modules():
    """De filer i `inc` som är moduler snarare än inkluderade fragment."""
    modules = []
    for f in sorted(INC_DIR.glob("*.bjo")):
        content = f.read_text()
        if re.search(r'^[ \t]*\((export|def/macro|def/pattern|def/loop-clause|def/hash-extend)', content, re.MULTILINE):
            modules.append(f)
    return modules

def mtime(path):
    return path.stat().st_mtime if path.exists() else 0

def fixtures_possibly_stale(modules, moved):
    """Är det värt att starta en kompilator för att fråga ordentligt?

    Grovt med flit. Varje `.bjo` i katalogen räknas som indata till varenda
    fixtur, så en ändrad inkluderad fil väcker hela uppsättningen — det är
    kompilatorn som vet vilken av dem det faktiskt gällde, och den frågan är
    inte värd en process om ingenting alls har rört sig.
    """
    if moved:
        return True

    newest_input = max(
        [mtime(COMPILER_DLL)]
        + [mtime(f) for f in INC_DIR.glob("*.bjo")]
        + [mtime(d) for d in STD_DIR.glob("*.dll")]
    )

    for f in modules:
        dll = f.with_suffix(".dll")
        if not dll.exists() or newest_input > mtime(dll):
            return True

    return False

def build_fixture_libs():
    global fixtures_built, fixtures_current

    modules = fixture_modules()
    if not modules:
        return

    # Sökvägarna en modul byggdes mot står i dess `.dll`. Ett flyttat träd gör
    # dem alla fel på en gång, och ingen tidsstämpel säger det.
    try:
        moved = FIXTURE_STAMP.read_text().strip() != os.getcwd()
    except FileNotFoundError:
        moved = True

    if moved:
        for f in modules:
            remove_artifacts(f)

    if not fixtures_possibly_stale(modules, moved):
        fixtures_current = len(modules)
        return

    before = {f: mtime(f.with_suffix(".dll")) for f in modules}

    # En grafbyggnad: kompilatorn läser importerna och bygger det som är redo
    # parallellt, i stället för en batch som tar dem en i taget. Modulerna ges
    # som filer och inte som katalogen, eftersom `inc` också har fragment som
    # bara inkluderas och inte är moduler för sig.
    res = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph"] + [str(f) for f in modules],
                         capture_output=True, text=True)
    if res.returncode != 0:
        print_color(RED, "Failed to build the fixture libraries")
        print(res.stdout + res.stderr)
        sys.exit(1)

    for f in modules:
        if mtime(f.with_suffix(".dll")) != before[f]:
            fixtures_built += 1
        else:
            fixtures_current += 1

    FIXTURE_STAMP.write_text(os.getcwd())

print_color(BLUE, f"Building fixture libraries in {INC_DIR}...")
build_fixture_libs()
print_color(GREEN, f"Fixture libraries: {fixtures_built} built, {fixtures_current} already current.")
print("")

# After the libraries: they are built as usual, and only the tests' own
# modules are compiled without the optimizations.
if NO_OPT:
    os.environ["BJOLANG_NO_OPT"] = "1"
    print_color(BLUE, "--no-opt: compiling the tests with BJOLANG_NO_OPT=1.")
    print("")


# --- Testfilerna ---
#
# Grupperade på trebokstavsprefix som förut, eftersom filer med samma prefix
# hör ihop och ska köras i ordning. Kompileringen sker däremot inte längre per
# grupp utan per klunga av grupper, i en batch var.

bjo_files = sorted(glob.glob("TestFiles/[0-9][0-9][0-9]_*.bjo"))
groups = {}
for f in bjo_files:
    groups.setdefault(os.path.basename(f)[:3], []).append(f)
prefixes = sorted(groups)

if not prefixes:
    print_color(RED, "No test files matching TestFiles/[0-9][0-9][0-9]_*.bjo found.")
    sys.exit(1)

ERROR_DIR = Path("TestFiles/errors")
WARNING_DIR = Path("TestFiles/warnings")
CODEGEN_DIR = Path("TestFiles/codegen")
RAISES_DIR = Path("TestFiles/raises")
all_error_files = sorted(ERROR_DIR.glob("*.bjo")) if ERROR_DIR.exists() else []
all_warning_files = sorted(WARNING_DIR.glob("*.bjo")) if WARNING_DIR.exists() else []
all_codegen_files = sorted(CODEGEN_DIR.glob("*.bjo")) if CODEGEN_DIR.exists() else []
all_raises_files = sorted(RAISES_DIR.glob("*.bjo")) if RAISES_DIR.exists() else []


def module_path(spec):
    """The .bjo file a --touching argument names: std/compress, (std compress),
    std compress, or a path."""
    s = spec.strip()
    if s.endswith(".bjo"):
        path = Path(s)
    else:
        parts = s.strip("()").replace("/", " ").split()
        path = Path("lib", *parts).with_suffix(".bjo")
    if not path.exists():
        print_color(RED, f"--touching {spec}: no module at {path}")
        sys.exit(2)
    return path.resolve()


def import_graph(files):
    """Each module's direct imports, as resolved paths, for `files` and what
    they import. Read from `--build-graph --dry-run`, which builds nothing."""
    res = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", "--dry-run"] + [str(f) for f in files],
                         capture_output=True, text=True)
    if res.returncode != 0:
        print_color(RED, "Could not read the import graph:")
        print(res.stdout + res.stderr)
        sys.exit(1)
    graph, current = {}, None
    for line in res.stdout.splitlines():
        entry = re.match(r'^[A-Z][^:]*: (.+)\.(?:dll|exe)$', line)
        if entry:
            current = Path(entry.group(1) + ".bjo").resolve()
            graph.setdefault(current, set())
            continue
        imports = re.match(r'^\s+imports (.+)$', line)
        if imports and current is not None:
            graph[current].update(Path(m).resolve() for m in imports.group(1).split(", "))
    return graph


def depends_on(graph, targets):
    """The modules that are one of `targets`, or import one, directly or not."""
    importers = {}
    for m, imports in graph.items():
        for d in imports:
            importers.setdefault(d, set()).add(m)
    found, todo = set(targets), list(targets)
    while todo:
        for m in importers.get(todo.pop(), ()):
            if m not in found:
                found.add(m)
                todo.append(m)
    return found


SELECTED = None
if TOUCHING:
    targets = {module_path(m) for m in TOUCHING}
    candidates = bjo_files + all_error_files + all_warning_files + all_codegen_files
    SELECTED = depends_on(import_graph(candidates), targets)


def selected(files):
    return list(files) if SELECTED is None else [f for f in files if Path(f).resolve() in SELECTED]


if SELECTED is not None:
    # A group runs whole, or not at all: its files are compiled in order.
    prefixes = [p for p in prefixes if selected(groups[p])]
    bjo_files = [f for p in prefixes for f in groups[p]]
    print_color(BLUE, f"--touching {', '.join(TOUCHING)}: {len(prefixes)} groups, "
                      f"{len(selected(all_error_files))} error, {len(selected(all_warning_files))} warning and "
                      f"{len(selected(all_codegen_files))} codegen tests.")
def backend_of(path):
    """The backend a test is for: `cs` or `il` from its `;; BACKEND:` line,
    or None for a test of the language, which runs under both. A test whose
    outcome is set by one backend (C# rejects a constant divided by zero,
    IL does not) is written once for each."""
    with open(path, errors="replace") as f:
        for line in f:
            m = re.match(r'^\s*;;\s*BACKEND:\s*(cs|il)\s*$', line)
            if m:
                return m.group(1)
    return None


def for_backend(files):
    """The files of `files` that run under the compiler being tested."""
    mine = "cs" if EMITS_CS else "il"
    return [f for f in files if backend_of(f) in (None, mine)]


bjo_files = for_backend(bjo_files)
groups = {p: for_backend(fs) for p, fs in groups.items()}
prefixes = [p for p in prefixes if groups[p]]
error_files = for_backend(selected(all_error_files))
warning_files = for_backend(selected(all_warning_files))
raises_files = for_backend(selected(all_raises_files))
codegen_files = for_backend(selected(all_codegen_files))

# Hur länge ett testprogram får köra.
#
# Ett program som hänger hängde förut hela sviten: körningen har ingen egen
# tidsgräns, och de andra grupperna blir klara utan att någon sammanställning
# skrivs ut. Gränsen är per program och inte per grupp, eftersom en grupp är
# flera program i följd.
#
# Ett test som fungerar blir klart långt under den här gränsen, så det som
# tar längre tid har fastnat snarare än blivit långsamt.
RUN_TIMEOUT = 10


def run_prefix_group(prefix, log_file, compiled):
    """Kör en grupps redan kompilerade program, i filordning."""
    for bjo_file in groups[prefix]:
        basename = os.path.basename(bjo_file)
        bjo_path = Path(bjo_file)
        exe_file = bjo_path.with_suffix(".exe")
        entry = result_for(compiled, bjo_file)

        with open(log_file, "a") as out:
            out.write(f"=== Compiling {basename} ===\n")
            out.write(entry["output"])

        if entry["status"] != 0:
            with open(log_file, "a") as out:
                out.write(f"FAIL_COMPILE: {basename}\n")
            return 1

        # Ingen `.exe` betyder att filen saknar `main` och byggdes som
        # bibliotek. Den har inget att köra, och det är ett godkänt utfall.
        if not exe_file.exists():
            with open(log_file, "a") as out:
                out.write(f"PASS_LIB: {basename}\n")
            continue

        with open(log_file, "a") as out:
            out.write(f"=== Running {basename} ===\n")

        input_file = bjo_path.with_suffix(".in")
        run_output_file = Path(f"{log_file}.run")
        if run_output_file.exists():
            run_output_file.unlink()

        with open(run_output_file, "w") as out:
            stdin = None
            if input_file.exists():
                stdin = open(input_file, "r")
            try:
                res = subprocess.run(["dotnet", str(exe_file)], stdin=stdin, stdout=out,
                                     stderr=subprocess.STDOUT, timeout=RUN_TIMEOUT)
            except subprocess.TimeoutExpired:
                # Programmet dödas av `subprocess.run` innan undantaget når
                # hit, så gruppen kan avslutas som vilket annat fel som helst.
                with open(log_file, "a") as log:
                    log.write(f"FAIL_RUN: {basename} (timed out after {RUN_TIMEOUT}s)\n")
                out.close()
                run_output_file.unlink()
                return 2
            finally:
                if stdin:
                    stdin.close()

        with open(run_output_file, "r") as run_out:
            run_content = run_out.read()

        with open(log_file, "a") as out:
            out.write(run_content)

        if res.returncode != 0:
            with open(log_file, "a") as out:
                out.write(f"FAIL_RUN: {basename}\n")
            run_output_file.unlink()
            return 2

        if "FAILURE:" in run_content:
            with open(log_file, "a") as out:
                out.write(f"FAIL_LOGIC: {basename}\n")
            run_output_file.unlink()
            return 3

        run_output_file.unlink()
        with open(log_file, "a") as out:
            out.write(f"PASS: {basename}\n")

    return 0

# --- Packages -----------------------------------------------------------
#
# Vad ett paket är: ett namn och en katalog. Det som provas här är att namnet
# bestämmer modulens identitet och katalogen bara var filen ligger — annars kan
# ett hämtat beroende inte byggas i två projekt, och ett delat byggcache är
# omöjligt senare.

def old_lib_namespace(path):
    """Namnrymdsregeln som gällde före paketen, kvar bara som facit.

    Kopian ligger här och inte i kompilatorn: kravet är att varje fil under
    `lib/` får exakt samma namn som förr, och ett facit som hämtas ur det som
    provas bevisar ingenting.
    """
    full = Path(path).resolve()
    directory = full.parent

    def ident_segment(s):
        s = s.replace(".", "_").replace("-", "_")
        cleaned = "".join(c if (c.isalnum() or c == "_") else "_" for c in s)
        return ("_" + cleaned) if cleaned[:1].isdigit() else cleaned

    lib_root = None
    walker = directory
    while True:
        if walker.name == "lib" and (walker / "std").is_dir():
            lib_root = walker
            break
        if walker.parent == walker:
            break
        walker = walker.parent

    if lib_root is None:
        return None

    relative = directory.relative_to(lib_root)
    segments = ["lib"] if str(relative) == "." else [ident_segment(p) for p in relative.parts]
    return "BjoMod." + ".".join(segments)


def run_package_tests():
    PKG_DIR = (LOG_DIR / "packages").resolve()
    p_total, p_failed = 0, 0
    p_failures = []

    def check_that(label, ok, detail=""):
        nonlocal p_total, p_failed
        p_total += 1
        if not ok:
            p_failed += 1
            p_failures.append(f"{label}: {detail}" if detail else label)

    def write(path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)
        return path

    def compile_with(roots, source, *extra):
        cmd = ["dotnet", str(COMPILER_DLL)]
        if roots is not None:
            cmd += ["--roots", str(roots)]
        cmd += list(extra) + [str(source)]
        return subprocess.run(cmd, capture_output=True, text=True)

    def bjomod_strings(dll):
        """Varje `BjoMod.…`-sträng i en assembly, som byte-jämförelse.

        Assemblynamnet står i metadatan och läses riktigt med
        `AssemblyName.GetAssemblyName`, vilket kräver .NET. Här jämförs i
        stället alla namnsträngar assemblyn bär: är identiteten härledd ur
        sökvägen skiljer de sig mellan två kataloger, och är den härledd ur
        paketnamnet är de lika. Samma fråga, utan en .NET-process per test.
        """
        data = Path(dll).read_bytes()
        return set(re.findall(rb"BjoMod\.[A-Za-z0-9_.]+", data))

    PKG_DIR.mkdir(parents=True, exist_ok=True)

    # 1. Standardbiblioteket byter inte identitet.
    lib_checked = 0
    for bjo in sorted(Path("lib").rglob("*.bjo")):
        dll = bjo.with_suffix(".dll")
        if not dll.exists():
            continue
        expected = old_lib_namespace(bjo) + "." + bjo.stem.replace(".", "_").replace("-", "_")
        lib_checked += 1
        if expected.encode() not in dll.read_bytes():
            check_that("the standard library keeps its identity", False, f"{bjo} is no longer {expected}")
            break
    else:
        check_that("the standard library keeps its identity", lib_checked > 0,
                   "no built standard library to compare against")

    # 2. Samma paket i två kataloger är samma modul.
    core = '(import (std prelude))\n(export greet)\n(: greet (-> string string))\n(defun (greet who) (str "hello, " who))\n'
    loud = '(import (std prelude))\n(import "core.bjo")\n(export shout)\n(: shout (-> string string))\n(defun (shout who) (str (greet who) "!"))\n'
    app = '(import (std prelude))\n(import (relocpkg core))\n(import (relocpkg loud))\n(defun (main) (println (shout "x")) 0)\n'

    built = {}
    for where in ("a", "b"):
        base = PKG_DIR / f"reloc{where}"
        write(base / "src" / "core.bjo", core)
        write(base / "src" / "loud.bjo", loud)
        write(base / "app.bjo", app)
        write(base / "roots.bjo", '(roots (root (relocpkg) "src"))\n')
        res = compile_with(base / "roots.bjo", base / "app.bjo")
        built[where] = (res, base)

    if all(res.returncode == 0 for res, _ in built.values()):
        names = {w: bjomod_strings(base / "src" / "core.dll") for w, (_, base) in built.items()}
        check_that("a package relocated keeps its namespace and assembly name",
                   names["a"] == names["b"],
                   f"{sorted(names['a'] - names['b'])} against {sorted(names['b'] - names['a'])}")
        check_that("and that name is the package's, not the directory's",
                   b"BjoMod.relocpkg.core" in names["a"],
                   f"got {sorted(names['a'])}")

        # 3. En fil nådd på två sätt är en assembly.
        _, base = built["a"]
        check_that("one file reached two ways is one assembly",
                   len(list((base / "src").glob("core*.dll"))) == 1,
                   str(sorted(p.name for p in (base / "src").glob("*.dll"))))
        ran = subprocess.run(["dotnet", str(base / "app.exe")], capture_output=True, text=True)
        check_that("and the program linking it runs", ran.stdout == "hello, x!\n", ran.stdout + ran.stderr)

        # 12. Metadata namnger modulen, inte sökvägen.
        deps = (base / "src" / "loud.bjoi").read_bytes()
        check_that("a library records a dependency by module name",
                   b"(std prelude)" in deps,
                   "no module entry in the metadata")
        check_that("and not by the path it was built from",
                   str((Path("lib") / "std" / "prelude.dll").resolve()).encode() not in deps,
                   "an absolute path to the standard library survived")
    else:
        which = [w for w, (res, _) in built.items() if res.returncode != 0]
        check_that("a package relocated keeps its namespace and assembly name", False,
                   f"the package did not build in {which}: {built[which[0]][0].stdout[-400:]}")

    # 4. En import som inte går att lösa upp är ett fel, på formens rad.
    unresolved = PKG_DIR / "unresolved"
    write(unresolved / "src" / "there.bjo", '(import (std prelude))\n(export here)\n(: here (-> int))\n(defun (here) 1)\n')
    write(unresolved / "roots.bjo", '(roots (root (up) "src"))\n')
    for label, body, wanted in [
        ("an unknown package", '(import (std prelude))\n(import (nosuch core))\n(defun (main) 0)\n',
         "no package named (nosuch)"),
        ("a known package without the module", '(import (std prelude))\n(import (up nope))\n(defun (main) 0)\n',
         "has no nope.bjo"),
        ("a relative path that is not there", '(import (std prelude))\n(import "nowhere.bjo")\n(defun (main) 0)\n',
         "no such file: nowhere.bjo"),
    ]:
        source = write(unresolved / f"{wanted.split()[0]}_case.bjo", body)
        res = compile_with(unresolved / "roots.bjo", source)
        said = res.stdout + res.stderr
        check_that(f"{label} is refused", res.returncode != 0, "it compiled")
        check_that(f"{label} says what is missing", wanted in said, said[-300:])
        check_that(f"{label} points at the import form", ":2" in said, said[-300:])

    # 4b. Ett paketnamn är inte en modul: det finns ingenting kvar att lägga till
    # rotens katalog, så importen namnger en katalog och inte en fil.
    package_itself = write(unresolved / "package_itself.bjo",
                           '(import (std prelude))\n(import (up))\n(defun (main) 0)\n')
    res = compile_with(unresolved / "roots.bjo", package_itself)
    said = res.stdout + res.stderr
    check_that("importing a package name is refused", res.returncode != 0, "it compiled")
    check_that("and it says a package is not a module, and how to import one",
               "is a package, not a module" in said and "(up name)" in said, said[-300:])
    check_that("and it points at the import form", ":2" in said, said[-300:])

    # 5. Ett uttryckligt `.dll` i en import är fortfarande en assembly.
    explicit = PKG_DIR / "explicit"
    write(explicit / "prebuilt.bjo", '(import (std prelude))\n(export answer)\n(: answer (-> int))\n(defun (answer) 42)\n')
    lib_res = compile_with(None, explicit / "prebuilt.bjo", "--lib")
    write(explicit / "user.bjo", '(import (std prelude))\n(import "prebuilt.dll")\n(defun (main) (println (int->string (answer))) 0)\n')
    use_res = compile_with(None, explicit / "user.bjo")
    ran = subprocess.run(["dotnet", str(explicit / "user.exe")], capture_output=True, text=True) \
        if use_res.returncode == 0 else None
    check_that("an import naming a .dll outright still links it",
               lib_res.returncode == 0 and use_res.returncode == 0 and ran.stdout == "42\n",
               (use_res.stdout + use_res.stderr)[-300:])

    # 6. Längsta prefixet vinner.
    prefix = PKG_DIR / "prefix"
    write(prefix / "pa" / "b" / "c.bjo", '(import (std prelude))\n(export who)\n(: who (-> string))\n(defun (who) "pa")\n')
    write(prefix / "pab" / "c.bjo", '(import (std prelude))\n(export who)\n(: who (-> string))\n(defun (who) "pa-b")\n')
    write(prefix / "app.bjo", '(import (std prelude))\n(import (pa b c))\n(defun (main) (println (who)) 0)\n')
    write(prefix / "roots.bjo", '(roots (root (pa) "pa")\n       (root (pa b) "pab"))\n')
    res = compile_with(prefix / "roots.bjo", prefix / "app.bjo")
    ran = subprocess.run(["dotnet", str(prefix / "app.exe")], capture_output=True, text=True) \
        if res.returncode == 0 else None
    check_that("(pa b c) resolves into the (pa b) root",
               ran is not None and ran.stdout == "pa-b\n",
               (res.stdout + res.stderr)[-300:] if ran is None else ran.stdout)

    # 7. En fil som ett mer bestämt paket äger namnet på.
    write(prefix / "shadow.bjo", '(import (std prelude))\n(import "pa/b/c.bjo")\n(defun (main) (println (who)) 0)\n')
    res = compile_with(prefix / "roots.bjo", prefix / "shadow.bjo")
    said = res.stdout + res.stderr
    check_that("a shadowed file is refused", res.returncode != 0, "it compiled")
    check_that("and the message names both packages",
               "(pa)" in said and "(pa b)" in said and "c.bjo" in said,
               said[-300:])

    # 8. En katalog vid sidan av en rot hör inte till den.
    sibling = PKG_DIR / "sibling"
    write(sibling / "src2" / "m.bjo", '(import (std prelude))\n(export m)\n(: m (-> int))\n(defun (m) 1)\n')
    write(sibling / "src" / "main.bjo", '(import (std prelude))\n(import (sib m))\n(defun (main) 0)\n')
    write(sibling / "roots.bjo", '(roots (root (sib) "src"))\n')
    res = compile_with(sibling / "roots.bjo", sibling / "src" / "main.bjo")
    check_that("a root does not claim the directory beside it",
               res.returncode != 0 and "has no m.bjo" in (res.stdout + res.stderr),
               (res.stdout + res.stderr)[-300:])

    # 8b. En rot nådd under en annan stavning av samma katalog (en
    # bindmontering som /home och /var/home; här en symlänk) är samma paket.
    spelled = PKG_DIR / "spelled"
    write(spelled / "real" / "src" / "m.bjo", '(import (std prelude))\n(export m)\n(: m (-> int))\n(defun (m) 1)\n')
    write(spelled / "roots.bjo", '(roots (root (spell) "real/src"))\n')
    link = spelled / "link"
    if not link.is_symlink():
        link.symlink_to(spelled / "real", target_is_directory=True)
    (spelled / "real" / "src" / "m.dll").unlink(missing_ok=True)
    res = compile_with(spelled / "roots.bjo", link / "src" / "m.bjo")
    dll = spelled / "real" / "src" / "m.dll"
    check_that("a root reached by another spelling of its directory is the same package",
               res.returncode == 0 and dll.exists() and b"BjoMod.spell.m" in bjomod_strings(dll),
               (res.stdout + res.stderr)[-300:])

    # 9. Trasiga rotfiler.
    broken = PKG_DIR / "broken"
    write(broken / "src" / "m.bjo", '(import (std prelude))\n(export m)\n(: m (-> int))\n(defun (m) 1)\n')
    write(broken / "app.bjo", '(import (std prelude))\n(defun (main) 0)\n')
    for label, text, wanted in [
        ("a duplicate package name", '(roots (root (a) "src") (root (a) "src"))\n', "given a directory twice"),
        ("a standard-library name", '(roots (root (std) "src"))\n', "part of the standard library"),
        ("a directory that is not there", '(roots (root (a) "nope"))\n', "which is not a directory"),
    ]:
        roots = write(broken / f"{wanted.split()[0]}.roots.bjo", text)
        res = compile_with(roots, broken / "app.bjo")
        check_that(f"{label} in a roots file is refused",
                   res.returncode != 0 and wanted in (res.stdout + res.stderr),
                   (res.stdout + res.stderr)[-200:])

    # 10. Rotfilen är en indata i byggposten.
    _, base = built["a"]
    record = (base / "app.bjobuild")
    check_that("a build with --roots records the roots file",
               record.exists() and any(line.startswith("roots ") for line in record.read_text().splitlines()),
               record.read_text()[:200] if record.exists() else "no build record")

    # 11. Ett bortplockat beroende som metadatan namnger.
    gone = PKG_DIR / "gone"
    write(gone / "src" / "leaf.bjo", '(import (std prelude))\n(export leaf)\n(: leaf (-> int))\n(defun (leaf) 7)\n')
    write(gone / "src" / "mid.bjo", '(import (std prelude))\n(import (gone leaf))\n(export mid)\n(: mid (-> int))\n(defun (mid) (leaf))\n')
    write(gone / "app.bjo", '(import (std prelude))\n(import (gone mid))\n(defun (main) (println (int->string (mid))) 0)\n')
    write(gone / "roots.bjo", '(roots (root (gone) "src"))\n')
    first = compile_with(gone / "roots.bjo", gone / "app.bjo")

    if first.returncode == 0:
        # Bara `mid.dll` blir kvar: källan till båda är borta, så ingenting kan
        # byggas om, och det som läses är metadatans egen dependency.
        for leftover in ("leaf.bjo", "leaf.dll", "mid.bjo"):
            (gone / "src" / leftover).unlink()
        for leftover in ("app.exe", "app.bjobuild"):
            (gone / leftover).unlink(missing_ok=True)

        res = compile_with(gone / "roots.bjo", gone / "app.bjo")
        said = res.stdout + res.stderr
        check_that("a recorded dependency that is gone is an error", res.returncode != 0, "it compiled")
        check_that("and the error names the library and the dependency",
                   "mid.dll" in said and "(gone leaf)" in said,
                   said[-300:])
    else:
        check_that("a recorded dependency that is gone is an error", False,
                   f"the fixture did not build: {(first.stdout + first.stderr)[-300:]}")

    # 13. En katalog vars namn börjar med `_` håller det katalogen den står i
    # behåller för sig själv: importerbart under `src/`, och från projektets
    # `tests/` och `benches/`, men inte från något annat.
    private = PKG_DIR / "private"
    db = '(import (std prelude))\n(export lookup)\n(: lookup (-> int string))\n(defun (lookup id) (str "item " (int->string id)))\n'
    using = '(import (std prelude))\n(import (vis _lib db))\n(defun (main) (println (lookup 1)) 0)\n'
    write(private / "vis" / "src" / "_lib" / "db.bjo", db)
    write(private / "vis" / "src" / "web" / "routes.bjo",
          '(import (std prelude))\n(import (vis _lib db))\n(export route)\n(: route (-> string))\n(defun (route) (lookup 7))\n')
    write(private / "other" / "src" / "app.bjo",
          '(import (std prelude))\n(import (vis web routes))\n(defun (main) (println (route)) 0)\n')
    write(private / "roots.bjo", '(roots (root (vis) "vis/src") (root (other) "other/src"))\n')
    roots = private / "roots.bjo"

    for label, where, allowed, wanted in [
        ("a module beside the _ directory may import it", "vis/src/web/routes.bjo", True, ""),
        ("the project's tests may", "vis/tests/db-test.bjo", True, ""),
        ("the project's benches may", "vis/benches/db-bench.bjo", True, ""),
        ("another directory of the project may not", "vis/tools/peek.bjo", False,
         "'db.bjo' is in src/_lib/, so only modules under src/ may import it, and tools/peek.bjo is not one of them"),
        ("another package may not", "other/src/sneaky.bjo", False,
         "'db.bjo' is internal to the package (vis): it is in src/_lib/"),
    ]:
        source = private / where
        if not source.exists():
            write(source, using)
        res = compile_with(roots, source, "--check")
        said = res.stdout + res.stderr
        if allowed:
            check_that(label, res.returncode == 0, said[-300:])
        else:
            check_that(label, res.returncode != 0 and wanted in said and ":2" in said, said[-400:])

    # En `_`-katalog ovanför ett pakets rot är inte paketets: ett paket i
    # `deps/_vendor/` importeras som vilket annat, och dess egen `_lib` är
    # fortfarande dess egen.
    write(private / "deps" / "_vendor" / "vend" / "src" / "core.bjo",
          '(import (std prelude))\n(export vended)\n(: vended (-> int))\n(defun (vended) 3)\n')
    write(private / "deps" / "_vendor" / "vend" / "src" / "_lib" / "inner.bjo",
          '(import (std prelude))\n(export inner)\n(: inner (-> int))\n(defun (inner) 4)\n')
    write(private / "vendroots.bjo",
          '(roots (root (vis) "vis/src") (root (vend) "deps/_vendor/vend/src"))\n')
    write(private / "vis" / "src" / "vended.bjo",
          '(import (std prelude))\n(import (vend core))\n(defun (main) (println (int->string (vended))) 0)\n')
    write(private / "vis" / "src" / "vendinner.bjo",
          '(import (std prelude))\n(import (vend _lib inner))\n(defun (main) (println (int->string (inner))) 0)\n')
    res = compile_with(private / "vendroots.bjo", private / "vis" / "src" / "vended.bjo", "--check")
    check_that("a package under a _ directory of somebody else's is imported as any other",
               res.returncode == 0, (res.stdout + res.stderr)[-300:])
    res = compile_with(private / "vendroots.bjo", private / "vis" / "src" / "vendinner.bjo", "--check")
    check_that("and its own _lib is still its own",
               res.returncode != 0 and "internal to the package (vend)" in (res.stdout + res.stderr),
               (res.stdout + res.stderr)[-300:])

    # Det som en annan pakets offentliga modul använder av `_lib` är länkat,
    # inte importerat, och får vara det.
    res = compile_with(roots, private / "other" / "src" / "app.bjo")
    ran = subprocess.run(["dotnet", str(private / "other" / "src" / "app.exe")], capture_output=True, text=True) \
        if res.returncode == 0 else None
    check_that("a public module that uses its package's _lib links from another package",
               ran is not None and ran.stdout == "item 7\n",
               (res.stdout + res.stderr)[-300:] if ran is None else ran.stdout + ran.stderr)

    return "packages", p_total, p_failed, p_failures


def run_cutoff_rules(check_that, say):
    """Tidig avbrytning: en modul vars importer byggdes om med samma gränssnitt
    som den byggdes mot är aktuell. Det som inte får gå förlorat är det en
    importör ser utan att det står i metadatan — ett nyckelordsstandardvärde
    som C# kopierar in i anropen, och ett makro som kör kod medan importören
    kompileras.

    base ← mid ← top, och helper ← mac ← user där mac är ett makro som anropar
    helper. Ett eget träd, så att `--build-graph` på grafträdet inte når det.
    """
    CUT_DIR = (LOG_DIR / "cutoff").resolve()
    CUT_DIR.mkdir(parents=True, exist_ok=True)
    sources = {
        "base": '(export twice scaled)\n(: twice (-> int int))\n(defun (twice x) (* 2 x))\n'
                '(: scaled (-> int (#:by int) int))\n(defun (scaled n #:by 2) (* n by))\n',
        "mid": '(import "base.bjo")\n(export six)\n(: six (-> int))\n(defun (six) (scaled 3))\n',
        "top": '(import "mid.bjo")\n(export seven)\n(: seven (-> int))\n(defun (seven) (+ (six) 1))\n',
        "helper": '(export base-answer)\n(: base-answer (-> int))\n(defun (base-answer) 42)\n',
        "mac": '(import (std syntax-match))\n(import "helper.bjo")\n'
               '(def/macro (answer form inject compare)\n'
               '  (syntax-match form ((_) (SInt (int->string (base-answer))))))\n',
        "user": '(import "mac.bjo")\n(export val)\n(: val (-> int))\n(defun (val) (answer))\n',
    }
    for name, text in sources.items():
        (CUT_DIR / f"{name}.bjo").write_text(text)
    app = CUT_DIR / "app.bjo"
    app.write_text('(import "top.bjo")\n(import "user.bjo")\n'
                   '(defun (main args) (println (int->string (seven))) (println (int->string (val))) 0)\n')

    def graph():
        return subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph",
                               *[str(CUT_DIR / f"{n}.bjo") for n in sources]],
                              capture_output=True, text=True)

    def built_here(res):
        return sorted(Path(line.split(": ", 1)[1]).stem
                      for line in res.stdout.splitlines()
                      if line.startswith("Built library: ")
                      and str(CUT_DIR) in str(Path(line.split(": ", 1)[1]).resolve()))

    def edit(name, old, new):
        time.sleep(0.01)
        path = CUT_DIR / f"{name}.bjo"
        text = path.read_text()
        assert old in text
        path.write_text(text.replace(old, new))

    def runs():
        compiled = subprocess.run(["dotnet", str(COMPILER_DLL), str(app)], capture_output=True, text=True)
        if compiled.returncode != 0:
            return say(compiled)
        return subprocess.run(["dotnet", str(app.with_suffix(".exe"))], capture_output=True, text=True).stdout

    first = graph()
    check_that("cutoff: a tree builds", first.returncode == 0 and built_here(first) == sorted(sources), say(first))

    edit("base", "(* 2 x)", "(+ x x)")
    body = graph()
    check_that("cutoff: a body edit rebuilds nothing above it", built_here(body) == ["base"], say(body))

    # C# kopierar standardvärdet in i mid, så mid måste byggas om, och top
    # länkar base och läste dess metadata.
    edit("base", "#:by 2)", "#:by 3)")
    default = graph()
    check_that("cutoff: a changed keyword default rebuilds what calls it, two levels up",
               built_here(default) == ["base", "mid", "top"], say(default))
    check_that("cutoff: and the program sees the new default", runs() == "10\n42\n")

    # mac:s makro anropar helper medan user kompileras. mac byggs inte om,
    # men user måste.
    edit("helper", "42", "43")
    macro = graph()
    check_that("cutoff: a body a macro runs rebuilds what uses the macro",
               built_here(macro) == ["helper", "user"], say(macro))
    check_that("cutoff: and the program sees the new expansion", runs() == "10\n43\n")

    # Utan sin byggpost bedöms mid efter tidsstämplar, som förr.
    (CUT_DIR / "mid.bjobuild").unlink()
    edit("base", "(+ x x)", "(* x 2)")
    unrecorded = graph()
    check_that("cutoff: a module with no build record is judged by timestamps",
               built_here(unrecorded) == ["base", "mid"], say(unrecorded))

    remove_artifacts(app, extra=(".bjobuild",))


def run_graph_tests():
    """`--build-graph`: att ordningen kommer ur importerna, att bara det som är
    inaktuellt byggs, att ett fel stoppar det som står ovanför och inget annat,
    och att det som byggs är samma sak som en ensam kompilering ger.

    Ett eget litet träd under `.test-logs`, så att inget annat i sviten rör det:
    a ← b ← c, och d för sig själv. Alla får preluden underförstått, så grafen
    når också in i standardbiblioteket — som redan är byggt och ska förbli
    orört.
    """
    GRAPH_DIR = (LOG_DIR / "graph").resolve()
    g_total, g_failed = 0, 0
    g_failures = []

    def check_that(label, ok, detail=""):
        nonlocal g_total, g_failed
        g_total += 1
        if not ok:
            g_failed += 1
            g_failures.append(f"{label}: {detail}" if detail else label)

    GRAPH_DIR.mkdir(parents=True, exist_ok=True)
    sources = {
        "a": '(export one)\n(: one (-> int))\n(defun (one) 1)\n',
        "b": '(import "a.bjo")\n(export two)\n(: two (-> int))\n(defun (two) (+ (one) 1))\n',
        "c": '(import "b.bjo")\n(export three)\n(: three (-> int))\n(defun (three) (+ (two) 1))\n',
        "d": '(export four)\n(: four (-> int))\n(defun (four) 4)\n',
    }
    for name, text in sources.items():
        (GRAPH_DIR / f"{name}.bjo").write_text(text)

    def graph(*extra):
        return subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", *extra, str(GRAPH_DIR)],
                              capture_output=True, text=True)

    def built(res):
        """Namnen på det trädets moduler som byggdes, i den ordning de blev klara."""
        return [Path(line.split(": ", 1)[1]).stem
                for line in res.stdout.splitlines()
                if line.startswith("Built library: ") and str(GRAPH_DIR) in str(Path(line.split(": ", 1)[1]).resolve())]

    def say(res):
        return (res.stdout + res.stderr)[-400:]

    first = graph()
    order = built(first)
    check_that("a graph builds everything in it", first.returncode == 0 and sorted(order) == ["a", "b", "c", "d"],
               say(first))
    check_that("and in an order its imports allow",
               all(x in order for x in "abc") and order.index("a") < order.index("b") < order.index("c"),
               f"built in the order {order}")
    check_that("and leaves the standard library alone",
               "lib/std" not in "".join(l for l in first.stdout.splitlines() if l.startswith("Built")),
               say(first))

    again = graph()
    check_that("a graph with nothing changed builds nothing", again.returncode == 0 and built(again) == [],
               say(again))

    planned = graph("--dry-run")
    check_that("and a dry run says so", planned.returncode == 0 and "Would build" not in planned.stdout,
               say(planned))

    # En ändring i en kropp bygger om modulen och inget annat: det som
    # importerar den byggdes mot samma gränssnitt.
    time.sleep(0.01)
    a_body = sources["a"].replace("(defun (one) 1)", "(defun (one) 10)")
    (GRAPH_DIR / "a.bjo").write_text(a_body)
    edited = graph()
    check_that("an edit to a body rebuilds that module and nothing else",
               edited.returncode == 0 and built(edited) == ["a"], say(edited))

    # En ändring i gränssnittet når allt ovanför, och inget vid sidan om.
    time.sleep(0.01)
    (GRAPH_DIR / "a.bjo").write_text(a_body + '(export zero)\n(: zero (-> int))\n(defun (zero) 0)\n')
    widened = graph()
    check_that("an edit to an interface rebuilds what imports it, and nothing else",
               widened.returncode == 0 and sorted(built(widened)) == ["a", "b", "c"], say(widened))

    quiet = graph("--quiet")
    check_that("a quiet graph with nothing to do says nothing",
               quiet.returncode == 0 and quiet.stdout.strip() == "" and "Graph:" not in quiet.stderr, say(quiet))

    # `--deps-only` bygger det en fil importerar och inte filen: det `bjo`
    # gör före ett programs ingång, som sedan kompileras som program.
    time.sleep(0.01)
    (GRAPH_DIR / "a.bjo").write_text(a_body + '(export minus)\n(: minus (-> int))\n(defun (minus) -1)\n')
    below = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", "--deps-only", str(GRAPH_DIR / "c.bjo")],
                           capture_output=True, text=True)
    check_that("--deps-only builds what a file imports, and not the file",
               below.returncode == 0 and sorted(built(below)) == ["a", "b"], say(below))
    graph()

    # Det som byggdes länkar, och med det nya värdet.
    app = GRAPH_DIR / "app.bjo"
    app.write_text('(import "c.bjo")\n(defun (main args) (println (int->string (three))) 0)\n')
    compiled = subprocess.run(["dotnet", str(COMPILER_DLL), str(app)], capture_output=True, text=True)
    ran = subprocess.run(["dotnet", str(app.with_suffix(".exe"))], capture_output=True, text=True) \
        if compiled.returncode == 0 else None
    check_that("a program linking what the graph built runs, with the edit in it",
               ran is not None and ran.stdout == "12\n",
               ran.stdout if ran else say(compiled))
    remove_artifacts(app, extra=(".bjobuild",))
    app.unlink()

    # En arbetare bygger samma byte som en ensam kompilering.
    from_graph = (GRAPH_DIR / "b.dll").read_bytes()
    alone = subprocess.run(["dotnet", str(COMPILER_DLL), "--lib", str(GRAPH_DIR / "b.bjo")], capture_output=True, text=True)
    check_that("a module built by the graph is the same bytes as one compiled alone",
               alone.returncode == 0 and (GRAPH_DIR / "b.dll").read_bytes() == from_graph, say(alone))

    # Ett fel: det som importerar den felaktiga hoppas över, d byggs inte om.
    time.sleep(0.01)
    (GRAPH_DIR / "a.bjo").write_text(sources["a"].replace("(defun (one) 1)", '(defun (one) "not an int")'))
    broken = graph()
    check_that("a module that does not compile fails the graph", broken.returncode != 0, "it exited 0")
    check_that("and says which, with what the compiler said",
               "Failed to build" in broken.stdout and "a.bjo" in broken.stdout and "has the wrong type" in broken.stdout,
               say(broken))
    skipped = [l for l in broken.stdout.splitlines() if l.startswith("Skipped:")]
    check_that("and skips what imports it, naming the cause",
               len(skipped) == 2 and all("a.bjo" in l for l in skipped)
               and any("b.dll" in l for l in skipped) and any("c.dll" in l for l in skipped),
               "\n".join(skipped) or say(broken))
    check_that("and leaves what does not import it alone", "d" not in built(broken), say(broken))

    # En cykel: ingenting kan byggas först, och det sägs som en kedja.
    (GRAPH_DIR / "a.bjo").write_text('(import "c.bjo")\n' + sources["a"])
    cyclic = graph()
    check_that("an import cycle is refused", cyclic.returncode != 0 and built(cyclic) == [], say(cyclic))
    check_that("and named as a chain",
               "import each other" in cyclic.stdout and all(f"{n}.bjo" in cyclic.stdout for n in "abc"),
               say(cyclic))

    return "graph", g_total, g_failed, g_failures


def run_cutoff_tests():
    """`run_cutoff_rules` som en egen fas. Dess träd är skilt från grafträdet,
    så de två körs samtidigt. Räknas in i grafbyggenas summa."""
    c_total, c_failed = 0, 0
    c_failures = []

    def check_that(label, ok, detail=""):
        nonlocal c_total, c_failed
        c_total += 1
        if not ok:
            c_failed += 1
            c_failures.append(f"{label}: {detail}" if detail else label)

    def say(res):
        return (res.stdout + res.stderr)[-400:]

    run_cutoff_rules(check_that, say)
    return "cutoff", c_total, c_failed, c_failures


# --- Error tests ---
# Must be rejected, by Bjolang, and for the reason the file states.

def judge_error_test(bjo_file, entry):
    if entry["status"] == 0:
        return "FAIL", "compiled successfully, but was expected to be rejected"

    # Ett program som bara C#-kompilatorn avvisar har Bjolang släppt
    # igenom: felet gäller kod som användaren aldrig skrev.
    if re.search(r'\berror CS\d+', entry["output"]):
        return "FAIL", "rejected by the C# compiler, not by Bjolang"

    # `EXPECT-ERROR` säger inte bara att filen ska avvisas utan varför.
    # En fil som avvisas av något annat skäl än det angivna är ett
    # felmeddelande som slutat gälla, inte ett test som går igenom.
    for line in bjo_file.read_text().splitlines():
        match = re.match(r'^\s*;;\s*EXPECT-ERROR:\s*(.*)', line)
        if match:
            expected = match.group(1).strip()
            if expected and expected not in entry["output"]:
                return "FAIL", f"rejected, but not for the stated reason. Expected to find: {expected}"

        # `EXPECT-NO-ERROR` säger vad avvisandet *inte* får skylla på. En
        # deklaration som inte gick att kontrollera binder en platshållare,
        # och det som anropar den ska därför tiga — ett kaskadfel är det
        # första felet berättat en gång till, per anropare.
        match = re.match(r'^\s*;;\s*EXPECT-NO-ERROR:\s*(.*)', line)
        if match:
            unwanted = match.group(1).strip()
            if unwanted and unwanted in entry["output"]:
                return "FAIL", f"rejected, but also reported what it should have suppressed: {unwanted}"

    return "PASS", ""


def run_error_tests():
    rejected = batch_compile_parallel(chunk(error_files, MAX_JOBS), tag="errors")
    total, failed, failures = 0, 0, []
    for bjo_file in error_files:
        entry = result_for(rejected, bjo_file)
        remove_artifacts(bjo_file)
        verdict, reason = judge_error_test(bjo_file, entry)
        total += 1
        if verdict != "PASS":
            failed += 1
            failures.append(f"{bjo_file.name}: {reason}")
    return "errors", total, failed, failures

# --- Warning tests ---
# Must compile, and say what the file states.

def judge_warning_test(bjo_file, entry):
    if entry["status"] != 0:
        return "FAIL", "was expected to compile, and did not"

    for line in bjo_file.read_text().splitlines():
        match = re.match(r'^\s*;;\s*EXPECT-WARNING:\s*(.*)', line)
        if match:
            expected = match.group(1).strip()
            if expected and expected not in entry["output"]:
                return "FAIL", f"compiled, but said nothing about it. Expected to find: {expected}"

        match = re.match(r'^\s*;;\s*EXPECT-NO-WARNING:\s*(.*)', line)
        if match:
            unwanted = match.group(1).strip()
            if unwanted and unwanted in entry["output"]:
                return "FAIL", f"warned where it should have kept quiet: {unwanted}"

    return "PASS", ""


def run_warning_tests():
    # In chunks, as the error tests are, so that the files compile in parallel.
    warned = batch_compile_parallel(chunk(warning_files, MAX_JOBS), tag="warnings")
    total, failed, failures = 0, 0, []
    for bjo_file in warning_files:
        entry = result_for(warned, bjo_file)
        remove_artifacts(bjo_file)
        verdict, reason = judge_warning_test(bjo_file, entry)
        total += 1
        if verdict != "PASS":
            failed += 1
            failures.append(f"{bjo_file.name}: {reason}")
    return "warnings", total, failed, failures

# --- Raises tests ---
# Compiled with --raises, and the report says what the file states. Spaces
# are compared as one, since the report pads its columns.

def squash(text):
    return re.sub(r'[ \t]+', ' ', text)

def judge_raises_test(bjo_file, status, output):
    if status != 0:
        return f"was expected to compile, and did not:\n{output[-1500:]}"
    report = squash(output)
    for line in bjo_file.read_text().splitlines():
        match = re.match(r'^\s*;;\s*EXPECT-RAISES:\s*(.*)', line)
        if match and squash(match.group(1).strip()) not in report:
            return f"the report does not have: {match.group(1).strip()}\n{output[-1500:]}"
        match = re.match(r'^\s*;;\s*EXPECT-NO-RAISES:\s*(.*)', line)
        if match and squash(match.group(1).strip()) in report:
            return f"the report has what it should not: {match.group(1).strip()}"
    return None

def run_raises_tests():
    def one(bjo_file):
        res = subprocess.run(["dotnet", str(COMPILER_DLL), "--raises", str(bjo_file)],
                             capture_output=True, text=True)
        return bjo_file, judge_raises_test(bjo_file, res.returncode, res.stdout + res.stderr)

    total, failed, failures = 0, 0, []
    with ThreadPoolExecutor(max_workers=MAX_JOBS) as executor:
        for bjo_file, reason in executor.map(one, raises_files):
            total += 1
            if reason:
                failed += 1
                failures.append(f"{bjo_file.name}: {reason}")
    return "raises", total, failed, failures

# --- Phase Runners ---
def run_codegen_tests():
    """Läser den genererade C#-koden.

    `--emit-cs-beside` lägger den bredvid indatafilen som `<namn>.out.cs`, en per fil,
    vilket är vad som gör att de kan byggas i en batch: förut skrev varje
    kompilering `out.cs` i arbetskatalogen, så de fick köras en i taget i var
    sin katalog.
    """
    c_total, c_failed = 0, 0
    c_failures = []

    files = codegen_files
    if not files:
        return "codegen", c_total, c_failed, c_failures

    # Varje fil skriver sin egen `.out.cs`, så klungorna kan köras samtidigt
    # utan att skriva över varandras utdata.
    emitted = batch_compile_parallel(chunk(files, MAX_JOBS), lib=True, debug=True, tag="codegen")

    for bjo_file in files:
        cs_name = bjo_file.stem
        c_total += 1
        entry = result_for(emitted, bjo_file)

        out_cs = bjo_file.with_suffix(".out.cs")
        out_cs_content = out_cs.read_text() if out_cs.exists() else ""
        # The `[assembly: ...]` lines hold the module's metadata: serialized
        # Bjolang, published bodies among it, on one line. They are not the
        # generated code, and a pattern must not match in them.
        out_cs_content = "\n".join(
            line for line in out_cs_content.splitlines() if not line.startswith("[assembly:"))
        remove_artifacts(bjo_file, extra=(".out.cs",))

        if entry["status"] != 0:
            c_failed += 1
            c_failures.append(f"{cs_name}.bjo: did not compile")
            continue
        # A compiler that writes no C# is checked only for compiling.
        if not EMITS_CS:
            continue

        cs_missing = None
        cs_present = None

        for line in bjo_file.read_text().splitlines():
            match1 = re.match(r'^\s*;;\s*EXPECT-CS:\s*(.*)', line)
            if match1:
                pattern = match1.group(1).strip()
                if pattern and not re.search(pattern, out_cs_content, re.MULTILINE):
                    cs_missing = pattern
                    break
            match2 = re.match(r'^\s*;;\s*EXPECT-NO-CS:\s*(.*)', line)
            if match2:
                pattern = match2.group(1).strip()
                if pattern and re.search(pattern, out_cs_content, re.MULTILINE):
                    cs_present = pattern
                    break

        if cs_missing:
            c_failed += 1
            c_failures.append(f"{cs_name}.bjo: the generated C# has no match for: {cs_missing}")
        elif cs_present:
            c_failed += 1
            c_failures.append(f"{cs_name}.bjo: the generated C# matches what it must not: {cs_present}")

    return "codegen", c_total, c_failed, c_failures

def run_repl_tests():
    REPL_DIR = Path("TestFiles/repl")
    r_total, r_failed = 0, 0
    r_failures = []
    
    files = list(REPL_DIR.glob("*.in")) if REPL_DIR.exists() else []

    # Sessionerna delar ingenting, och var och en är mest en kall
    # kompilatorstart, så de körs samtidigt i stället för i följd.
    def run_session(in_file):
        with open(in_file) as stdin:
            return subprocess.run(["dotnet", COMPILER_DLL, "--repl"], stdin=stdin,
                                  stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)

    with ThreadPoolExecutor(max_workers=max(1, min(MAX_JOBS, len(files)))) as pool:
        sessions = list(pool.map(run_session, files))

    if files:
        for in_file, res in zip(files, sessions):
            repl_name = in_file.stem
            r_total += 1
            expected = in_file.with_suffix(".expected")

            # Clean output
            cleaned_lines = []
            for line in res.stdout.splitlines():
                line = re.sub(r'^(bjo> |\.\.\.> )*', '', line)
                # Sessions run at the same time, so one may wait for
                # another's build of a shared import.
                if not re.match(r'^(Building imported module|Waiting for another build of|$)', line):
                    cleaned_lines.append(line)
            out_text = "\n".join(cleaned_lines) + ("\n" if cleaned_lines else "")
            
            if not expected.exists():
                r_failed += 1
                r_failures.append(f"{repl_name}: no recorded transcript")
            else:
                expected_text = expected.read_text()
                if out_text != expected_text:
                    r_failed += 1
                    r_failures.append(f"{repl_name}: the session no longer matches its transcript")
                    diff_file = LOG_DIR / f"repl_{repl_name}.diff"
                    with open(diff_file, "w") as df:
                        df.write("EXPECTED:\n" + expected_text + "\nGOT:\n" + out_text)
                    
    return "repl", r_total, r_failed, r_failures

def run_unit_solver_tests():
    UNITS_DIR = Path("TestFiles/units")
    u_total, u_failed = 0, 0
    u_failures = []

    for script in sorted(UNITS_DIR.glob("*.units")) if UNITS_DIR.exists() else []:
        u_total += 1
        res = subprocess.run(["dotnet", COMPILER_DLL, "--solve-units", str(script)],
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        expected = script.with_suffix(".expected")
        if not expected.exists():
            u_failed += 1
            u_failures.append(f"{script.stem}: no recorded transcript")
        elif res.stdout != expected.read_text():
            u_failed += 1
            u_failures.append(f"{script.stem}: the solver no longer matches its transcript")
            with open(LOG_DIR / f"units_{script.stem}.diff", "w") as df:
                df.write("EXPECTED:\n" + expected.read_text() + "\nGOT:\n" + res.stdout)

    return "units", u_total, u_failed, u_failures

def run_reproducibility():
    # Enstaka kompileringar med flit. Det som mäts är att samma källa ger samma
    # byte, och batchläget emitterar med en annan C#-backend än en ensam
    # kompilering gör — att jämföra över den gränsen vore att mäta något annat.
    # Copies, because the numbered tests build and delete the originals at the
    # same time.
    repro_dir = LOG_DIR / "repro"
    repro_dir.mkdir(exist_ok=True)
    for name in ("006_modules_and_input.bjo", "006_lib.bjo"):
        if Path("TestFiles", name).exists():
            shutil.copy(Path("TestFiles", name), repro_dir / name)
    REPRO_MAIN = repro_dir / "006_modules_and_input.bjo"
    REPRO_DEP = repro_dir / "006_lib"
    rp_failed = 0
    rp_failures = []
    
    if not REPRO_MAIN.exists():
        return "repro", 0, 0, []
        
    def repro_build(env_var, val):
        for ext in (".dll", ".bjoi", ".pdb"):
            REPRO_DEP.with_suffix(ext).unlink(missing_ok=True)
        for ext in (".exe", ".dll", ".bjoi", ".runtimeconfig.json", ".deps.json", ".pdb"):
            REPRO_MAIN.with_suffix(ext).unlink(missing_ok=True)
            
        env = os.environ.copy()
        env[env_var] = val
        res = subprocess.run(["dotnet", COMPILER_DLL, str(REPRO_MAIN)], env=env, capture_output=True, text=True)
        if res.returncode != 0:
            return None
            
        md5s = []
        for f in (REPRO_DEP.with_suffix(".dll"), REPRO_MAIN.with_suffix(".exe")):
            if f.exists():
                with open(f, "rb") as file:
                    md5s.append(hashlib.md5(file.read()).hexdigest())
            else:
                md5s.append("MISSING")
        return " ".join(md5s)

    repro_a = repro_build("BJOLANG_X", "1")
    repro_b = repro_build("BJOLANG_X", "1")
    repro_c = repro_build("BJOLANG_OUT_OF_PROCESS_DEPS", "1")
    
    if repro_a and repro_b and repro_c:
        if repro_a != repro_b:
            rp_failed = 1
            rp_failures.append(f"two identical builds differed: {repro_a} vs {repro_b}")
        if repro_a != repro_c:
            rp_failed = 1
            rp_failures.append(f"in-process {repro_a} vs out-of-process {repro_c} — compilation state has leaked")
    else:
        rp_failed = 1
        rp_failures.append("a reproducibility build did not compile")
        
    for ext in (".dll", ".bjoi", ".pdb"):
        REPRO_DEP.with_suffix(ext).unlink(missing_ok=True)
    for ext in (".exe", ".dll", ".bjoi", ".runtimeconfig.json", ".deps.json", ".pdb"):
        REPRO_MAIN.with_suffix(ext).unlink(missing_ok=True)
        
    return "repro", 0, rp_failed, rp_failures

def run_batch_matches_alone():
    # A batch keeps what it read and checked of the imports for the next file
    # (Pipeline.cacheLoadedModules, Inference.checkModulesKept). Each file must
    # still compile to exactly what it compiles to alone. A file that differs
    # has taken something from a file before it in the batch: run it with
    # BJOLANG_BATCH_NO_CACHE=1 to see whether the caches are the cause.
    # - A sample of the numbered tests that import no file of their own, so
    #   that each compiles from a copy. In a fixed shuffled order, so that a
    #   failure reproduces.
    # - Copies, because the numbered tests build and delete the originals at
    #   the same time.
    work = LOG_DIR / "batch-alone"
    shutil.rmtree(work, ignore_errors=True)
    work.mkdir()

    def standalone(path):
        text = Path(path).read_text()
        return '(import "' not in text and '(include "' not in text and '"../' not in text

    eligible = [f for f in bjo_files if standalone(f)]
    step = max(1, len(eligible) // 36)
    sample = eligible[::step]
    random.Random(7).shuffle(sample)
    copies = []
    for f in sample:
        shutil.copy(f, work / Path(f).name)
        copies.append(work / Path(f).name)

    # The F# compiler's batch emits with Roslyn in process, which does not
    # give a compile alone's bytes, so its C# is compared instead. bjoc's
    # assemblies are compared.
    emit_flags = ["--emit-cs-beside"] if EMITS_CS else []

    def emitted(path):
        if EMITS_CS:
            cs = path.with_suffix(".out.cs")
            return cs.read_text() if cs.exists() else None
        return built_hashes(path)

    def clean(path):
        for ext in (".out.cs", ".exe", ".dll", ".bjoi", ".pdb", ".runtimeconfig.json", ".deps.json", ".bjobuild"):
            path.with_suffix(ext).unlink(missing_ok=True)

    # The batch first: with ten files or more it emits with Roslyn in
    # process, as the test suite's own batches do.
    report = work / "batch.report"
    COMPILER_SLOTS.acquire(1)
    try:
        subprocess.run(["dotnet", str(COMPILER_DLL), "--batch", *emit_flags, "--report", str(report)]
                       + [str(c) for c in copies], capture_output=True, text=True)
    finally:
        COMPILER_SLOTS.release()

    batch_status = {}
    if report.exists():
        for line in report.read_text().splitlines():
            if line.strip():
                entry = json.loads(line)
                batch_status[Path(entry["file"]).name] = entry["status"]
    in_batch = {c.name: emitted(c) for c in copies}
    for c in copies:
        clean(c)

    def alone(path):
        COMPILER_SLOTS.acquire(1)
        try:
            res = subprocess.run(["dotnet", str(COMPILER_DLL), *emit_flags, str(path)],
                                 capture_output=True, text=True)
        finally:
            COMPILER_SLOTS.release()
        return path.name, res.returncode, emitted(path)

    with ThreadPoolExecutor(max_workers=8) as pool:
        alone_results = list(pool.map(alone, copies))

    b_total, b_failed = 0, 0
    b_failures = []
    for name, status, cs in alone_results:
        b_total += 1
        if batch_status.get(name) != status:
            b_failed += 1
            b_failures.append(f"{name}: exit {batch_status.get(name)} in the batch, {status} alone")
        elif in_batch[name] != cs:
            b_failed += 1
            b_failures.append(f"{name}: the batch's {'C#' if EMITS_CS else 'assemblies'} differ from what it compiles to alone")

    return "batchsame", b_total, b_failed, b_failures

def run_server_matches_alone():
    # A compile server (Serve.fs) runs many compiles in one process and keeps
    # the checked imports between them, as a batch does. Each compile must
    # still give what it gives in a process of its own: the same exit code,
    # the same stdout and stderr, and the same assemblies and PDB.
    # - The files compile one after another in one server, so that what one
    #   leaves behind reaches the next. A library and the program that
    #   imports it are among them, and so are error tests.
    # - BJOLANG_SERVE=wait makes every compile go to the server.
    #   BJOLANG_TEST_SERVER gives the test a server of its own, and
    #   BJOLANG_SERVE_IDLE ends it soon after.
    work = LOG_DIR / "server-alone"
    shutil.rmtree(work, ignore_errors=True)
    work.mkdir()

    def standalone(path):
        text = Path(path).read_text()
        return '(import "' not in text and '(include "' not in text and '"../' not in text

    eligible = [f for f in bjo_files if standalone(f)]
    step = max(1, len(eligible) // 12)
    sample = eligible[::step][:12] + [f for f in all_error_files if standalone(f)][::97][:6]
    random.Random(11).shuffle(sample)
    for name in ("006_lib.bjo", "006_modules_and_input.bjo"):
        if Path("TestFiles", name).exists():
            sample.append(Path("TestFiles", name))
    copies = []
    for f in sample:
        shutil.copy(f, work / Path(f).name)
        copies.append(work / Path(f).name)

    outputs = (".exe", ".dll", ".bjoi", ".pdb", ".runtimeconfig.json", ".deps.json", ".bjobuild")

    def clean():
        for c in copies:
            for ext in outputs:
                c.with_suffix(ext).unlink(missing_ok=True)

    def compile_one(env, c):
        COMPILER_SLOTS.acquire(1)
        try:
            res = subprocess.run(["dotnet", str(COMPILER_DLL), str(c)],
                                 env=env, capture_output=True, text=True)
        finally:
            COMPILER_SLOTS.release()
        return (res.returncode, res.stdout, res.stderr, built_hashes(c))

    def compile_all(env):
        results = {}
        for c in copies:
            results[c.name] = compile_one(env, c)
        # The program twice more, each time with its library's and its own
        # outputs gone, so that the library is built with it. The first of
        # these reads the program's imports and the server caches them; the
        # second takes them from the cache. Reading a source's imports once
        # made names, so the second compile named things differently.
        again = [c for c in copies if c.name.startswith("006_")]
        if len(again) == 2:
            main = work / "006_modules_and_input.bjo"
            for round in (1, 2):
                for c in again:
                    for ext in outputs:
                        c.with_suffix(ext).unlink(missing_ok=True)
                results[f"{main.name} (again, {round})"] = compile_one(env, main)
        return results

    clean()
    alone = compile_all(dict(os.environ, BJOLANG_SERVE="0"))
    clean()
    served = compile_all(dict(os.environ, BJOLANG_SERVE="wait", BJOLANG_SERVE_IDLE="5",
                              BJOLANG_TEST_SERVER=str(os.getpid())))
    clean()

    s_total, s_failed = 0, 0
    s_failures = []
    for key in alone:
        s_total += 1
        a, b = alone[key], served.get(key, (None, "", "", {}))
        what = [label for label, x, y in (("exit code", a[0], b[0]), ("stdout", a[1], b[1]),
                                          ("stderr", a[2], b[2]), ("output files", a[3], b[3])) if x != y]
        if what:
            s_failed += 1
            s_failures.append(f"{key}: the server's {', '.join(what)} differ from a compile alone")

    # A library whose recorded dependency is removed between two compiles in
    # one server. The server keeps what it read of the library, and must
    # still resolve the dependency again and report it as missing.
    gone = work / "gone"

    def gone_case(env):
        shutil.rmtree(gone, ignore_errors=True)
        (gone / "src").mkdir(parents=True)
        (gone / "src" / "leaf.bjo").write_text('(import (std prelude))\n(export leaf)\n(: leaf (-> int))\n(defun (leaf) 7)\n')
        (gone / "src" / "mid.bjo").write_text('(import (std prelude))\n(import (gone leaf))\n(export mid)\n(: mid (-> int))\n(defun (mid) (leaf))\n')
        (gone / "app.bjo").write_text('(import (std prelude))\n(import (gone mid))\n(defun (main) (println (int->string (mid))) 0)\n')
        (gone / "roots.bjo").write_text('(roots (root (gone) "src"))\n')
        cmd = ["dotnet", str(COMPILER_DLL), "--roots", str(gone / "roots.bjo"), str(gone / "app.bjo")]
        COMPILER_SLOTS.acquire(1)
        try:
            first = subprocess.run(cmd, env=env, capture_output=True, text=True)
            for leftover in ("src/leaf.bjo", "src/leaf.dll", "src/mid.bjo", "app.exe", "app.bjobuild"):
                (gone / leftover).unlink(missing_ok=True)
            second = subprocess.run(cmd, env=env, capture_output=True, text=True)
        finally:
            COMPILER_SLOTS.release()
        return first.returncode, second.returncode, second.stdout, second.stderr

    alone_gone = gone_case(dict(os.environ, BJOLANG_SERVE="0"))
    served_gone = gone_case(dict(os.environ, BJOLANG_SERVE="wait", BJOLANG_SERVE_IDLE="5",
                                 BJOLANG_TEST_SERVER=str(os.getpid())))
    s_total += 1
    if alone_gone != served_gone or "(gone leaf)" not in served_gone[2]:
        s_failed += 1
        s_failures.append("a dependency removed between two compiles: the server said "
                          f"{(served_gone[2] + served_gone[3])[-300:]!r}, a compile alone said "
                          f"{(alone_gone[2] + alone_gone[3])[-300:]!r}")
    shutil.rmtree(gone, ignore_errors=True)

    return "serversame", s_total, s_failed, s_failures

def run_name_order():
    # A name in the compiler is the id it was interned under (Name.fs), and a
    # map or set keyed by names iterates in id order: the order the process
    # happened to intern them in. No output may depend on that order.
    # BJOLANG_NAME_ORDER=scrambled multiplies every id by an odd constant,
    # which changes the order and nothing else, so each compile here must give
    # the same bytes in both modes:
    # - the libraries under lib/, by a graph build: each assembly, each .bjoi
    #   and what the build said;
    # - the error and warning tests and a sample of the numbered tests, in one
    #   batch: each file's exit code, diagnostics and assemblies.
    # A difference is an output site that iterates names in id order. It
    # should sort them by text (Name.entriesByText, Name.sortByText).
    # - In one directory for both modes: a module's namespace depends on its
    #   directory.
    # - BJOLANG_SERVE=0, so that no server of either mode is shared.
    # - BJOC_GRAPH_WORKERS=1: bjoc builds the graph in one process. bjoc
    #   hands some modules of the copy to the F# compiler, which rebuilds
    #   their imports in place. With worker processes, which modules read an
    #   import before and which after depends on timing.
    work = LOG_DIR / "name-order"
    shutil.rmtree(work, ignore_errors=True)
    outputs = (".exe", ".dll", ".bjoi", ".pdb", ".runtimeconfig.json", ".deps.json", ".bjobuild")
    shutil.copytree("lib", work / "lib",
                     ignore=shutil.ignore_patterns(*["*" + ext for ext in outputs]))
    (work / "tests").mkdir()

    def standalone(path):
        text = Path(path).read_text()
        return '(import "' not in text and '(include "' not in text and '"../' not in text

    eligible = [f for f in bjo_files if standalone(f)]
    sample = eligible[::max(1, len(eligible) // 40)]
    copies = []
    for f in [f for f in all_error_files + all_warning_files if standalone(f)] + sample:
        copy = work / "tests" / Path(f).name
        shutil.copy(f, copy)
        copies.append(copy)
    list_file = work / "tests.files"
    list_file.write_text("\n".join(str(c) for c in copies) + "\n")

    def clean():
        for f in work.rglob("*"):
            if f.is_file() and any(f.name.endswith(ext) for ext in outputs):
                f.unlink()

    def compile_all(mode):
        env = dict(os.environ, BJOLANG_SERVE="0", BJOC_GRAPH_WORKERS="1", BJOLANG_LIB=str((work / "lib").resolve()))
        env.pop("BJOLANG_NAME_ORDER", None)
        if mode:
            env["BJOLANG_NAME_ORDER"] = mode
        clean()
        results = {}
        report = work / "tests.report"
        COMPILER_SLOTS.acquire(1)
        try:
            graph = subprocess.run(["dotnet", str(COMPILER_DLL), "--build-graph", str(work / "lib")],
                                   env=env, capture_output=True, text=True)
            report.unlink(missing_ok=True)
            subprocess.run(["dotnet", str(COMPILER_DLL), "--batch",
                            "--files-from", str(list_file), "--report", str(report)],
                           env=env, capture_output=True, text=True)
        finally:
            COMPILER_SLOTS.release()
        # The graph's workers run in parallel, so its lines are compared as a
        # set, without the ones that say a worker waited for another.
        said = sorted(l for l in (graph.stdout + graph.stderr).splitlines() if not l.startswith("Waiting"))
        results["the graph build's output"] = (graph.returncode, said)
        for f in sorted((work / "lib").rglob("*")):
            if f.suffix in (".dll", ".bjoi"):
                results[str(f.relative_to(work))] = hashlib.md5(f.read_bytes()).hexdigest()
        reported = 0
        if report.exists():
            for line in report.read_text().splitlines():
                if line.strip():
                    entry = json.loads(line)
                    results[Path(entry["file"]).name] = (entry["status"], entry["output"])
                    reported += 1
        for c in copies:
            results[c.name + " assemblies"] = built_hashes(c)
        return results, reported

    normal, normal_reported = compile_all(None)
    scrambled, scrambled_reported = compile_all("scrambled")
    clean()

    total, failed, failures = 0, 0, []
    # A batch that stops early reports the same nothing in both modes, which
    # would compare equal.
    for mode, reported in (("normal", normal_reported), ("scrambled", scrambled_reported)):
        total += 1
        if reported != len(copies):
            failed += 1
            failures.append(f"the batch in {mode} order: reported {reported} of {len(copies)} files")
    for key in sorted(set(normal) | set(scrambled)):
        total += 1
        if normal.get(key) != scrambled.get(key):
            failed += 1
            failures.append(f"{key}: differs when names are interned in another order")
    return "nameorder", total, failed, failures

def run_staleness():
    STALE_DIR = LOG_DIR / "staleness"
    s_total, s_failed = 0, 0
    s_failures = []
    
    STALE_DIR.mkdir(exist_ok=True)
    
    (STALE_DIR / "leaf.bjo").write_text("(export flavour)\n(import (std prelude))\n(: flavour (-> string))\n(defun (flavour) \"banana\")\n")
    (STALE_DIR / "middle.bjo").write_text("(export describe)\n(import (std prelude))\n(import \"leaf.bjo\")\n(: describe (-> string))\n(defun (describe) (string-append \"a \" (flavour)))\n")
    (STALE_DIR / "app.bjo").write_text("(import (std prelude))\n(import \"middle.bjo\")\n(defun (main args) (println (describe)) 0)\n")
    
    def stale_check(label, wanted, got):
        nonlocal s_total, s_failed, s_failures
        s_total += 1
        if got == wanted:
            pass # OK
        else:
            s_failed += 1
            s_failures.append(f"{label}: got '{got}', wanted '{wanted}'")

    res = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
    if res.returncode == 0:
        app_res = subprocess.run(["dotnet", str(STALE_DIR / "app.exe")], capture_output=True, text=True)
        stale_check("a chain of three modules builds", "a banana\n", app_res.stdout)
        
        leaf = (STALE_DIR / "leaf.bjo")
        leaf.write_text(leaf.read_text().replace('"banana"', '"cloudberry"'))
        
        res2 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
        if res2.returncode == 0:
            app_res2 = subprocess.run(["dotnet", str(STALE_DIR / "app.exe")], capture_output=True, text=True)
            stale_check("an edit two modules down reaches the program", "a cloudberry\n", app_res2.stdout)
        else:
            stale_check("an edit two modules down reaches the program", "a cloudberry\n", "it did not compile")
            
        res3 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
        stale_check("a build with nothing changed rebuilds nothing", 0, res3.stdout.count("Building imported module"))

        # A library without its interface file cannot be imported, so it is
        # out of date: the next build rebuilds it, and only it.
        (STALE_DIR / "leaf.bjoi").unlink()
        res4 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "app.bjo")], capture_output=True, text=True)
        stale_check("a library whose interface file is gone is rebuilt", (0, 1, True),
                    (res4.returncode, res4.stdout.count("Building imported module"), (STALE_DIR / "leaf.bjoi").exists()))
    else:
        stale_check("a chain of three modules builds", "a banana\n", "it did not compile")

    # An import written in an included file is a dependency of the module that
    # includes it, so an edit to what it imports reaches the program.
    (STALE_DIR / "incdep.bjo").write_text("(export dep-f)\n(import (std prelude))\n(: dep-f (-> int int))\n(defun (dep-f x) (+ x 1))\n")
    (STALE_DIR / "incpart.bjo").write_text("(import \"incdep.bjo\")\n(: g (-> int int))\n(defun (g x) (dep-f x))\n")
    (STALE_DIR / "inclib.bjo").write_text("(export g)\n(import (std prelude))\n(include \"incpart.bjo\")\n")
    (STALE_DIR / "incapp.bjo").write_text("(import (std prelude))\n(import \"inclib.bjo\")\n(defun (main args) (println (->str (g 1))) 0)\n")

    res = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "incapp.bjo")], capture_output=True, text=True)
    if res.returncode == 0:
        app_res = subprocess.run(["dotnet", str(STALE_DIR / "incapp.exe")], capture_output=True, text=True)
        stale_check("an import in an included file builds", "2\n", app_res.stdout)

        dep = (STALE_DIR / "incdep.bjo")
        dep.write_text(dep.read_text().replace("(+ x 1)", "(+ x 100)"))

        res2 = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "incapp.bjo")], capture_output=True, text=True)
        if res2.returncode == 0:
            app_res2 = subprocess.run(["dotnet", str(STALE_DIR / "incapp.exe")], capture_output=True, text=True)
            stale_check("an edit to what an included file imports reaches the program", "101\n", app_res2.stdout)
        else:
            stale_check("an edit to what an included file imports reaches the program", "101\n", "it did not compile")

        # The library's build record keeps what its source imports, and while
        # no file of it is newer the check reads that instead of the source.
        record = (STALE_DIR / "inclib.bjobuild").read_text()
        stale_check("a build record keeps the imports of an included file", True,
                    'fact-import (import "incdep.bjo")' in record or record)

        def edit_dep_and_run(old, new):
            dep.write_text(dep.read_text().replace(old, new))
            built = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "incapp.bjo")], capture_output=True, text=True)
            if built.returncode != 0:
                return "it did not compile"
            return subprocess.run(["dotnet", str(STALE_DIR / "incapp.exe")], capture_output=True, text=True).stdout

        stale_check("an edit reaches the program through the recorded imports", "1001\n",
                    edit_dep_and_run("(+ x 100)", "(+ x 1000)"))

        # A record written before records kept them: the source is read.
        lines = (STALE_DIR / "inclib.bjobuild").read_text().split("\n")
        (STALE_DIR / "inclib.bjobuild").write_text(
            "\n".join(l for l in lines if l != "facts" and not l.startswith("fact-")))
        stale_check("an edit reaches the program past a record without them", "10001\n",
                    edit_dep_and_run("(+ x 1000)", "(+ x 10000)"))
    else:
        stale_check("an import in an included file builds", "2\n", "it did not compile")

    # The file of an (include-bytes ...) is a source of the module that
    # reads it, so a change to the data rebuilds that module.
    (STALE_DIR / "data.bin").write_bytes(bytes([7]))
    (STALE_DIR / "binlib.bjo").write_text("(export data)\n(import (std prelude))\n(: (RoSpan byte))\n(def data (include-bytes \"data.bin\"))\n")
    (STALE_DIR / "binapp.bjo").write_text("(import (std prelude))\n(import \"binlib.bjo\")\n(defun (main args) (println (->str (cast int (ro-span-ref data 0)))) 0)\n")

    def build_binapp():
        built = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "binapp.bjo")], capture_output=True, text=True)
        if built.returncode != 0:
            return "it did not compile"
        return subprocess.run(["dotnet", str(STALE_DIR / "binapp.exe")], capture_output=True, text=True).stdout

    stale_check("a module of include-bytes builds", "7\n", build_binapp())
    (STALE_DIR / "data.bin").write_bytes(bytes([42]))
    stale_check("a change to an include-bytes file reaches the program", "42\n", build_binapp())

    # A module edited while a REPL session uses it: the session reloads, so
    # an earlier entry's function calls the new code, and a name the edit
    # added to the export list is bound.
    reload_mod = (STALE_DIR / "reloaded.bjo").resolve()
    reload_mod.write_text("(export val)\n(: val (-> int int))\n(defun (val x) (+ x 1))\n")
    session = subprocess.Popen(["dotnet", COMPILER_DLL, "--repl"], stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)

    def repl_until(marker):
        seen = []
        for line in session.stdout:
            seen.append(line)
            if marker in line:
                break
        return "".join(seen)

    session.stdin.write(f'(import "{reload_mod}")\n(: g (-> int int))\n(defun (g x) (* 2 (val x)))\n(g 1)\n"sync-one"\n')
    session.stdin.flush()
    before = repl_until("sync-one")
    stale_check("a REPL session runs an imported module", True, "4\n" in before or before)

    reload_mod.write_text("(export val val2)\n(: val (-> int int))\n(defun (val x) (+ x 100))\n(: val2 (-> int int))\n(defun (val2 x) x)\n")
    session.stdin.write("(g 1)\n(val2 7)\n")
    session.stdin.close()
    after = session.stdout.read()
    session.wait()
    stale_check("a module edited during a REPL session is reloaded", True,
                "changed: reloading the session" in after and "202\n" in after and "7\n" in after
                or after)

    # Several stale imports are built in worker processes, at the same time
    # (see `Pipeline.buildImportsFirst`); a single one is built in the
    # compiler's own process. The timing report names the in-process builds.
    for name, value in (("pa", 1), ("pb", 2), ("pc", 3)):
        (STALE_DIR / f"{name}.bjo").write_text(
            f"(export {name})\n(import (std prelude))\n(: {name} (-> int))\n(defun ({name}) {value})\n")
    (STALE_DIR / "psum.bjo").write_text(
        "(export psum)\n(import (std prelude))\n(import \"pa.bjo\")\n(import \"pb.bjo\")\n(import \"pc.bjo\")\n"
        "(: psum (-> int))\n(defun (psum) (+ (pa) (+ (pb) (pc))))\n")
    (STALE_DIR / "papp.bjo").write_text(
        "(import (std prelude))\n(import \"psum.bjo\")\n(defun (main args) (println (->str (psum))) 0)\n")

    def build_papp(extra_env=None):
        env = dict(os.environ, BJOLANG_TIMING="1", **(extra_env or {}))
        built = subprocess.run(["dotnet", COMPILER_DLL, str(STALE_DIR / "papp.bjo")],
                               capture_output=True, text=True, env=env)
        ran = ""
        if built.returncode == 0:
            ran = subprocess.run(["dotnet", str(STALE_DIR / "papp.exe")], capture_output=True, text=True).stdout
        return built, ran

    def set_values(values):
        for name, value in values.items():
            f = STALE_DIR / f"{name}.bjo"
            f.write_text(re.sub(r"\(defun \((\w+)\) -?\d+\)", rf"(defun (\1) {value})", f.read_text()))

    built, ran = build_papp()
    stale_check("a module of four stale imports builds", "6\n", ran or built.stdout)

    set_values({"pa": 10, "pb": 20, "pc": 30})
    built, ran = build_papp()
    stale_check("several stale imports are built in worker processes", ("60\n", 3, False),
                (ran or built.stdout, built.stdout.count("Building imported module"),
                 "dependency build (in process)" in built.stderr))

    set_values({"pa": 100})
    built, ran = build_papp()
    stale_check("a single stale import is built in the compiler's process", ("150\n", True),
                (ran or built.stdout, "dependency build (in process)" in built.stderr))

    set_values({"pb": 200, "pc": 300})
    built, ran = build_papp({"BJOLANG_SERIAL_DEPS": "1"})
    stale_check("BJOLANG_SERIAL_DEPS builds the stale imports in the compiler's process", ("600\n", True),
                (ran or built.stdout, "dependency build (in process)" in built.stderr))

    # One of several stale imports does not compile. The workers say nothing
    # about it, and the compiler's own build of it reports the error.
    set_values({"pa": 1000})
    pc = STALE_DIR / "pc.bjo"
    pc.write_text(pc.read_text().replace("(defun (pc) 300)", "(defun (pc) \"three\")"))
    built, _ = build_papp()
    stale_check("an error in one of several stale imports names its file", (True, True),
                (built.returncode != 0, "pc.bjo:" in built.stdout or built.stdout))

    return "staleness", s_total, s_failed, s_failures

def run_check_tests():
    # `--check` kör frontenden och stannar. Det som mäts är de två sakerna som
    # skiljer den från ett bygge: att den inte lämnar någon artefakt efter sig,
    # och att den säger exakt samma sak om ett trasigt program som ett bygge
    # gör — en check som rapporterar annorlunda vore en andra sanning om
    # programmet.
    # Copies, because the numbered tests and the error tests build and delete
    # the originals at the same time.
    check_dir = LOG_DIR / "check"
    check_dir.mkdir(exist_ok=True)
    for source in (Path("TestFiles/000_simple.bjo"), Path("TestFiles/errors/multi_type_errors.bjo")):
        if source.exists():
            shutil.copy(source, check_dir / source.name)
    GOOD = check_dir / "000_simple.bjo"
    BAD = check_dir / "multi_type_errors.bjo"
    c_total, c_failed = 0, 0
    c_failures = []

    def check_that(label, condition, detail=""):
        nonlocal c_total, c_failed
        c_total += 1
        if not condition:
            c_failed += 1
            c_failures.append(f"{label}{': ' + detail if detail else ''}")

    if GOOD.exists():
        for ext in (".exe", ".dll", ".runtimeconfig.json", ".deps.json", ".pdb"):
            GOOD.with_suffix(ext).unlink(missing_ok=True)

        res = subprocess.run(["dotnet", COMPILER_DLL, "--check", str(GOOD)], capture_output=True, text=True)
        check_that("a good file checks clean", res.returncode == 0, f"exit {res.returncode}")

        produced = [ext for ext in (".exe", ".dll") if GOOD.with_suffix(ext).exists()]
        check_that("a check writes no assembly", not produced, ", ".join(produced))

        for ext in (".exe", ".dll", ".runtimeconfig.json", ".deps.json", ".pdb"):
            GOOD.with_suffix(ext).unlink(missing_ok=True)

    if BAD.exists():
        checked = subprocess.run(["dotnet", COMPILER_DLL, "--check", str(BAD)], capture_output=True, text=True)
        built = subprocess.run(["dotnet", COMPILER_DLL, str(BAD)], capture_output=True, text=True)
        remove_artifacts(BAD)

        check_that("a bad file is rejected by --check", checked.returncode != 0)

        # Varje rad som är ett felmeddelande, i den ordning de kom. Banderoller
        # och "Compilation failed." hör till bygget, inte till diagnostiken.
        def diagnostics(output):
            return [
                line for line in output.splitlines()
                if line.strip() and not line.startswith("===") and not line.startswith("Compiling")
                and not line.startswith("Building imported module") and line != "Compilation failed."
                and not re.match(r'^\d+ errors?\.$', line)
            ]

        check_that(
            "--check says what a build says",
            diagnostics(checked.stdout) == diagnostics(built.stdout),
            "the two reports differ",
        )

    return "check", c_total, c_failed, c_failures

def run_read_conformance():
    """(std read) against the compiler's reader, over the source tree. See
    tools/read_conformance.py."""
    res = subprocess.run([sys.executable, "tools/read_conformance.py"],
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    lines = res.stdout.splitlines()
    summary = [l for l in lines if l.endswith("files read the same.")]
    if not summary:
        return "read", 1, 1, ["tools/read_conformance.py did not finish:"] + lines[-20:]
    same, total = (int(w) for w in summary[-1].split()[0:3:2])
    failures = [l.strip() for l in lines if l.startswith("DIFFERS: ")]
    return "read", total, total - same, failures

def run_signal_tests():
    # How a program ends when it is signalled, or fails while fibers still run.
    # `TestFiles/signals/exit.bjo` has a mode for each case. It writes "ready"
    # to standard error, which is not buffered, before it waits, and each
    # signal is sent after a "ready". See `BjolangRuntime/MainExit.cs`.
    SOURCE = Path("TestFiles/signals/exit.bjo")
    s_total, s_failed = 0, 0
    s_failures = []

    def check_that(label, condition, detail=""):
        nonlocal s_total, s_failed
        s_total += 1
        if not condition:
            s_failed += 1
            s_failures.append(f"{label}{': ' + str(detail) if detail else ''}")

    if os.name == "nt" or not SOURCE.exists():
        return "signals", s_total, s_failed, s_failures

    built = subprocess.run(["dotnet", COMPILER_DLL, str(SOURCE)], capture_output=True, text=True)
    if built.returncode != 0:
        check_that("the signal test program builds", False, built.stdout[-500:])
        return "signals", s_total, s_failed, s_failures

    # A short grace period, so that a case that waits for it is quick.
    env = {**os.environ, "BJO_EXIT_GRACE": "0.5"}

    def run(mode, signals):
        """Runs a mode, sends each signal after the next "ready", and returns
        (exit code, stdout, stderr, seconds from the first signal to the exit)."""
        proc = subprocess.Popen(["dotnet", str(SOURCE.with_suffix(".exe")), mode],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env)
        err_lines = []
        sent_at = None
        try:
            for sig in signals:
                # A signal after another one, given as a negative number, is
                # sent 0.1 s later rather than after a "ready".
                if sig < 0:
                    sig = -sig
                    time.sleep(0.1)
                else:
                    while True:
                        line = proc.stderr.readline()
                        if not line:
                            break
                        if line.strip() == "ready":
                            break
                        err_lines.append(line)
                if sent_at is None:
                    sent_at = time.time()
                proc.send_signal(sig)
            out, err = proc.communicate(timeout=30)
        except subprocess.TimeoutExpired:
            proc.kill()
            out, err = proc.communicate()
            return None, out, "".join(err_lines) + err, None
        ended = time.time()
        return proc.returncode, out, "".join(err_lines) + err, ended - (sent_at or ended)

    import signal as sig

    code, out, err, took = run("block", [sig.SIGTERM])
    check_that("SIGTERM keeps the output a block buffer held", out == "before\n", repr(out))
    check_that("and SIGTERM still ends the program", code == -sig.SIGTERM, code)

    code, out, err, took = run("block", [sig.SIGHUP])
    check_that("SIGHUP keeps the output a block buffer held", out == "before\n", repr(out))

    code, out, err, took = run("fail", [])
    check_that("main that raises while a fiber cannot stop exits with 1", code == 1, code)
    check_that("and says what main raised", "main raised" in err and "boom" in err, err[-400:])
    check_that("and how many fibers did not stop", "1 fiber did not stop" in err, err[-400:])
    check_that("and keeps the output", out == "before\n", repr(out))

    code, out, err, took = run("fiber-fails", [])
    check_that("a fiber that fails while another cannot stop exits with 1", code == 1, code)
    check_that("and says which failure", "a fiber that main started failed" in err and "the fiber failed" in err,
               err[-400:])

    code, out, err, took = run("slow-release", [])
    check_that("a release longer than the grace period runs to its end", out == "before\nreleased\n", repr(out))
    check_that("and the program exits with 0", code == 0, (code, err[-400:]))

    code, out, err, took = run("nap", [sig.SIGINT])
    check_that("Ctrl-C stops a fiber that can be cancelled, with 130", code == 130, code)
    check_that("at once, not after the grace period", took is not None and took < 0.45, took)
    check_that("and says nothing", err == "", err[-400:])

    code, out, err, took = run("stuck", [sig.SIGINT])
    check_that("Ctrl-C with a fiber that cannot stop exits after the grace period, with 130", code == 130, code)
    check_that("and says why", "interrupted (SIGINT)" in err and "1 fiber did not stop" in err, err[-400:])

    code, out, err, took = run("release", [sig.SIGINT])
    check_that("Ctrl-C runs the releases of main's scopes", out == "before\nreleased\n", repr(out))
    check_that("and exits with 130", code == 130, code)

    code, out, err, took = run("stuck", [sig.SIGINT, -sig.SIGINT])
    check_that("a second Ctrl-C ends the program at once", took is not None and took < 0.45, took)
    check_that("with 130", code in (130, -sig.SIGINT), code)
    check_that("and says what main's scope waited for", "still waiting for 1 fiber" in err, err[-400:])

    code, out, err, took = run("block", [sig.SIGINT])
    check_that("Ctrl-C while main blocks a thread names main", "main did not stop" in err, err[-400:])
    check_that("and keeps the output", out == "before\n", repr(out))

    code, out, err, took = run("handled", [sig.SIGINT, sig.SIGINT])
    check_that("a SIGINT the program handles is the program's",
               out == "before\nstopped by the signal\n", repr(out))
    check_that("and the one after it ends the program", code in (130, -sig.SIGINT), code)

    # The reader of standard output closes the pipe. .NET ignores SIGPIPE and
    # its console stream ignores EPIPE, so without the runtime's own stream
    # the program would write for ever. See `StandardOutputStream.cs`.
    proc = subprocess.Popen(["dotnet", str(SOURCE.with_suffix(".exe")), "endless"],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env)
    proc.stdout.readline()
    proc.stdout.close()
    try:
        code = proc.wait(timeout=30)
    except subprocess.TimeoutExpired:
        proc.kill()
        code = None
    check_that("a write to a pipe whose reader has gone ends the program with SIGPIPE",
               code == -sig.SIGPIPE, code)

    remove_artifacts(SOURCE)
    return "signals", s_total, s_failed, s_failures

def run_pdb_tests():
    # The locals a debugger shows of a build: the ones the program wrote,
    # under the names it wrote, and none of the compiler's; the PDB still the
    # one the assembly names. Read by `TestFiles/pdb/locals.fsx`.
    SOURCE = Path("TestFiles/pdb/locals.bjo")
    READER = Path("TestFiles/pdb/locals.fsx")
    p_total, p_failed = 0, 0
    p_failures = []

    def check_that(label, condition, detail=""):
        nonlocal p_total, p_failed
        p_total += 1
        if not condition:
            p_failed += 1
            p_failures.append(f"{label}{': ' + str(detail) if detail else ''}")

    def build_and_read(env=None):
        built = subprocess.run(["dotnet", COMPILER_DLL, "-d", str(SOURCE)], capture_output=True, text=True,
                               env={**os.environ, **(env or {})})
        if built.returncode != 0:
            return None, built.stdout
        read = subprocess.run(["dotnet", "fsi", str(READER), str(SOURCE.with_suffix(".exe"))],
                              capture_output=True, text=True)
        facts = [line.split(" ", 1) for line in read.stdout.splitlines() if " " in line]
        return facts, read.stdout + read.stderr

    facts, output = build_and_read()
    if facts is None:
        check_that("the program builds", False, output)
    else:
        ran = subprocess.run(["dotnet", str(SOURCE.with_suffix(".exe"))], capture_output=True, text=True)
        check_that("the program runs", ran.stdout == "12\nbig 2\n[2 4 6]\n[30 20 10]\n[0 1 1 2 3]\n", ran.stdout + ran.stderr)

        # Where a debugger stops: inside the function the code is from. A brace
        # or a loop's scaffolding numbered as a continuation of the directive
        # above it lands past the function's end, often in the next one, where
        # a breakpoint then binds. A `defun` runs to the next blank line.
        lines = SOURCE.read_text().splitlines()
        defuns = {}
        for i, text in enumerate(lines):
            m = re.match(r"\(defun \(([^ )]+)", text)
            if m:
                end = i
                while end + 1 < len(lines) and lines[end + 1].strip():
                    end += 1
                defuns[m.group(1)] = (i + 1, end + 1)
        stops = [(method, int(n)) for k, v in facts if k == "line" for method, n in [v.split(" ")]]
        check_that("the debugger has lines to stop at", len(stops) > 10, stops)
        check_that("a function stops only at its own lines",
                   [(m, n) for m, n in stops
                    if m in defuns and not defuns[m][0] <= n <= defuns[m][1]] == [], stops)
        check_that("every stop is in some function",
                   [(m, n) for m, n in stops
                    if not any(a <= n <= b for a, b in defuns.values())] == [], stops)

        shown = [v for k, v in facts if k == "shown"]
        hidden = [v for k, v in facts if k == "hidden"]
        check_that("a name C# cannot spell is shown as written", "is-big?" in shown, shown)
        check_that("both of two bindings of one name are shown", shown.count("first-one") == 2, shown)
        check_that("a pattern variable is shown", "head" in shown, shown)
        # `CS$<>8__locals0` is Roslyn's: a closure's captured locals, which a
        # debugger shows as the fields below rather than under that name.
        check_that("no local is shown under a compiler's name",
                   not [n for n in shown
                        if ("__" in n or n.startswith("_")) and "$" not in n and "<" not in n], shown)
        check_that("the compiler's temporaries are hidden", any("loopcur" in n for n in hidden), hidden)
        check_that("the assembly's checksum is of the PDB", ["checksum", "true"] in facts, output)
        check_that("the assembly names the PDB's ID", ["id", "true"] in facts, output)

        # The fields of closures and state machines, which a debugger shows as
        # locals: `<name>5__N` under the name, anything else beginning `<>`
        # hidden, and a plain name as it is.
        def field_locals(facts):
            names = []
            for k, v in facts:
                if k != "field" or v.startswith("<>"):
                    continue
                m = re.fullmatch(r"<([^<>]+)>5__\d+", v)
                names.append(m.group(1) if m else v)
            return names

        fields = [v for k, v in facts if k == "field"]
        field_names = field_locals(facts)
        check_that("a captured local is shown as written", "is-big?" in field_names, fields)
        check_that("a seql's locals are shown as written",
                   all(n in field_names for n in ("next-pair", "state", "value")), fields)
        check_that("a seql's temporaries are hidden", any(v.startswith("<>h__") for v in fields), fields)
        # A captured parameter is the exception: its field and the parameter are
        # one string, and a parameter's name is how a keyword argument arrives.
        check_that("no field local is shown under a compiler's name",
                   not [n for n in field_names
                        if (re.search(r"__\d+$", n) or n.startswith("_")) and n != "bysubhowsubmuch"],
                   fields)

        # BJOLANG_RAW_PDB keeps Roslyn's names, so only a compiler that
        # writes C# has them.
        if EMITS_CS:
            raw, output = build_and_read({"BJOLANG_RAW_PDB": "1"})
            check_that("BJOLANG_RAW_PDB=1 leaves Roslyn's names",
                       raw is not None and any("__" in v for k, v in raw if k == "shown"), output)
            check_that("BJOLANG_RAW_PDB=1 leaves Roslyn's field names",
                       raw is not None and "<>h__1" not in [v for k, v in raw if k == "field"]
                       and any(re.fullmatch(r"<[^<>]*__\d+>5__\d+", v) for k, v in raw if k == "field"), output)

    # The runtime is not the user's code: a step into a builtin steps over it,
    # under netcoredbg's rule for what counts. A runtime type or lambda without
    # `[NonUserCode]` is listed here.
    runtime = subprocess.run(["dotnet", "fsi", "TestFiles/pdb/nonuser.fsx", str(COMPILER_DLL.parent)],
                             capture_output=True, text=True)
    checked = [line.split(" ", 1)[1] for line in runtime.stdout.splitlines() if line.startswith("checked ")]
    check_that("the runtime's assemblies are looked at", "BjolangRuntime" in checked and "SchemeList" in checked,
               runtime.stdout + runtime.stderr)
    check_that("no runtime method is user code to a debugger",
               [line for line in runtime.stdout.splitlines() if line.startswith("user ")] == [],
               runtime.stdout)

    remove_artifacts(SOURCE)
    return "pdb", p_total, p_failed, p_failures




# --- Run everything ------------------------------------------------------
#
# Every phase starts with the numbered tests, and they all run at once: the
# numbered tests' compile, the error tests and the toolchain checks share the
# cores (see CompilerSlots). Each phase returns its results, and they are
# printed once the numbered tests are done. A phase that builds a file
# another phase builds works on a copy of it.
start_time = time.time()
phase_executor = ThreadPoolExecutor(max_workers=16)
phases = []

def start_phase(label, fn):
    print("-" * 50)
    print_color(BLUE, label)
    phases.append(phase_executor.submit(fn))

# Allt raderas före batchen, inte i den: en fil vars `.exe` ligger kvar från
# förra körningen skulle annars kunna se ut som byggd av den här.
for f in bjo_files:
    remove_artifacts(f)

# En klunga är hela grupper, så att en grupps filer kompileras i ordning och i
# samma process — det är där en `_lib.bjo` byggs som den efterföljande filen
# importerar. The numbered compile starts first and at priority 0: see
# CompilerSlots.
prefix_chunks = chunk(prefixes, MAX_JOBS)
file_chunks = [[f for prefix in pc for f in groups[prefix]] for pc in prefix_chunks]
numbered_compile = phase_executor.submit(batch_compile_parallel, file_chunks, tag="tests", priority=0)

if error_files:
    start_phase("Running error tests (must be rejected)...", run_error_tests)
if warning_files:
    start_phase("Running warning tests (must compile, and say so)...", run_warning_tests)
if codegen_files and not NO_OPT:
    start_phase("Checking the generated C#...", run_codegen_tests)
if raises_files:
    start_phase("Checking what definitions can raise...", run_raises_tests)

if not PROGRAMS_ONLY:
    if list(Path("TestFiles/repl").glob("*.in")) if Path("TestFiles/repl").exists() else []:
        start_phase("Running REPL sessions...", run_repl_tests)
    if list(Path("TestFiles/units").glob("*.units")) if Path("TestFiles/units").exists() else []:
        start_phase("Running unit solver scripts...", run_unit_solver_tests)
    start_phase("Checking that a build reproduces...", run_reproducibility)
    start_phase("Checking that a batch compiles each file as it compiles alone...", run_batch_matches_alone)
    if os.name != "nt":
        start_phase("Checking that a compile server compiles each file as it compiles alone...", run_server_matches_alone)
    if SCRAMBLES_NAMES:
        start_phase("Checking that output does not depend on the order names were interned in...", run_name_order)
    start_phase("Checking that a changed dependency is rebuilt...", run_staleness)
    start_phase("Checking --check...", run_check_tests)
    start_phase("Checking debug symbols...", run_pdb_tests)
    start_phase("Checking how a program ends on a signal...", run_signal_tests)
    start_phase("Checking (std read) against the compiler's reader...", run_read_conformance)

# Paketproven startas här, samtidigt som testgrupperna, eftersom de är ett
# trettiotal kompileringar i följd. De rör ingenting som testgrupperna rör:
# de bygger under `.test-logs/packages` och läser bara standardbiblioteket.
packages_executor = ThreadPoolExecutor(max_workers=1)
packages_future = None if PROGRAMS_ONLY else packages_executor.submit(run_package_tests)

# Grafproven och avbrytningsproven likaså: två följder av kompileringar, i var
# sitt träd under `.test-logs`, som bara läser standardbiblioteket. Startade
# efter de andra var de sviten sista fas.
graph_executor = ThreadPoolExecutor(max_workers=2)
graph_future = None if PROGRAMS_ONLY else graph_executor.submit(run_graph_tests)
cutoff_future = None if PROGRAMS_ONLY else graph_executor.submit(run_cutoff_tests)

print_color(BLUE, f"Running tests in parallel (max {MAX_JOBS} concurrent jobs)...")
print("-" * 50)

compiled = numbered_compile.result()

success_count = 0
fail_compile_count = 0
fail_run_count = 0
skipped_count = 0

compiled_failed = []
run_failed = []
skipped_list = []

group_futures = {}
with ThreadPoolExecutor(max_workers=MAX_JOBS) as executor:
    for prefix in prefixes:
        log_file = LOG_DIR / f"{prefix}.log"
        if log_file.exists():
            log_file.unlink()
        group_futures[executor.submit(run_prefix_group, prefix, log_file, compiled)] = prefix

    for future in as_completed(group_futures):
        prefix = group_futures[future]
        status = future.result()
        log_file = LOG_DIR / f"{prefix}.log"

        files_in_group = " ".join([os.path.basename(f) for f in groups[prefix]])

        if log_file.exists():
            with open(log_file, "r") as log:
                content = log.read()
        else:
            content = ""

        if status == 0:
            if "PASS" in content or "PASS_LIB" in content:
                print(f"  [{GREEN}PASS{NC}] Group {prefix}: {files_in_group}")
                success_count += 1
            elif "SKIP" in content:
                print(f"  [{YELLOW}SKIP{NC}] Group {prefix}: {files_in_group}")
                skipped_count += 1
                skipped_list.append(files_in_group)
            else:
                print(f"  [{GREEN}PASS{NC}] Group {prefix}: {files_in_group}")
                success_count += 1
        else:
            print(f"  [{RED}FAIL{NC}] Group {prefix}: {files_in_group}")
            if "FAIL_COMPILE" in content:
                fail_compile_count += 1
                match = re.search(r"FAIL_COMPILE:\s+(\S+)", content)
                if match:
                    compiled_failed.append(match.group(1))
            elif "FAIL_RUN" in content:
                fail_run_count += 1
                match = re.search(r"FAIL_RUN:\s+(\S+)", content)
                if match:
                    run_failed.append(match.group(1))
            else:
                fail_run_count += 1
                match = re.search(r"FAIL_LOGIC:\s+(\S+)", content)
                if match:
                    run_failed.append(f"{match.group(1)} (logic failure: contains 'FAILURE:')")


if not PROGRAMS_ONLY:
    print("-" * 50)
    print_color(BLUE, "Checking packages and roots, and graph builds...")
    phases += [packages_future, graph_future, cutoff_future]

print("-" * 50)
print_color(BLUE, "Waiting for the other phases...")
error_total = error_failed = 0
error_failures = []
warning_total = warning_failed = 0
warning_failures = []
raises_total = raises_failed = 0
raises_failures = []

def print_per_file(files, failures):
    failed_names = {f.split(":", 1)[0] for f in failures}
    for bjo_file in files:
        name = Path(bjo_file).name
        if name in failed_names:
            print(f"  [{RED}FAIL{NC}] {name}")
        else:
            print(f"  [{GREEN}PASS{NC}] {name}")

package_total = package_failed = 0
package_failures = []
graph_total = graph_failed = 0
graph_failures = []
codegen_total = codegen_failed = 0
repl_total = repl_failed = 0
units_total = units_failed = 0
units_failures = []
repro_total = repro_failed = 0
batchsame_total = batchsame_failed = 0
batchsame_failures = []
serversame_total = serversame_failed = 0
serversame_failures = []
nameorder_total = nameorder_failed = 0
nameorder_failures = []
stale_total = stale_failed = 0
check_total = check_failed = 0
pdb_total = pdb_failed = 0
pdb_failures = []
signal_total = signal_failed = 0
signal_failures = []
read_total = read_failed = 0
read_failures = []
codegen_failures, repl_failures, repro_failures, stale_failures = [], [], [], []
check_failures = []

for future in as_completed(phases):
    name, total, failed, failures = future.result()
    if name == "errors":
        error_total, error_failed, error_failures = total, failed, failures
        print_per_file(error_files, failures)
    elif name == "warnings":
        warning_total, warning_failed, warning_failures = total, failed, failures
        print_per_file(warning_files, failures)
    elif name == "raises":
        raises_total, raises_failed, raises_failures = total, failed, failures
        print_per_file(raises_files, failures)
    elif name == "codegen":
        codegen_total, codegen_failed, codegen_failures = total, failed, failures
        for bjo_file in codegen_files:
            cs_name = bjo_file.stem
            if any(cs_name in f for f in codegen_failures):
                print(f"  [{RED}FAIL{NC}] {cs_name}.bjo")
            else:
                print(f"  [{GREEN}PASS{NC}] {cs_name}.bjo")
    elif name == "repl":
        repl_total, repl_failed, repl_failures = total, failed, failures
        for in_file in list(Path("TestFiles/repl").glob("*.in")) if Path("TestFiles/repl").exists() else []:
            repl_name = in_file.stem
            if any(repl_name in f for f in repl_failures):
                print(f"  [{RED}FAIL{NC}] {repl_name}")
            else:
                print(f"  [{GREEN}PASS{NC}] {repl_name}")
    elif name == "units":
        units_total, units_failed, units_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] unit solver scripts")
        else:
            for f in units_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "repro":
        repro_total, repro_failed, repro_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] reproducibility checks")
        else:
            for f in repro_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "batchsame":
        batchsame_total, batchsame_failed, batchsame_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] each file of a batch compiles as it does alone")
        else:
            for f in batchsame_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "serversame":
        serversame_total, serversame_failed, serversame_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] a compile server compiles each file as it does alone")
        else:
            for f in serversame_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "nameorder":
        nameorder_total, nameorder_failed, nameorder_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] the output does not depend on the order names were interned in")
        else:
            for f in nameorder_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "staleness":
        stale_total, stale_failed, stale_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] staleness checks")
        else:
            for f in stale_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "check":
        check_total, check_failed, check_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] --check")
        else:
            for f in check_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "pdb":
        pdb_total, pdb_failed, pdb_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] debug symbols")
        else:
            for f in pdb_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "signals":
        signal_total, signal_failed, signal_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] signals and exit")
        else:
            for f in signal_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "read":
        read_total, read_failed, read_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] (std read) reads as the compiler does")
        else:
            for f in read_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name == "packages":
        package_total, package_failed, package_failures = total, failed, failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] packages and roots")
        else:
            for f in package_failures:
                print(f"  [{RED}FAIL{NC}] {f}")
    elif name in ("graph", "cutoff"):
        graph_total += total
        graph_failed += failed
        graph_failures += failures
        if failed == 0:
            print(f"  [{GREEN}PASS{NC}] {'graph builds' if name == 'graph' else 'early cutoff'}")
        else:
            for f in failures:
                print(f"  [{RED}FAIL{NC}] {f}")

phase_executor.shutdown()
end_time = time.time()
duration = end_time - start_time

print("-" * 50)
print("")
print_color(BLUE, "=== Summary ===")
print(f"Total groups:       {len(prefixes)}")
print(f"Skipped:            {skipped_count}")
print(f"Compile failures:   {fail_compile_count}")
print(f"Execution failures: {fail_run_count}")
print(f"Successful runs:    {success_count}")
if error_total > 0:
    print(f"Error tests:        {error_total - error_failed}/{error_total} rejected as expected")
if warning_total > 0:
    print(f"Warning tests:      {warning_total - warning_failed}/{warning_total} warned as expected")
if raises_total > 0:
    print(f"Raises tests:       {raises_total - raises_failed}/{raises_total} reported as expected")
if codegen_total > 0:
    print(f"Codegen tests:      {codegen_total - codegen_failed}/{codegen_total} emitted as expected")
if repl_total > 0:
    print(f"REPL sessions:      {repl_total - repl_failed}/{repl_total} match their transcript")
if units_total > 0:
    print(f"Unit solver:        {units_total - units_failed}/{units_total} match their transcript")
if batchsame_total > 0:
    print(f"Batch = alone:      {batchsame_total - batchsame_failed}/{batchsame_total} files compile as they do alone")
if serversame_total > 0:
    print(f"Server = alone:     {serversame_total - serversame_failed}/{serversame_total} files compile as they do alone")
if nameorder_total > 0:
    print(f"Name order:         {nameorder_total - nameorder_failed}/{nameorder_total} outputs are the same in either order")
elif not PROGRAMS_ONLY and not SCRAMBLES_NAMES:
    print(f"Name order:         skipped, {COMPILER_DLL.name} does not read BJOLANG_NAME_ORDER")
if stale_total > 0:
    print(f"Staleness:          {stale_total - stale_failed}/{stale_total} rebuilt as expected")
if check_total > 0:
    print(f"--check:            {check_total - check_failed}/{check_total} checks behaved")
if pdb_total > 0:
    print(f"Debug symbols:      {pdb_total - pdb_failed}/{pdb_total} as a debugger should see them")
if signal_total > 0:
    print(f"Signals:            {signal_total - signal_failed}/{signal_total} ended as they should")
if read_total > 0:
    print(f"(std read):         {read_total - read_failed}/{read_total} files read as the compiler reads them")
if package_total > 0:
    print(f"Packages:           {package_total - package_failed}/{package_total} package rules held")
if graph_total > 0:
    print(f"Graph builds:       {graph_total - graph_failed}/{graph_total} graph rules held")
print(f"Total time:         {duration:.2f}s")
print("")

def print_failures(title, failures):
    if failures:
        print_color(RED, f"=== {title} ===")
        for failure in failures:
            print(f"  {failure}")
        print("")

print_failures("Error Test Failures", error_failures)
print_failures("Warning Test Failures", warning_failures)
print_failures("Raises Test Failures", raises_failures)
print_failures("REPL Session Failures", repl_failures)
print_failures("Unit Solver Failures", units_failures)
print_failures("Reproducibility Failures", repro_failures)
print_failures("Batch Versus Alone Failures", batchsame_failures)
print_failures("Server Versus Alone Failures", serversame_failures)
print_failures("Name Order Failures", nameorder_failures)
print_failures("Staleness Failures", stale_failures)
print_failures("Codegen Test Failures", codegen_failures)
print_failures("--check Failures", check_failures)
print_failures("Debug Symbol Failures", pdb_failures)
print_failures("Signal Failures", signal_failures)
print_failures("(std read) Failures", read_failures)
print_failures("Package Failures", package_failures)
print_failures("Graph Build Failures", graph_failures)

if (error_failed or codegen_failed or repl_failed or units_failed or repro_failed or batchsame_failed or serversame_failed or nameorder_failed or stale_failed or warning_failed or raises_failed or check_failed or pdb_failed or signal_failed or read_failed or package_failed or graph_failed) and not compiled_failed and not run_failed:
    sys.exit(1)
    
if compiled_failed or run_failed:
    print_color(RED, "=== Failure Details ===")
    for prefix in prefixes:
        log_file = LOG_DIR / f"{prefix}.log"
        if log_file.exists():
            content = log_file.read_text()
            if "FAIL_COMPILE" in content or "FAIL_RUN" in content or "FAIL_LOGIC" in content:
                print_color(YELLOW, f"Logs for Group {prefix}:")
                print(content)
                print("-" * 50)
    sys.exit(1)

print_color(GREEN, "All active tests compiled and ran successfully!")
sys.exit(0)
