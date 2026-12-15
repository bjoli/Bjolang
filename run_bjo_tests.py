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

"""bjo's own tests: projects, path and git dependencies, the lock file.

`run_tests.py` compiles fixtures with the compiler directly and never starts
`bjo`, so nothing there covers the driver. This does, one command:

    ./run_bjo_tests.py [-j N] [pattern ...]

The tests run at the same time, as many as there are CPUs unless `-j` says
otherwise. `-j 1` runs them one after another.

**It never touches the network.** Every git repository a test uses is made
here with `git init` in a temporary directory and referred to by its absolute
path as the URL, so the suite is the same with the network unplugged — which
is also test 12.
"""

import os
import platform
import re
import shutil
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parent
BJO = ROOT / "bjo" / "bjo"
WORK = ROOT / "TestFiles" / ".bjo-tests"

RED = '\033[0;31m'
GREEN = '\033[0;32m'
YELLOW = '\033[0;33m'
BLUE = '\033[0;34m'
NC = '\033[0m'

os.environ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
os.environ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
os.environ["DOTNET_NOLOGO"] = "1"
os.environ.setdefault("DOTNET_CLI_HOME", "/tmp")
# A test that asks git for a password has gone wrong; it must not stop to ask.
os.environ["GIT_TERMINAL_PROMPT"] = "0"

# The installation the tests compile against: this tree, unless
# BJOLANG_HOME names another. An installed bjoc otherwise uses the standard
# library and runtime of its own install (install.sh in bjoc).
os.environ.setdefault("BJOLANG_HOME", str(Path(__file__).resolve().parent))

GIT = ["git", "-c", "user.name=bjo tests", "-c", "user.email=bjo@example.invalid",
       "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main"]


# ---------------------------------------------------------------------------
# Running things
# ---------------------------------------------------------------------------

def run_bjo(where, *args, timeout=600, env=None):
    """`bjo` in a directory, with its output captured. `env` is added to this
    process's environment."""
    full_env = None if env is None else {**os.environ, **env}
    return subprocess.run([str(BJO), *args], cwd=str(where), env=full_env,
                          capture_output=True, text=True, timeout=timeout)


def git(where, *args):
    result = subprocess.run(GIT + list(args), cwd=str(where),
                            capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"git {' '.join(args)} in {where}: {result.stderr.strip()}")
    return result.stdout


def write(path, text):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text)
    return path


def said(result):
    return result.stdout + result.stderr


# ---------------------------------------------------------------------------
# A fixture: a package in its own git repository
# ---------------------------------------------------------------------------

def make_package(directory, name, version, body=None, depends="", entry=None):
    """A package directory: a manifest and one module under src/.

    `name` is the package name as source writes its segments, without the
    parentheses. The module is `<name>/core.bjo` and exports `<name>-hello`,
    which is enough to tell two versions of one package apart.
    """
    directory = Path(directory)
    manifest = f"(package\n  (name ({name}))\n  (version \"{version}\")\n"
    if depends:
        manifest += depends
    if entry:
        manifest += f"  (entry \"{entry}\")\n"
    manifest += "  )\n"
    write(directory / "manifest.bjodat", manifest)
    if body is None:
        body = (f'(import (std prelude))\n(export hello)\n'
                f'(: hello (-> string))\n(defun (hello) "{name} {version}")\n')
    write(directory / "src" / "core.bjo", body)
    return directory


def make_repo(directory, message="a package"):
    """Turns a directory into a git repository with one commit."""
    git(directory, "init", "--quiet")
    git(directory, "add", "-A")
    git(directory, "commit", "--quiet", "-m", message)
    return git(directory, "rev-parse", "HEAD").strip()


def tag_repo(directory, tag, message="a version"):
    git(directory, "tag", "-a", tag, "-m", message)
    return git(directory, "rev-list", "-n", "1", tag).strip()


def release(directory, name, version, depends="", body=None):
    """The package at one version, committed and tagged `vX.Y.Z`.

    Called again on the same directory to add the next version, which is what
    a repository with a history of releases looks like.
    """
    directory = Path(directory)
    fresh = not (directory / ".git").exists()
    make_package(directory, name, version, depends=depends, body=body)
    if fresh:
        make_repo(directory, f"{name} {version}")
    else:
        git(directory, "add", "-A")
        git(directory, "commit", "--quiet", "-m", f"{name} {version}")
    return tag_repo(directory, f"v{version}")


def git_depends(*clauses):
    """A `(depends ...)` clause, one `(package ...)` per dependency.

    Each clause is `(name, url, constraint)`; `url` is a directory, because
    every repository in this suite is one on this disk.
    """
    written = "  (depends\n"
    for name, url, constraint in clauses:
        written += f'    (package (name ({name}))\n'
        if constraint:
            written += f'             (version {constraint})\n'
        if url is not None:
            written += f'             (source (git (url "{url}"))))\n'
        else:
            written = written.rstrip(",\n") + ")\n"
    return written + "    )\n"


def app_with(where, depends, name="app", uses="lib"):
    """A project whose `main` prints `hello` from one of its dependencies.

    Every fixture package exports `hello` under that one name, so a program
    imports exactly one of them — which is enough, since what a test asks is
    *which version* answered.
    """
    where = Path(where)
    write(where / "manifest.bjodat",
          f'(package\n  (name ({name}))\n  (version "0.1.0")\n{depends}  )\n')
    body = '(import (std prelude))\n(defun (main) 0)\n' if uses is None else (
        f'(import (std prelude))\n(import ({uses} core))\n'
        '(defun (main) (println (hello)) 0)\n')
    write(where / "src" / "main.bjo", body)
    return where


# ---------------------------------------------------------------------------
# The suite
# ---------------------------------------------------------------------------

TESTS = []


def test(name):
    def take(fn):
        TESTS.append((name, fn))
        return fn
    return take


class Checks:
    """What one test found. Every check says what it wanted and what it got."""

    def __init__(self, name):
        self.name = name
        self.failures = []
        self.total = 0

    def that(self, label, ok, detail=""):
        self.total += 1
        if not ok:
            self.failures.append(f"{label}: {detail}" if detail else label)
        return ok

    def says(self, label, result, wanted):
        return self.that(label, wanted in said(result), said(result)[-500:])

    def failed(self, label, result):
        return self.that(label, result.returncode != 0,
                         f"it succeeded: {said(result)[-300:]}")

    def worked(self, label, result):
        return self.that(label, result.returncode == 0, said(result)[-500:])


# --- 1. init ----------------------------------------------------------------

@test("init")
def test_init(work, c):
    app = work / "myapp"
    app.mkdir(parents=True)

    c.worked("init makes a project", run_bjo(app, "init"))
    for made in ("manifest.bjodat", ".gitignore", "src/main.bjo"):
        c.that(f"init writes {made}", (app / made).exists())
    c.that("init makes tests/", (app / "tests").is_dir())
    c.that("the manifest takes the directory's name",
           "(name (myapp))" in (app / "manifest.bjodat").read_text(),
           (app / "manifest.bjodat").read_text())
    c.that("the .gitignore covers .bjo and what the compiler writes",
           all(line in (app / ".gitignore").read_text()
               for line in (".bjo/", "*.dll", "*.exe", "*.bjobuild")))

    again = run_bjo(app, "init")
    c.failed("a second init is refused", again)
    c.says("and it says the manifest is already there", again, "already a manifest.bjodat")

    # A file that is there is never replaced, even when the manifest is gone.
    write(app / "src" / "main.bjo", ";; mine\n")
    (app / "manifest.bjodat").unlink()
    c.worked("init again after the manifest was removed", run_bjo(app, "init"))
    c.that("init does not overwrite an existing src/main.bjo",
           (app / "src" / "main.bjo").read_text() == ";; mine\n",
           (app / "src" / "main.bjo").read_text())

    named = work / "elsewhere"
    named.mkdir()
    c.worked("init takes a name", run_bjo(named, "init", "mytool"))
    c.that("and uses it", "(name (mytool))" in (named / "manifest.bjodat").read_text())

    reserved = work / "std"
    reserved.mkdir()
    refused = run_bjo(reserved, "init")
    c.failed("a reserved name is refused", refused)
    c.says("and it says why", refused, "part of the standard library")

    reserved_arg = work / "reserved-arg"
    reserved_arg.mkdir()
    c.failed("a reserved name given as an argument is refused too",
             run_bjo(reserved_arg, "init", "text"))

    unnameable = work / "my.app"
    unnameable.mkdir()
    refused = run_bjo(unnameable, "init")
    c.failed("a directory whose name is not a package name is refused", refused)
    c.says("and it says what a name is", refused, "is not a package name")

    library = work / "mylib"
    library.mkdir()
    c.worked("init --lib", run_bjo(library, "init", "--lib"))
    c.that("a library gets src/core.bjo and no main",
           (library / "src" / "core.bjo").exists() and not (library / "src" / "main.bjo").exists())


# --- 2. a project with no dependencies --------------------------------------

@test("no dependencies")
def test_no_dependencies(work, c):
    app = work / "solo"
    app.mkdir(parents=True)
    run_bjo(app, "init")

    first = run_bjo(app, "run")
    c.worked("bjo run builds and runs", first)
    c.says("and the program printed its greeting", first, "hello from solo")

    artefact = app / "src" / "main.exe"
    c.that("the artefact is beside the source", artefact.exists())
    built_at = artefact.stat().st_mtime

    roots = app / ".bjo" / "roots"
    c.that("the roots file names the package",
           '(root (solo) "' in roots.read_text(), roots.read_text())
    roots_at = roots.stat().st_mtime

    again = run_bjo(app, "build")
    c.worked("a second build", again)
    c.says("says it is up to date", again, "Up to date")
    c.that("and compiles nothing", "Compiling" not in said(again), said(again))
    c.that("and leaves the artefact alone", artefact.stat().st_mtime == built_at)

    # 13. The roots file is a build input, so rewriting it would make every
    # artefact in the project stale.
    c.that("an unchanged build does not rewrite .bjo/roots",
           roots.stat().st_mtime == roots_at)

    # Editing a module rebuilds.
    write(app / "src" / "main.bjo",
          '(import (std prelude))\n(defun (main) (println "changed") 0)\n')
    changed = run_bjo(app, "run")
    c.says("an edited module is rebuilt and run", changed, "changed")

    # Arguments need the `.`, since everything after a file belongs to the
    # program and a project names no file.
    write(app / "src" / "main.bjo",
          '(import (std prelude))\n'
          '(defun (main args) (println (string-join args ",")) 0)\n')
    with_args = run_bjo(app, "run", ".", "a", "b")
    c.says("bjo run . passes arguments to the program", with_args, "a,b")

    # A deleted import .dll, record and all, is built again: the program's
    # record names it, and a missing one is not current.
    duo = work / "duo"
    duo.mkdir(parents=True)
    run_bjo(duo, "init")
    write(duo / "src" / "util.bjo",
          '(import (std prelude))\n(export word)\n(: word (-> string))\n(defun (word) "kept")\n')
    write(duo / "src" / "main.bjo",
          '(import (std prelude))\n(import (duo util))\n(defun (main) (println (word)) 0)\n')
    c.says("a program with an import runs", run_bjo(duo, "run"), "kept")
    (duo / "src" / "util.dll").unlink()
    (duo / "src" / "util.bjobuild").unlink()
    gone = run_bjo(duo, "run")
    c.says("a deleted import .dll is built again", gone, "kept")
    c.that("and is there afterwards", (duo / "src" / "util.dll").exists(), said(gone))


# --- 15. a library project --------------------------------------------------

@test("library project")
def test_library_project(work, c):
    lib = work / "biglib"
    lib.mkdir(parents=True)
    run_bjo(lib, "init", "--lib")
    write(lib / "src" / "extra.bjo",
          '(import (std prelude))\n(export extra)\n(: extra (-> int))\n(defun (extra) 7)\n')
    write(lib / "src" / "deep" / "inner.bjo",
          '(import (std prelude))\n(export inner)\n(: inner (-> int))\n(defun (inner) 8)\n')

    built = run_bjo(lib, "build")
    c.worked("a library project builds", built)
    for module in ("core", "extra"):
        c.that(f"{module}.dll was built", (lib / "src" / f"{module}.dll").exists(), said(built))
    c.that("a module in a subdirectory was built too",
           (lib / "src" / "deep" / "inner.dll").exists(), said(built))

    ran = run_bjo(lib, "run")
    c.failed("bjo run on a library is refused", ran)
    c.says("and says it is a library", ran, "is a library")


# --- 3. path dependencies ---------------------------------------------------

@test("path dependency")
def test_path_dependency(work, c):
    lib = make_package(work / "lib", "lib", "0.1.0")
    app = work / "app"
    app.mkdir(parents=True)
    write(app / "manifest.bjodat",
          '(package\n  (name (app))\n  (version "0.1.0")\n'
          '  (depends (package (name (lib)) (source (path (dir "../lib"))))))\n')
    write(app / "src" / "main.bjo",
          '(import (std prelude))\n(import (lib core))\n'
          '(defun (main) (println (hello)) 0)\n')

    ran = run_bjo(app, "run")
    c.worked("an app with a path dependency builds", ran)
    c.says("and the dependency's code ran", ran, "lib 0.1.0")

    roots = (app / ".bjo" / "roots").read_text()
    c.that("the roots file names the dependency's src/",
           str(lib / "src") in roots and "(root (lib)" in roots, roots)
    c.that("built by the dependency's own project",
           f'(built-by "{lib}")' in roots, roots)
    c.that("which has a roots file of its own", (lib / ".bjo" / "roots").exists())

    # The dependency is built under its own roots, so its own build and the
    # app's agree that it is current.
    dll = lib / "src" / "core.dll"
    built_at = dll.stat().st_mtime_ns
    own = run_bjo(lib, "build")
    c.worked("the dependency builds on its own", own)
    c.that("without compiling what the app's build built",
           dll.stat().st_mtime_ns == built_at, said(own))
    again = run_bjo(app, "run")
    c.that("and the app's next build compiles nothing of it",
           dll.stat().st_mtime_ns == built_at and "Built library" not in said(again), said(again))

    # 14. The package name is not one of its modules.
    write(app / "src" / "main.bjo",
          '(import (std prelude))\n(import (lib))\n(defun (main) 0)\n')
    refused = run_bjo(app, "run")
    c.failed("importing the package name is refused", refused)
    c.says("and the compiler says a package is not a module", refused,
           "is a package, not a module")

    # An edit to the dependency is an edit to the program that links it.
    write(app / "src" / "main.bjo",
          '(import (std prelude))\n(import (lib core))\n'
          '(defun (main) (println (hello)) 0)\n')
    run_bjo(app, "run")
    write(lib / "src" / "core.bjo",
          '(import (std prelude))\n(export hello)\n'
          '(: hello (-> string))\n(defun (hello) "edited")\n')
    edited = run_bjo(app, "run")
    c.says("editing the dependency rebuilds what links it", edited, "edited")

    # Early cutoff: a body edit leaves the dependency's interface as it was, so
    # the program is not compiled again, and runs the new body.
    write(lib / "src" / "core.bjo",
          '(import (std prelude))\n(export hello)\n'
          '(: hello (-> (#:n int) string))\n(defun (hello #:n 1) (->str n))\n')
    run_bjo(app, "run")
    entry = app / "src" / "main.exe"
    entry_at = entry.stat().st_mtime_ns
    write(lib / "src" / "core.bjo",
          '(import (std prelude))\n(export hello)\n'
          '(: hello (-> (#:n int) string))\n(defun (hello #:n 1) (string-append (->str n) "!"))\n')
    body = run_bjo(app, "run")
    c.says("a body edit in a dependency runs", body, "1!")
    c.that("without compiling the program again",
           "Compiling" not in said(body) and entry.stat().st_mtime_ns == entry_at, said(body))

    # A numeric keyword default is a C# constant, which the C# compiler copies
    # into the caller, so changing one does compile the program again.
    write(lib / "src" / "core.bjo",
          '(import (std prelude))\n(export hello)\n'
          '(: hello (-> (#:n int) string))\n(defun (hello #:n 2) (string-append (->str n) "!"))\n')
    default = run_bjo(app, "run")
    c.says("a changed keyword default reaches the program", default, "2!")
    c.that("because the program was compiled again", entry.stat().st_mtime_ns != entry_at, said(default))


@test("dependencies refused")
def test_dependencies_refused(work, c):
    make_package(work / "lib", "lib", "0.1.0")
    make_package(work / "other", "other", "0.1.0")

    def app_with(name, depends, package_name="app"):
        where = work / name
        write(where / "manifest.bjodat",
              f'(package\n  (name ({package_name}))\n  (version "0.1.0")\n{depends}  )\n')
        write(where / "src" / "main.bjo",
              '(import (std prelude))\n(defun (main) 0)\n')
        return where

    missing = app_with("no-source", '  (depends (package (name (lib))))\n')
    result = run_bjo(missing, "build")
    c.failed("a dependency with no source anywhere is refused", result)
    c.says("and it says what to write", result, "no manifest says where it comes from")

    itself = app_with("itself", '  (depends (package (name (app))))\n')
    result = run_bjo(itself, "build")
    c.failed("a dependency named like the project is refused", result)
    c.says("and it says so", result, "is this project itself")

    reserved = app_with("reserved",
                        '  (depends (package (name (std)) (source (path (dir "../lib")))))\n')
    result = run_bjo(reserved, "build")
    c.failed("a dependency called (std) is refused", result)
    c.says("and it says the name is the standard library's", result,
           "part of the standard library")

    wrong = app_with("wrong-name",
                     '  (depends (package (name (lib)) (source (path (dir "../other")))))\n')
    result = run_bjo(wrong, "build")
    c.failed("a directory whose manifest has another name is refused", result)
    c.says("and it names both", result, "says the package there is (other)")

    gone = app_with("gone",
                    '  (depends (package (name (lib)) (source (path (dir "../nowhere")))))\n')
    result = run_bjo(gone, "build")
    c.failed("a path source that is not a directory is refused", result)
    c.says("and it says which directory", result, "which is not a directory")

    registry = app_with("registry",
                        '  (depends (package (name (lib)) (source (registry))))\n')
    result = run_bjo(registry, "build")
    c.failed("a registry source is refused", result)
    c.says("and it says there are none", result, "there are none yet")

    # Two manifests giving one name two different sources, and the root
    # manifest settling it.
    middle = work / "middle"
    write(middle / "manifest.bjodat",
          '(package\n  (name (middle))\n  (version "0.1.0")\n'
          '  (depends (package (name (lib)) (source (path (dir "../other")))))\n  )\n')
    write(middle / "src" / "core.bjo",
          '(import (std prelude))\n(export middle-hello)\n'
          '(: middle-hello (-> string))\n(defun (middle-hello) "middle")\n')

    clash = app_with("clash",
                     '  (depends (package (name (middle)) (source (path (dir "../middle"))))\n'
                     '           (package (name (lib)) (source (path (dir "../lib")))))\n')
    # A path dependency resolves its own dependencies, so the root's source
    # for lib does not reach middle, whose own source names the wrong package.
    write(clash / "src" / "main.bjo",
          '(import (std prelude))\n(import (lib core))\n(import (middle core))\n'
          '(defun (main) (println (str (hello) " " (middle-hello))) 0)\n')
    result = run_bjo(clash, "run")
    c.failed("the root's source does not override a path dependency's", result)
    c.says("and it says which path dependency", result, "While resolving (middle)")

    # The same graph without the root naming lib: two manifests, two different
    # directories for one name, and nothing to choose between them. Both
    # directories hold a package called (lib), so what is refused is the
    # disagreement rather than a name that does not match.
    make_package(work / "libcopy", "lib", "0.2.0")
    write(middle / "manifest.bjodat",
          '(package\n  (name (middle))\n  (version "0.1.0")\n'
          '  (depends (package (name (lib)) (source (path (dir "../libcopy")))))\n  )\n')
    indirect = app_with("indirect", "")
    write(indirect / "manifest.bjodat",
          '(package\n  (name (app))\n  (version "0.1.0")\n'
          '  (depends (package (name (middle)) (source (path (dir "../middle"))))\n'
          '           (package (name (second)) (source (path (dir "../second")))))\n  )\n')
    write(work / "second" / "manifest.bjodat",
          '(package\n  (name (second))\n  (version "0.1.0")\n'
          '  (depends (package (name (lib)) (source (path (dir "../lib")))))\n  )\n')
    write(work / "second" / "src" / "core.bjo",
          '(import (std prelude))\n(export second-hello)\n'
          '(: second-hello (-> string))\n(defun (second-hello) "second")\n')
    result = run_bjo(indirect, "build")
    c.failed("two different sources for one name is refused", result)
    c.says("and it lists both manifests", result, "is given two different sources")


# --- 16. outside a project --------------------------------------------------

@test("outside a project")
def test_outside_a_project(work, c):
    loose = work / "loose"
    loose.mkdir(parents=True)
    write(loose / "one.bjo", '(import (std prelude))\n(defun (main) (println "loose") 0)\n')

    ran = run_bjo(loose, "run", "one.bjo")
    c.worked("bjo run on a single file outside a project", ran)
    c.says("and it ran", ran, "loose")
    c.that("nothing made a .bjo directory", not (loose / ".bjo").exists())

    nowhere = run_bjo(loose, "run")
    c.failed("bjo run with no file outside a project is refused", nowhere)
    c.says("and it says there is no project", nowhere, "not a project")

    checked = run_bjo(loose, "check", "one.bjo")
    c.worked("bjo check on a single file", checked)

    # A module with a main of its own, built as a library when another file
    # imports it. The library's build record must not stop it from running.
    write(loose / "mod.bjo", '(import (std prelude))\n(export greeting)\n(: greeting (-> string))\n'
                             '(defun (greeting) "hello")\n(defun (main) (println "module main") 0)\n')
    write(loose / "user.bjo", '(import (std prelude))\n(import "mod.bjo")\n'
                              '(defun (main) (println (greeting)) 0)\n')
    c.says("a file that imports a module with a main runs", run_bjo(loose, "run", "user.bjo"), "hello")
    module_ran = run_bjo(loose, "run", "mod.bjo")
    c.worked("bjo run on that module after the import built it as a library", module_ran)
    c.says("and it runs the module's main", module_ran, "module main")

    write(loose / "nomain.bjo", '(import (std prelude))\n(export f)\n(: f (-> int))\n(defun (f) 1)\n')
    for attempt in ("built", "from its record"):
        no_main = run_bjo(loose, "run", "nomain.bjo")
        c.failed(f"bjo run on a module with no main is refused, {attempt}", no_main)
        c.says(f"and it says there is no main, {attempt}", no_main, "has no main")


# --- 4. a git dependency ----------------------------------------------------

@test("git dependency")
def test_git_dependency(work, c):
    origin = work / "origin"
    first = release(origin, "lib", "0.1.0")
    release(origin, "lib", "0.2.0")

    app = app_with(work / "app",
                   git_depends(("lib", origin, '(version-at-least "0.1")')))

    ran = run_bjo(app, "run")
    c.worked("an app with a git dependency builds", ran)
    c.says("the lowest version that satisfies the constraint is used", ran, "lib 0.1.0")
    c.that("and not the newest", "lib 0.2.0" not in said(ran), said(ran))

    lock = (app / "bjo.lock").read_text()
    c.that("the lock names the version", '(version "0.1.0")' in lock, lock)
    c.that("the lock names the commit the tag points at", first in lock, lock)
    c.that("the lock names the source", str(origin) in lock, lock)
    c.says("and the change was printed", ran, "added (lib) 0.1.0")

    c.that("the package was unpacked under .bjo/pkg",
           (app / ".bjo" / "pkg" / "lib@0.1.0" / "src" / "core.bjo").exists())
    c.that("and the clone is bare, under .bjo/git",
           any(p.is_dir() for p in (app / ".bjo" / "git").iterdir()))

    again = run_bjo(app, "build")
    c.worked("a second build", again)
    c.that("says nothing about the lock", "Updated" not in said(again), said(again))

    # 12. Offline. Nothing above asked git for anything it had not got, so a
    # repository that is no longer there changes nothing.
    origin.rename(work / "origin-moved")
    offline = run_bjo(app, "build")
    c.worked("a build with the repository gone still works", offline)
    (work / "origin-moved").rename(origin)

    # A git dependency has to say which versions it takes.
    vague = app_with(work / "vague", git_depends(("lib", origin, None)))
    result = run_bjo(vague, "build")
    c.failed("a git dependency with no version constraint is refused", result)
    c.says("and it says what to write", result, "(version-at-least")
    c.says("and lists the versions that exist", result, "v0.1.0, v0.2.0")

    # A version nothing satisfies.
    too_new = app_with(work / "too-new",
                       git_depends(("lib", origin, '(version-at-least "9.0")')))
    result = run_bjo(too_new, "build")
    c.failed("a lower bound no tag satisfies is refused", result)
    c.says("and lists what there is", result, "v0.1.0, v0.2.0")


# --- 5. the diamond ---------------------------------------------------------

@test("diamond")
def test_diamond(work, c):
    a = work / "a"
    release(a, "a", "1.0.0")
    release(a, "a", "1.1.0")
    release(a, "a", "1.2.0")

    b = work / "b"
    release(b, "b", "1.0.0",
            depends=git_depends(("a", a, '(version-at-least "1.1")')))

    app = app_with(work / "app",
                   git_depends(("a", a, '(version-at-least "1.0")'),
                               ("b", b, '(version-at-least "1.0")')),
                   uses="a")
    ran = run_bjo(app, "run")
    c.worked("a diamond builds", ran)
    c.says("the highest version anybody asked for is used", ran, "a 1.1.0")
    c.that("and not the newest that exists", "a 1.2.0" not in said(ran), said(ran))

    lock = (app / "bjo.lock").read_text()
    c.that("the lock has both packages", "(name (a))" in lock and "(name (b))" in lock, lock)
    c.that("and the lock is sorted by name",
           lock.index("(name (a))") < lock.index("(name (b))"), lock)


# --- 6. an upper bound that the chosen version breaks -----------------------

@test("upper bound")
def test_upper_bound(work, c):
    a = work / "a"
    release(a, "a", "1.0.0")
    release(a, "a", "1.2.0")

    b = work / "b"
    release(b, "b", "1.0.0",
            depends=git_depends(("a", a, '(version-at-least "1.2")')))

    app = app_with(work / "app",
                   git_depends(("a", a, '(version-at-most "1.1")'),
                               ("b", b, '(version-at-least "1.0")')),
                   uses="a")
    result = run_bjo(app, "build")
    c.failed("a violated upper bound is refused", result)
    c.says("and it names the package and the version", result, "(a) 1.2.0")
    c.says("and the manifest whose bound is broken", result, str(app / "manifest.bjodat"))
    c.says("and the manifest that asked for more", result, "v1.0.0")
    # Written "1.1" in the manifest; a version is three numbers, and what is
    # shown is the version rather than the text it was written as.
    c.says("and shows both constraints", result, '(version-at-most "1.1.0")')


# --- 7. a tag that moved ----------------------------------------------------

@test("moved tag")
def test_moved_tag(work, c):
    origin = work / "origin"
    release(origin, "lib", "0.1.0")

    app = app_with(work / "app",
                   git_depends(("lib", origin, '(version-at-least "0.1")')))
    c.worked("the first build", run_bjo(app, "build"))
    artefact = app / "src" / "main.exe"
    artefact.unlink()

    # The same version, different code. This is what the lock exists for.
    write(origin / "src" / "core.bjo",
          '(import (std prelude))\n(export hello)\n'
          '(: hello (-> string))\n(defun (hello) "not what was locked")\n')
    git(origin, "add", "-A")
    git(origin, "commit", "--quiet", "-m", "sneaky")
    git(origin, "tag", "-d", "v0.1.0")
    git(origin, "tag", "-a", "v0.1.0", "-m", "moved")

    # The clone has to learn about the move, which is what a fetch is for.
    clone = next((app / ".bjo" / "git").iterdir())
    subprocess.run(GIT + ["--git-dir", str(clone), "fetch", "--tags", "--force", "--quiet"],
                   capture_output=True, text=True)

    moved = run_bjo(app, "fetch")
    c.failed("a tag that moved is refused", moved)
    c.says("and it says the tag no longer points at the locked commit", moved,
           "no longer points at the commit")
    c.that("and nothing was built", not artefact.exists())


# --- 8. --locked ------------------------------------------------------------

@test("locked")
def test_locked(work, c):
    origin = work / "origin"
    release(origin, "lib", "0.1.0")
    release(origin, "lib", "0.2.0")

    app = app_with(work / "app",
                   git_depends(("lib", origin, '(version-at-least "0.1")')))
    c.worked("the first build", run_bjo(app, "run"))

    unchanged = run_bjo(app, "build", "--locked")
    c.worked("--locked with nothing changed", unchanged)

    # Raising the requirement is a manifest change, which is the only thing
    # that changes what minimal version selection chooses.
    write(app / "manifest.bjodat",
          '(package\n  (name (app))\n  (version "0.1.0")\n' +
          git_depends(("lib", origin, '(version-at-least "0.2")')) + "  )\n")

    refused = run_bjo(app, "build", "--locked")
    c.failed("--locked after a manifest change is refused", refused)
    c.says("and it says what differs", refused, "lib) 0.2.0 (was 0.1.0)")
    c.says("and how to fix it", refused, "without --locked")

    updated = run_bjo(app, "run")
    c.worked("without --locked the lock is updated", updated)
    c.says("and the change is printed", updated, "(lib) 0.2.0 (was 0.1.0)")
    c.says("and the new version is what runs", updated, "lib 0.2.0")
    c.that("and the lock says so", '(version "0.2.0")' in (app / "bjo.lock").read_text())


# --- 9, 10, 11. what a fetched package may not do ---------------------------

@test("fetched packages refused")
def test_fetched_refused(work, c):
    one = work / "one"
    release(one, "dup", "1.0.0")
    two = work / "two"
    release(two, "dup", "2.0.0")

    middle = work / "middle"
    release(middle, "middle", "1.0.0",
            depends=git_depends(("dup", one, '(version-at-least "1.0")')))
    other = work / "other"
    release(other, "other", "1.0.0",
            depends=git_depends(("dup", two, '(version-at-least "1.0")')))

    # 9. Two URLs for one name.
    clash = app_with(work / "clash",
                     git_depends(("middle", middle, '(version-at-least "1.0")'),
                                 ("other", other, '(version-at-least "1.0")')),
                     uses=None)
    result = run_bjo(clash, "build")
    c.failed("one name from two repositories is refused", result)
    c.says("and both sources are named", result, "is given two different sources")

    # ...and the root manifest settling it.
    settled = app_with(work / "settled",
                       git_depends(("middle", middle, '(version-at-least "1.0")'),
                                   ("other", other, '(version-at-least "1.0")'),
                                   ("dup", one, '(version-at-least "1.0")')),
                       uses="dup")
    result = run_bjo(settled, "run")
    c.worked("unless the root manifest gives the name a source", result)
    c.says("and the root's repository is the one used", result, "dup 1.0.0")

    # 10. A repository whose manifest has another name.
    misnamed = work / "misnamed"
    release(misnamed, "actually", "1.0.0")
    wrong = app_with(work / "wrong",
                     git_depends(("expected", misnamed, '(version-at-least "1.0")')),
                     uses=None)
    result = run_bjo(wrong, "build")
    c.failed("a repository whose manifest has another name is refused", result)
    c.says("and it names both", result, "(actually)")

    # 11. A path source inside a fetched package.
    reaching = work / "reaching"
    release(reaching, "reaching", "1.0.0",
            depends='  (depends (package (name (lib)) (source (path (dir "../lib")))))\n')
    pathy = app_with(work / "pathy",
                     git_depends(("reaching", reaching, '(version-at-least "1.0")')),
                     uses=None)
    result = run_bjo(pathy, "build")
    c.failed("a path source inside a fetched package is refused", result)
    c.says("and it says whose disk that is", result, "may not")


# --- shared frameworks ------------------------------------------------------
#
# A .NET shared framework is a directory of assemblies the *host* loads, named
# in a manifest. What is checked here is the rule around it: a package may name
# types only from a framework it declares, may use values of any type that
# reaches it, and a program's runtimeconfig follows what its modules actually
# used rather than what anything declared.
#
# ASP.NET is the framework these use because it is the one a .NET SDK installs
# beside the runtime. Where it is not installed the whole group is skipped
# rather than faked: there is nothing here that a stub could answer for.

ASPNET = "Microsoft.AspNetCore.App"


def aspnet_installed():
    """Is there an ASP.NET runtime *and* a reference pack to compile against?"""
    dotnet = shutil.which("dotnet")
    if not dotnet:
        return False

    root = Path(dotnet).resolve().parent
    shared = root / "shared" / ASPNET
    pack = root / "packs" / f"{ASPNET}.Ref"
    return shared.is_dir() and any(shared.iterdir()) and pack.is_dir() and any(pack.iterdir())


def runtimeconfig_of(app):
    path = app / "src" / "main.runtimeconfig.json"
    return path.read_text() if path.exists() else ""


# A module that names an ASP.NET type, and one that names none. `StatusCodes`
# is a class of integer constants, which is the smallest thing a framework can
# be asked for: naming it is what needs declaring, and reading one proves the
# type resolved, compiled and loaded.
WEB_CORE = '''(import (std prelude))
(export ok-status headers header-count)

(import/extern
  (status-ok (: Microsoft.AspNetCore.Http.StatusCodes.Status200OK int #:get)))

(import/class
  (Headers (: Microsoft.AspNetCore.Http.HeaderDictionary (-> Headers))))

(: ok-status (-> int))
(defun (ok-status) status-ok)

;; A value of a framework type, for a package that does not declare the
;; framework to hold and hand back.
(: headers (-> Headers))
(defun (headers) (Headers.))

(: header-count (-> Headers int))
(defun (header-count h) (.-Count h))
'''

WEB_ROUTER = '''(import (std prelude))
(export route)

(: route (-> string string))
(defun (route path) (str "route:" path))
'''


@test("shared frameworks")
def test_frameworks(work, c):
    if not aspnet_installed():
        c.that(f"SKIPPED: no {ASPNET} runtime or reference pack on this machine", True)
        return

    # The standard library and `bjo` are shared by every build. Checked at the
    # end: no build here, with a framework or without, may make them stale.
    shared = [ROOT / "lib" / "std" / "prelude.dll", ROOT / "bjo" / "bjo.exe"]
    shared_before = [p.stat().st_mtime_ns for p in shared]

    # A library that declares ASP.NET, with one module that uses it and one
    # that does not.
    web = work / "web"
    write(web / "manifest.bjodat",
          f'(package\n  (name (fwweb))\n  (version "0.1.0")\n  (frameworks "{ASPNET}"))\n')
    write(web / "src" / "core.bjo", WEB_CORE)
    write(web / "src" / "router.bjo", WEB_ROUTER)

    # 15. Declare and use, in the package that declares it.
    #
    # `WebApplicationBuilder` is there for what its assembly references: the
    # dependency-injection abstractions, which are also a NuGet package. The
    # type loads only if the framework's own copy answers for that assembly,
    # so an older copy shipped next to the compiler makes naming it fail.
    own = work / "own"
    write(own / "manifest.bjodat",
          f'(package\n  (name (fwown))\n  (version "0.1.0")\n  (frameworks "{ASPNET}"))\n')
    write(own / "src" / "main.bjo",
          '(import (std prelude))\n'
          '(import/extern\n'
          '  (status-ok (: Microsoft.AspNetCore.Http.StatusCodes.Status200OK int #:get)))\n'
          '(import/class\n'
          '  (AppBuilder (: Microsoft.AspNetCore.Builder.WebApplicationBuilder)))\n'
          '(defun (main) (println (str "status " (int->string status-ok))) 0)\n')

    declared = run_bjo(own, "run")
    c.worked("a package that declares a framework may name its types", declared)
    c.says("and the program runs", declared, "status 200")
    c.that("the frameworks file says which package declared what",
           f"{own}\t{ASPNET}" in (own / ".bjo" / "frameworks").read_text(),
           (own / ".bjo" / "frameworks").read_text())
    c.that("and the runtimeconfig asks the host for both frameworks",
           '"frameworks"' in runtimeconfig_of(own) and ASPNET in runtimeconfig_of(own),
           runtimeconfig_of(own))
    c.that("the build record says what the package declared",
           f"framework {ASPNET}" in (own / "src" / "main.bjobuild").read_text())

    # 16 and 19. A package that declares nothing, depending on one that does:
    # it holds a framework value and passes it back without naming its type.
    app = work / "app"
    write(app / "manifest.bjodat",
          '(package\n  (name (fwapp))\n  (version "0.1.0")\n'
          '  (depends (package (name (fwweb)) (source (path (dir "../web"))))))\n')
    write(app / "src" / "main.bjo",
          '(import (std prelude))\n(import (fwweb core))\n'
          '(defun (main)\n'
          '  (def h (headers))\n'
          '  (println (str "status " (int->string (ok-status))\n'
          '                " headers " (int->string (header-count h))))\n'
          '  0)\n')

    through = run_bjo(app, "run")
    c.worked("a value of a framework type may cross a package boundary", through)
    c.says("and the program runs", through, "status 200 headers 0")
    c.that("the runtimeconfig takes the framework from the import's metadata",
           ASPNET in runtimeconfig_of(app), runtimeconfig_of(app))

    # 17. Only what is used: the pure module of the same package.
    plain = work / "plain"
    write(plain / "manifest.bjodat",
          '(package\n  (name (fwplain))\n  (version "0.1.0")\n'
          '  (depends (package (name (fwweb)) (source (path (dir "../web"))))))\n')
    write(plain / "src" / "main.bjo",
          '(import (std prelude))\n(import (fwweb router))\n'
          '(defun (main) (println (route "/x")) 0)\n')

    router = run_bjo(plain, "run")
    c.worked("a module of that package that uses no framework", router)
    c.says("and it runs", router, "route:/x")
    c.that("its program's runtimeconfig asks for no framework it does not need",
           ASPNET not in runtimeconfig_of(plain), runtimeconfig_of(plain))

    # 18. The naming check, in a graph where the framework is already loaded:
    # `(fwweb core)` is compiled first, so its assemblies are in the process.
    naming = app / "src" / "main.bjo"
    kept = naming.read_text()
    write(naming,
          '(import (std prelude))\n(import (fwweb core))\n'
          '(import/class (Ctx (: Microsoft.AspNetCore.Http.HttpContext)))\n'
          '(defun (main) (println (int->string (ok-status))) 0)\n')

    undeclared = run_bjo(app, "build")
    c.failed("naming a framework type without declaring it is refused", undeclared)
    c.says("and it names the framework", undeclared, f"is in the shared framework")
    c.says("and the package that has to declare it", undeclared, "(fwapp) does not declare")
    write(naming, kept)

    # 20. The hint, where nothing in the graph declares the framework at all.
    hint = work / "hint"
    write(hint / "manifest.bjodat",
          '(package\n  (name (fwhint))\n  (version "0.1.0"))\n')
    write(hint / "src" / "main.bjo",
          '(import (std prelude))\n'
          '(import/class (Ctx (: Microsoft.AspNetCore.Http.HttpContext)))\n'
          '(defun (main) 0)\n')

    hinted = run_bjo(hint, "build")
    c.failed("a framework type nothing declared is not found", hinted)
    c.says("and the error says where such types live", hinted,
           f"live in the shared framework {ASPNET}")

    # 21. Frameworks that cannot be declared.
    nope = work / "nope"
    write(nope / "manifest.bjodat",
          '(package\n  (name (fwnope))\n  (version "0.1.0")\n  (frameworks "Microsoft.Nope.App"))\n')
    write(nope / "src" / "main.bjo", '(import (std prelude))\n(defun (main) 0)\n')

    missing = run_bjo(nope, "build")
    c.failed("declaring a framework that is not installed is refused", missing)
    c.says("and it lists what is installed", missing, "Installed here:")

    write(nope / "manifest.bjodat",
          '(package\n  (name (fwnope))\n  (version "0.1.0")\n'
          '  (frameworks "Microsoft.NETCore.App"))\n')
    core = run_bjo(nope, "build")
    c.failed("declaring the framework every program already has is refused", core)
    c.says("and says why", core, "every program already has")

    # 22. Staleness: the declaration removed from the library's manifest.
    c.worked("the app builds while the library declares the framework",
             run_bjo(app, "build"))
    write(web / "manifest.bjodat",
          '(package\n  (name (fwweb))\n  (version "0.1.0"))\n')

    stale = run_bjo(app, "build")
    c.failed("removing the declaration makes the module that used it fail", stale)
    c.that("and it is not served from the last build",
           "Up to date" not in said(stale), said(stale)[-300:])
    c.says("the failure is about the framework type", stale, "Microsoft.AspNetCore.Http")

    write(web / "manifest.bjodat",
          f'(package\n  (name (fwweb))\n  (version "0.1.0")\n  (frameworks "{ASPNET}"))\n')
    c.worked("and putting it back builds again", run_bjo(app, "build"))
    c.says("and a build after that has nothing to do",
           run_bjo(app, "build"), "Up to date")

    # 23. A single file, with no project and no manifest at all.
    lone = work / "lone"
    lone.mkdir(parents=True, exist_ok=True)
    write(lone / "lone.bjo",
          '(import (std prelude))\n'
          '(import/extern\n'
          '  (status-ok (: Microsoft.AspNetCore.Http.StatusCodes.Status200OK int #:get)))\n'
          '(defun (main) (println (str "lone " (int->string status-ok))) 0)\n')

    compiler = Path(subprocess.run([str(ROOT / "build_compiler.sh"), "--path"],
                                   capture_output=True, text=True, check=True).stdout.strip())
    built = subprocess.run(["dotnet", str(compiler), "--framework", ASPNET, "lone.bjo"],
                           cwd=str(lone), capture_output=True, text=True, timeout=600)
    c.worked("--framework declares one for a single-file build", built)
    if (lone / "lone.exe").exists():
        ran = subprocess.run(["dotnet", "lone.exe"], cwd=str(lone),
                             capture_output=True, text=True, timeout=600)
        c.says("and the program runs", ran, "lone 200")

    # 24. A project with no framework anywhere in its graph is compiled exactly
    # as before: no file, no flag, and the runtimeconfig it always had.
    #
    # `plain` will not do for this, and the reason is the design: it depends on
    # a package that *does* declare one, so the file exists and names that
    # package — the declaration belongs to the graph, not to the program.
    quiet = work / "quiet"
    write(quiet / "manifest.bjodat",
          '(package\n  (name (fwquiet))\n  (version "0.1.0"))\n')
    write(quiet / "src" / "main.bjo",
          '(import (std prelude))\n(defun (main) (println "quiet") 0)\n')

    c.worked("a project with no framework anywhere builds", run_bjo(quiet, "build"))
    c.that("and gets no frameworks file at all",
           not (quiet / ".bjo" / "frameworks").exists())
    c.that("its build record names no framework",
           not any(line.startswith("framework")
                   for line in (quiet / "src" / "main.bjobuild").read_text().splitlines()),
           (quiet / "src" / "main.bjobuild").read_text())
    c.that("and its runtimeconfig is the single-framework one it always was",
           '"framework": {' in runtimeconfig_of(quiet), runtimeconfig_of(quiet))

    # 25. Declarations, and `--framework`, apply to the packages of a build and
    # never to the standard library. If they did, each build here would
    # rebuild it, and the next `bjo` would rebuild itself.
    c.that("no build rebuilt the standard library or bjo",
           [p.stat().st_mtime_ns for p in shared] == shared_before,
           ", ".join(str(p) for p, before in zip(shared, shared_before)
                     if p.stat().st_mtime_ns != before))


# ---------------------------------------------------------------------------
# NuGet packages
# ---------------------------------------------------------------------------
#
# Offline: the packages are made here with `dotnet pack` into a folder feed,
# and every project gets a NuGet.config that clears the sources and names only
# that folder. They are restored into a package cache of their own
# (`NUGET_PACKAGES`), so a test package never reaches the user's cache and a
# rebuilt one is never shadowed by an old copy there.
#
# `BJO_TEST_ONLINE=1` adds two tests that fetch Npgsql from nuget.org.

GREETER = "Bjo.TestGreeter"
NATIVE = "Bjo.TestNative"

GREETER_CS = '''namespace BjoTest {
    public static class Greeter {
        public static string Hello(string who) => "hello, " + who + " from VERSION";
    }
}
'''

GREETER_MAIN = '''(import (std prelude))

(import/extern
  (hello (: BjoTest.Greeter.Hello (-> string string))))

(defun (main) (println (hello "bjo")) 0)
'''


def pack(src, feed, package_id, version, code, items=""):
    """A package `package_id` `version` in the folder feed."""
    project = src / f"{package_id}-{version}"
    write(project / f"{package_id}.csproj",
          '<Project Sdk="Microsoft.NET.Sdk">\n'
          '  <PropertyGroup>\n'
          '    <TargetFramework>net8.0</TargetFramework>\n'
          f'    <PackageId>{package_id}</PackageId>\n'
          f'    <Version>{version}</Version>\n'
          '    <Authors>bjo tests</Authors>\n'
          '  </PropertyGroup>\n'
          f'  <ItemGroup>{items}</ItemGroup>\n'
          '</Project>\n')
    write(project / "Code.cs", code)
    result = subprocess.run(
        ["dotnet", "pack", str(project), "-o", str(feed), "-nologo",
         "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
         "-p:ImportDirectoryPackagesProps=false"],
        capture_output=True, text=True, timeout=600)
    if result.returncode != 0:
        raise RuntimeError(f"dotnet pack {package_id} {version}: {said(result)[-800:]}")


NATIVE_CS = '''namespace BjoTest {
    public static class Native {
        [System.Runtime.InteropServices.DllImport("bjonative")]
        private static extern int bjo_answer();
        public static int Answer() => bjo_answer();
    }
}
'''


def native_rid():
    """The portable RID NuGet packages are published for, on this machine."""
    arch = {"x86_64": "x64", "amd64": "x64", "aarch64": "arm64", "arm64": "arm64"}.get(
        platform.machine().lower(), platform.machine().lower())
    system = {"Linux": "linux", "Darwin": "osx", "Windows": "win"}.get(platform.system(), "linux")
    return f"{system}-{arch}"


def make_feed(work):
    """The folder feed, and the environment every NuGet test runs bjo with.

    `Bjo.TestNative` calls into a native library it carries for this machine's
    RID, beside a decoy for another RID. With a C compiler the library is real
    and answers 42; without one it is a placeholder, and only the build is
    tested.
    """
    feed = work / "feed"
    src = work / "feed-src"
    feed.mkdir(parents=True, exist_ok=True)
    rid = native_rid()
    suffix = {"linux": ".so", "osx": ".dylib", "win": ".dll"}[rid.split("-")[0]]
    prefix = "" if suffix == ".dll" else "lib"
    native_file = src / f"{prefix}bjonative{suffix}"
    c_source = write(src / "bjonative.c", "int bjo_answer(void) { return 42; }\n")
    compiler = shutil.which("cc")
    real = compiler is not None and subprocess.run(
        [compiler, "-shared", "-fPIC", "-o", str(native_file), str(c_source)],
        capture_output=True).returncode == 0
    if not real:
        write(native_file, "not really a library\n")
    decoy = write(src / "decoy" / "libbjonative.so", "the wrong platform\n")
    decoy_rid = "linux-arm" if rid != "linux-arm" else "linux-x64"

    # Three projects in directories of their own, so they are packed at the
    # same time.
    with ThreadPoolExecutor() as pool:
        packed = [pool.submit(pack, src, feed, GREETER, version,
                              GREETER_CS.replace("VERSION", version))
                  for version in ("1.0.0", "1.1.0")]
        packed.append(pool.submit(
            pack, src, feed, NATIVE, "1.0.0", NATIVE_CS,
            items=f'<None Include="{native_file}" Pack="true" PackagePath="runtimes/{rid}/native/" />'
                  f'<None Include="{decoy}" Pack="true" PackagePath="runtimes/{decoy_rid}/native/" />'))
        for p in packed:
            p.result()
    # The ReadyToRun copies of the packages go to $XDG_CACHE_HOME/bjolang/r2r.
    return feed, {"NUGET_PACKAGES": str(work / "nuget-cache"),
                  "XDG_CACHE_HOME": str(work / "cache")}, real


def nuget_config(directory, feed):
    write(Path(directory) / "NuGet.config",
          '<?xml version="1.0" encoding="utf-8"?>\n<configuration>\n  <packageSources>\n'
          f'    <clear />\n    <add key="local" value="{feed}" />\n'
          '  </packageSources>\n</configuration>\n')


def nuget_app(directory, feed, packages, name="ngapp", main=GREETER_MAIN, extra=""):
    """A project whose manifest names `packages`, as (id, version) pairs."""
    clauses = " ".join(f'(nuget (id "{i}") (version "{v}"))' for i, v in packages)
    manifest = f'(package\n  (name ({name}))\n  (version "0.1.0")\n{extra}'
    if packages:
        manifest += f"  (packages {clauses})\n"
    write(Path(directory) / "manifest.bjodat", manifest + "  )\n")
    write(Path(directory) / "src" / "main.bjo", main)
    nuget_config(directory, feed)
    return Path(directory)


def restore_mark(app):
    """When the last restore ran, or None if none ever did.

    A shim `dotnet` on PATH cannot show this: .NET's `Process.Start` looks in
    the running host's own directory before PATH, so bjo's children never reach
    it. Every restore truncates the file MSBuild's stderr goes to, so its
    modification time changes exactly when a restore runs.
    """
    marker = Path(app) / ".bjo" / "nuget" / "root" / "msbuild-stderr.txt"
    return marker.stat().st_mtime_ns if marker.exists() else None


@test("nuget packages")
def test_nuget(work, c):
    if not shutil.which("dotnet"):
        c.that("SKIPPED: no dotnet on PATH", True)
        return

    feed, env, real_native = make_feed(work)

    # 1. No packages: nothing is restored, and nothing needs a dotnet. The
    # launcher is started by absolute path, with a PATH that has no dotnet on
    # it; `fetch` prepares the project without compiling it.
    plain = nuget_app(work / "plain", feed, [],
                      main='(import (std prelude))\n(defun (main) (println "plain") 0)\n')
    empty = work / "empty-path"
    empty.mkdir(exist_ok=True)
    dotnet = shutil.which("dotnet")
    no_path = {**os.environ, **env, "PATH": str(empty), "BJO_ROOT": str(ROOT)}
    fetched = subprocess.run([dotnet, str(ROOT / "bjo" / "bjo.exe"), "fetch"], cwd=str(plain),
                             capture_output=True, text=True, timeout=600, env=no_path)
    c.worked("a project with no packages is prepared with no dotnet on PATH", fetched)
    c.says("a project with no packages builds and runs", run_bjo(plain, "run", env=env), "plain")
    c.that("and has no .bjo/nuget", not (plain / ".bjo" / "nuget").exists())

    # 2. A package's type, used from Bjolang.
    app = nuget_app(work / "app", feed, [(GREETER, "1.0.0")])
    built = run_bjo(app, "build", env=env)
    c.worked("a project with a package builds", built)
    exe = app / "src" / "main.exe"
    if exe.exists():
        ran = subprocess.run(["dotnet", str(exe)], cwd=str(work), capture_output=True,
                             text=True, timeout=600)
        c.says("and runs from another directory", ran, "hello, bjo from 1.0.0")
    runtime = app / ".bjo" / "nuget" / "root" / "runtime.txt"
    c.that("runtime.txt names the package's assembly",
           runtime.exists() and "Bjo.TestGreeter.dll" in runtime.read_text())

    # 3. The lock file, and a warm build that starts no restore.
    lock = app / "packages.lock.json"
    c.that("packages.lock.json is written at the project root", lock.exists())
    c.that("and names the package", lock.exists() and GREETER in lock.read_text())
    restored = restore_mark(app)
    again = run_bjo(app, "build", env=env)
    c.says("an unchanged second build is up to date", again, "Up to date")
    c.that("and starts no restore", restore_mark(app) == restored)

    # ReadyToRun: the program loads a precompiled copy of the package's
    # assembly from the cache, and `(precompile #f)` keeps the copy as IL.
    r2r = app / ".bjo" / "nuget" / "root" / "r2r.txt"
    copies = [line.split("\t") for line in r2r.read_text().splitlines()] if r2r.exists() else []
    greeter = [copy for original, copy in copies if original.endswith("Bjo.TestGreeter.dll")]
    c.that("r2r.txt maps the package's assembly to a copy in the cache",
           len(greeter) == 1 and greeter[0].startswith(str(work / "cache")))
    source = Path(greeter[0] + ".source") if greeter else work / "missing"
    c.that("and the copy is precompiled", source.exists() and source.read_text().startswith("r2r "))
    record = app / "src" / "main.bjobuild"
    linked = [os.path.normpath(os.path.join(record.parent, line.split(" ", 2)[2]))
              for line in (record.read_text().splitlines() if record.exists() else [])
              if line.startswith("link ") and line.count(" ") >= 2]
    c.that("the program links the copy",
           bool(greeter) and os.path.normpath(greeter[0]) in linked)
    manifest = app / "manifest.bjodat"
    manifest.write_text(manifest.read_text().replace('(version "1.0.0"))',
                                                     '(version "1.0.0") (precompile #f))'))
    c.says("a package with (precompile #f) builds and runs",
           run_bjo(app, "run", env=env), "hello, bjo from 1.0.0")
    c.that("and its copy is IL", source.exists() and source.read_text().startswith("il "))
    nuget_app(app, feed, [(GREETER, "1.0.0")])
    c.worked("without it the program builds", run_bjo(app, "build", env=env))
    c.that("and the copy is precompiled again", source.exists() and source.read_text().startswith("r2r "))

    # A cleared package cache is a restore to redo, not a build that fails.
    shutil.rmtree(work / "nuget-cache")
    c.says("a cleared package cache is restored again",
           run_bjo(app, "run", env=env), "hello, bjo from 1.0.0")
    c.that("with a restore", restore_mark(app) != restored)

    # 4. --locked, after the manifest asks for another version.
    nuget_app(app, feed, [(GREETER, "1.1.0")])
    locked = run_bjo(app, "build", "--locked", env=env)
    c.failed("--locked refuses a lock file the manifest no longer matches", locked)
    c.says("with NuGet's code", locked, "NU1004")
    c.says("and the hint", locked, "without --locked")
    updated = run_bjo(app, "run", env=env)
    c.says("without --locked the lock is updated and the new version runs",
           updated, "hello, bjo from 1.1.0")
    c.that("and the lock says 1.1.0", '"resolved": "1.1.0"' in lock.read_text())
    c.worked("--locked accepts a lock that matches", run_bjo(app, "build", "--locked", env=env))

    # Removing the packages makes the program stale, although no file it read
    # is newer.
    nuget_app(app, feed, [], main='(import (std prelude))\n(defun (main) (println "none") 0)\n')
    c.says("taking the packages out rebuilds the program", run_bjo(app, "run", env=env), "none")
    nuget_app(app, feed, [(GREETER, "1.1.0")], main=GREETER_MAIN)
    c.says("and putting them back rebuilds it again",
           run_bjo(app, "run", env=env), "hello, bjo from 1.1.0")

    # 5. A package that does not exist.
    unknown = nuget_app(work / "unknown", feed, [("Bjo.DoesNotExist", "1.0.0")])
    missing = run_bjo(unknown, "build", env=env)
    c.failed("an unknown package is refused", missing)
    c.says("with NuGet's code", missing, "NU1101")
    c.says("and the hint", missing, "Check the package name and version")

    # 6. Native assets: the library for this machine's RID is loaded, from the
    # package cache, by a program started from another directory.
    native_main = '''(import (std prelude))

(import/extern
  (answer (: BjoTest.Native.Answer (-> int))))

(defun (main) (println #"answer ${(answer)}") 0)
'''
    native = nuget_app(work / "native", feed, [(NATIVE, "1.0.0")], main=native_main)
    native_built = run_bjo(native, "build", env=env)
    c.worked("a package with native assets builds", native_built)
    listed = native / ".bjo" / "nuget" / "root" / "native.txt"
    c.that("native.txt lists every RID's asset",
           listed.exists() and native_rid() in listed.read_text() and "linux-arm" in listed.read_text())
    native_exe = native / "src" / "main.exe"
    if real_native and native_exe.exists():
        ran = subprocess.run(["dotnet", str(native_exe)], cwd=str(work), capture_output=True,
                             text=True, timeout=600)
        c.says("and the program calls into this machine's native library", ran, "answer 42")
    elif not real_native:
        c.that("SKIPPED calling the native library: no C compiler", True)

    # 7. A dependency that declares packages. Its package reaches the build,
    # and a declaration of the same package in the project itself wins.
    lib = work / "nglib"
    write(lib / "manifest.bjodat",
          '(package\n  (name (nglib))\n  (version "0.1.0")\n'
          f'  (packages (nuget (id "{GREETER}") (version "1.0.0"))))\n')
    write(lib / "src" / "core.bjo",
          '(import (std prelude))\n(export greet)\n'
          '(import/extern (hello (: BjoTest.Greeter.Hello (-> string string))))\n'
          '(: greet (-> string))\n(defun (greet) (hello "lib"))\n')
    user_main = '(import (std prelude))\n(import (nglib core))\n(defun (main) (println (greet)) 0)\n'
    depends = '  (depends (package (name (nglib)) (source (path (dir "../nglib")))))\n'
    user = nuget_app(work / "user", feed, [], main=user_main, extra=depends)
    c.says("a dependency's packages reach the program", run_bjo(user, "run", env=env),
           "hello, lib from 1.0.0")
    c.that("through a generated project of its own",
           (user / ".bjo" / "nuget" / "packages" / "nglib" / "BjoPackage.nglib.csproj").exists())
    user_lock = user / "packages.lock.json"
    c.that("and the lock file names the package",
           user_lock.exists() and GREETER in user_lock.read_text())
    nuget_app(user, feed, [(GREETER, "1.1.0")], main=user_main, extra=depends)
    c.says("the project's own declaration of the package wins",
           run_bjo(user, "run", env=env), "hello, lib from 1.1.0")

    # A dependency listing a package twice is refused, naming its manifest.
    write(lib / "manifest.bjodat",
          '(package\n  (name (nglib))\n  (version "0.1.0")\n'
          f'  (packages (nuget (id "{GREETER}") (version "1.0.0"))'
          f' (nuget (id "{GREETER.lower()}") (version "1.0.0"))))\n')
    dup_dep = run_bjo(user, "build", env=env)
    c.failed("a dependency listing a package twice is refused", dup_dep)
    c.says("naming its manifest", dup_dep, str(lib / "manifest.bjodat"))

    # The same package twice.
    twice = nuget_app(work / "twice", feed, [(GREETER, "1.0.0"), ("bjo.testgreeter", "1.1.0")])
    dup = run_bjo(twice, "build", env=env)
    c.failed("a package listed twice is refused", dup)
    c.says("and it says so", dup, "listed twice")

    # Packages, and no dotnet on PATH.
    fresh = nuget_app(work / "no-dotnet", feed, [(GREETER, "1.0.0")])
    no_sdk = subprocess.run([dotnet, str(ROOT / "bjo" / "bjo.exe"), "build"],
                            cwd=str(fresh), capture_output=True, text=True, timeout=600,
                            env=no_path)
    c.failed("packages without a dotnet on PATH are refused", no_sdk)
    c.says("and the error says what is missing", no_sdk, "needs the .NET SDK's 'dotnet' command")

    # 8. A Directory.Packages.props above the project turns on central package
    # management, which refuses a Version on a PackageReference. The generated
    # project does not import it.
    central = work / "central"
    write(central / "Directory.Packages.props",
          '<Project>\n  <PropertyGroup>\n'
          '    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n'
          '  </PropertyGroup>\n</Project>\n')
    write(central / "Directory.Build.props",
          '<Project>\n  <PropertyGroup>\n'
          '    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n'
          '  </PropertyGroup>\n</Project>\n')
    inside = nuget_app(central / "app", feed, [(GREETER, "1.0.0")])
    c.says("a Directory.Packages.props above the project does not break the restore",
           run_bjo(inside, "run", env=env), "hello, bjo from 1.0.0")

    if os.environ.get("BJO_TEST_ONLINE") != "1":
        c.that("SKIPPED online tests: set BJO_TEST_ONLINE=1 to fetch Npgsql", True)
        return

    # 9. Online: the Npgsql program.
    npgsql_main = '''(import (std prelude))

(import/class
  (Builder (: Npgsql.NpgsqlConnectionStringBuilder (-> string Builder))))

(import/extern
  (csb-database (: Npgsql.NpgsqlConnectionStringBuilder.Database (-> Builder string) #:get)))

(defun (main)
  (println (csb-database (Builder. "Host=localhost;Database=shop")))
  0)
'''
    shop = work / "shop"
    write(shop / "manifest.bjodat",
          '(package\n  (name (shop))\n  (version "0.1.0")\n'
          '  (packages (nuget (id "Npgsql") (version "9.0.3"))))\n')
    write(shop / "src" / "main.bjo", npgsql_main)
    c.says("online: the Npgsql program runs", run_bjo(shop, "run"), "shop")

    # 10. Online: a shared framework that already has a package's dependency.
    logging = "Microsoft.Extensions.Logging.Abstractions.dll"
    shop_runtime = shop / ".bjo" / "nuget" / "root" / "runtime.txt"
    c.that("without ASP.NET, Npgsql brings Logging.Abstractions",
           logging in shop_runtime.read_text(), shop_runtime.read_text())
    if aspnet_installed():
        write(shop / "manifest.bjodat",
              '(package\n  (name (shop))\n  (version "0.1.0")\n'
              f'  (frameworks "{ASPNET}")\n'
              '  (packages (nuget (id "Npgsql") (version "9.0.3"))))\n')
        c.says("online: with ASP.NET the program still runs", run_bjo(shop, "run"), "shop")
        c.that("and the framework's Logging.Abstractions wins over the package's",
               logging not in shop_runtime.read_text(), shop_runtime.read_text())


# ---------------------------------------------------------------------------
# C# glue
# ---------------------------------------------------------------------------
#
# A package's `(csharp "glue")`: C# sources that bjo compiles into an assembly
# of the package's own, against its NuGet packages and the Bjolang runtime.

GLUE_CS = '''using BjoString;

namespace GlueTest;

public static class Numbers {
    // A Bjolang Option, made in C#, from a Bjolang string.
    public static BjolangRuntime.Option<long> ParseLong(Utf8String s) =>
        long.TryParse(s.ToString(), out var n) ? BjolangRuntime.Some(n) : BjolangRuntime.None<long>();

    // A span, which Bjolang cannot use, used inside the glue.
    public static long Sum(long[] xs) {
        System.ReadOnlySpan<long> span = xs;
        long total = 0;
        foreach (var x in span) total += x;
        return total;
    }
}
'''

GLUE_MAIN = '''(import (std prelude))

(import/extern
  (parse-long (: GlueTest.Numbers.ParseLong (-> string (Option long))))
  (sum (: GlueTest.Numbers.Sum (-> (Array long) long))))

(defun (main)
  (println (written (parse-long "42")))
  (println (written (parse-long "nope")))
  (println (long->string (sum (vec->array [1L 2L 3L]))))
  0)
'''


def glue_app(directory, feed, cs=GLUE_CS, main=GLUE_MAIN, name="glueapp", extra=""):
    """A project with `(csharp "glue")` and one C# file in glue/."""
    directory = Path(directory)
    write(directory / "manifest.bjodat",
          f'(package\n  (name ({name}))\n  (version "0.1.0")\n{extra}  (csharp "glue"))\n')
    write(directory / "glue" / "Glue.cs", cs)
    write(directory / "src" / "main.bjo", main)
    nuget_config(directory, feed)
    return directory


@test("csharp glue")
def test_csharp_glue(work, c):
    if not shutil.which("dotnet"):
        c.that("SKIPPED: no dotnet on PATH", True)
        return

    feed, env, _ = make_feed(work)

    # 1. Glue that answers a Bjolang Option and takes a Bjolang string.
    app = glue_app(work / "app", feed)
    ran = run_bjo(app, "run", env=env)
    c.says("glue answers a Bjolang Option", ran, "(Some 42L)")
    c.says("and None", ran, "None")
    c.says("and uses a span inside", ran, "6")
    root = app / ".bjo" / "nuget" / "root"
    for listed in ("compile.txt", "runtime.txt"):
        text = (root / listed).read_text() if (root / listed).exists() else ""
        c.that(f"{listed} names the glue's assembly", "BjoGlue.glueapp.dll" in text, text)
        c.that(f"and not the runtime's", "BjolangRuntime.dll" not in text, text)

    # 2. Nothing changed: no restore, and no build of the glue.
    restored = restore_mark(app)
    again = run_bjo(app, "build", env=env)
    c.says("an unchanged second build is up to date", again, "Up to date")
    c.that("and starts no restore", restore_mark(app) == restored)

    # 3. A change to the glue alone rebuilds it, and the program against it:
    # a method that lost a parameter is a compile error, not a crash.
    glue_app(app, feed, cs=GLUE_CS.replace("(long[] xs)", "(long[] xs, long start)"))
    changed = run_bjo(app, "build", env=env)
    c.failed("a glue whose method changed makes the program stale", changed)
    c.says("and its call a compile error", changed, "takes 2 argument(s), but was given 1")
    glue_app(app, feed)
    c.says("putting it back builds and runs again", run_bjo(app, "run", env=env), "(Some 42L)")

    # 4. Glue that does not compile.
    glue_app(app, feed, cs=GLUE_CS.replace("long total = 0;", "long total = 0"))
    broken = run_bjo(app, "build", env=env)
    c.failed("glue that does not compile is refused", broken)
    c.says("naming the package", broken, "the C# glue of (glueapp) does not compile")
    c.says("and the C# compiler's error, with file and line", broken, "Glue.cs(13,")
    c.says("and its code", broken, "error CS1002")
    glue_app(app, feed)
    c.says("and fixing it is a build that works", run_bjo(app, "run", env=env), "6")

    # 5. A dependency with glue that uses a NuGet package of its own. The
    # program names neither the glue nor the package.
    lib = work / "gluelib"
    write(lib / "manifest.bjodat",
          '(package\n  (name (gluelib))\n  (version "0.1.0")\n'
          f'  (packages (nuget (id "{GREETER}") (version "1.0.0")))\n'
          '  (csharp "glue"))\n')
    write(lib / "glue" / "Shout.cs",
          'namespace GlueLib;\n'
          'public static class Shout {\n'
          '    public static BjoString.Utf8String Greet(BjoString.Utf8String who) =>\n'
          '        BjoString.Utf8String.FromUtf16(BjoTest.Greeter.Hello(who.ToString()).ToUpperInvariant());\n'
          '}\n')
    write(lib / "src" / "core.bjo",
          '(import (std prelude))\n(export shout)\n'
          '(import/extern (greet (: GlueLib.Shout.Greet (-> string string))))\n'
          '(: shout (-> string))\n(defun (shout) (greet "lib"))\n')
    user = work / "user"
    write(user / "manifest.bjodat",
          '(package\n  (name (user))\n  (version "0.1.0")\n'
          '  (depends (package (name (gluelib)) (source (path (dir "../gluelib"))))))\n')
    write(user / "src" / "main.bjo",
          '(import (std prelude))\n(import (gluelib core))\n(defun (main) (println (shout)) 0)\n')
    nuget_config(user, feed)
    # The dependency restores its own packages, from its own feeds.
    nuget_config(lib, feed)
    c.says("a dependency's glue, and the package it uses, reach the program",
           run_bjo(user, "run", env=env), "HELLO, LIB FROM 1.0.0")
    c.that("through a glue project of its own",
           (user / ".bjo" / "nuget" / "glue" / "gluelib" / "BjoGlue.gluelib.csproj").exists())
    user_lock = user / "packages.lock.json"
    c.that("and the lock file names the glue's package",
           user_lock.exists() and GREETER in user_lock.read_text())

    # The dependency's modules are built under its own packages, not the
    # user's, so neither project's build makes the other's stale.
    lib_dll = lib / "src" / "core.dll"
    lib_at = lib_dll.stat().st_mtime_ns if lib_dll.exists() else 0
    own = run_bjo(lib, "build", env=env)
    c.that("the dependency's own build compiles nothing the user's build built",
           own.returncode == 0 and lib_dll.exists() and lib_dll.stat().st_mtime_ns == lib_at,
           said(own))
    again = run_bjo(user, "run", env=env)
    c.that("and the user's next build compiles nothing of the dependency",
           lib_dll.stat().st_mtime_ns == lib_at and "Built library" not in said(again),
           said(again))

    # 6. A published program loads the glue from beside it.
    published = work / "glue-published"
    c.worked("a program with glue publishes",
             run_bjo(app, "publish", "-o", str(published), env=env))
    exe = published / "main.exe"
    if exe.exists():
        ran = subprocess.run(["dotnet", str(exe)], cwd=str(work), capture_output=True,
                             text=True, timeout=600)
        c.says("and the published program uses it", ran, "(Some 42L)")

    # 7. Glue, and no dotnet on PATH.
    fresh = glue_app(work / "no-dotnet", feed)
    empty = work / "empty-path"
    empty.mkdir(exist_ok=True)
    no_path = {**os.environ, **env, "PATH": str(empty), "BJO_ROOT": str(ROOT)}
    no_sdk = subprocess.run([shutil.which("dotnet"), str(ROOT / "bjo" / "bjo.exe"), "build"],
                            cwd=str(fresh), capture_output=True, text=True, timeout=600,
                            env=no_path)
    c.failed("glue without a dotnet on PATH is refused", no_sdk)
    c.says("and the error says what is missing", no_sdk, "has C# glue, and compiling it needs")


# ---------------------------------------------------------------------------
# Running the suite
# ---------------------------------------------------------------------------

# --- publish -----------------------------------------------------------------

# A module that reads data/greeting.txt beside its package's src/, found from
# its own dll, the way a package with resources finds them.
GREETER_CORE = (
    '(import (std prelude))\n(export greeting)\n'
    '(import/extern\n'
    '  (clr-this-assembly (: System.Reflection.Assembly.GetExecutingAssembly'
    ' (-> System.Reflection.Assembly)))\n'
    '  (clr-location (: System.Reflection.Assembly.Location'
    ' (-> System.Reflection.Assembly string) #:get))\n'
    '  (clr-directory-of (: System.IO.Path.GetDirectoryName (-> string string))))\n'
    '(: greeting (-> string))\n'
    '(defun (greeting)\n'
    '  (def dll (clr-location (clr-this-assembly)))\n'
    '  (string-trim (raise-err (file-read-text (path-combine (clr-directory-of dll) ".." "data" "greeting.txt")))))\n')


def has_native_code(path):
    """Whether the assembly at `path` is ReadyToRun: its CLI header names a
    managed native header."""
    import struct
    data = Path(path).read_bytes()
    pe = struct.unpack_from("<I", data, 0x3c)[0]
    magic = struct.unpack_from("<H", data, pe + 24)[0]
    directories = pe + 24 + (96 if magic == 0x10b else 112)
    rva, size = struct.unpack_from("<II", data, directories + 14 * 8)
    if not size:
        return False
    sections = struct.unpack_from("<H", data, pe + 6)[0]
    optional = struct.unpack_from("<H", data, pe + 20)[0]
    for i in range(sections):
        virtual_size, address, _, raw = struct.unpack_from("<IIII", data, pe + 24 + optional + 40 * i + 8)
        if address <= rva < address + max(virtual_size, 1):
            return struct.unpack_from("<I", data, rva - address + raw + 68)[0] > 0
    return False


@test("publish")
def test_publish(work, c):
    greeter = work / "greeter"
    write(greeter / "manifest.bjodat",
          '(package\n  (name (greeter))\n  (version "0.1.0")\n  (resources "data"))\n')
    write(greeter / "data" / "greeting.txt", "hello from a resource\n")
    write(greeter / "src" / "core.bjo", GREETER_CORE)

    app = work / "app"
    write(app / "manifest.bjodat",
          '(package\n  (name (app))\n  (version "0.1.0")\n'
          '  (depends (package (name (greeter)) (source (path (dir "../greeter"))))))\n')
    write(app / "src" / "main.bjo",
          '(import (std prelude))\n(import (greeter core))\n'
          '(defun (main) (println (greeting)) 0)\n')

    out = app / "publish"
    published = run_bjo(app, "publish")
    c.worked("a project publishes", published)
    c.says("and says how to run it", published, "dotnet")
    for made in ("main.exe", "main.runtimeconfig.json", "main.bjolinks",
                 "packages/greeter/src/core.dll", "packages/greeter/data/greeting.txt",
                 "lib/std/prelude.dll", "runtime/BjolangRuntime.dll"):
        c.that(f"the output has {made}", (out / made).exists())
    table = (out / "main.bjolinks").read_text() if (out / "main.bjolinks").exists() else ""
    c.that("the table names only paths inside the output",
           table and all(not line.split("\t")[2].startswith("/") for line in table.splitlines()), table)
    c.that("and no build records are copied", not list(out.rglob("*.bjobuild")))
    # The builds are IL, so that a rebuild runs no crossgen2. The published
    # copies are precompiled.
    c.that("the build of a dependency's module is IL",
           not has_native_code(greeter / "src" / "core.dll"))
    for made in ("main.exe", "packages/greeter/src/core.dll"):
        c.that(f"the published {made} is precompiled",
               (out / made).exists() and has_native_code(out / made))

    # Moved elsewhere, and with the package it was built from gone, it still
    # runs and still finds its resource: everything it loads is inside.
    moved = work / "elsewhere" / "published"
    moved.parent.mkdir(parents=True)
    out.rename(moved)
    greeter.rename(work / "greeter-gone")
    ran = subprocess.run(["dotnet", str(moved / "main.exe")], cwd=str(work),
                         capture_output=True, text=True, timeout=600)
    c.worked("the published program runs after being moved", ran)
    c.says("and reads the resource it was published with", ran, "hello from a resource")
    (work / "greeter-gone").rename(greeter)

    # Publishing again replaces what an earlier publish made, and nothing else.
    again = run_bjo(app, "publish", "-o", str(moved))
    c.worked("publishing over an earlier publish replaces it", again)
    mine = work / "mine"
    write(mine / "important.txt", "keep me")
    refused = run_bjo(app, "publish", "-o", str(mine))
    c.failed("a directory bjo publish did not make is refused", refused)
    c.says("and the message says so", refused, "did not make it")
    c.that("and its files are untouched", (mine / "important.txt").read_text() == "keep me")

    # A resource that is not there, or not inside the package.
    write(greeter / "manifest.bjodat",
          '(package\n  (name (greeter))\n  (version "0.1.0")\n  (resources "data" "missing"))\n')
    missing = run_bjo(app, "publish", "-o", str(moved))
    c.failed("a missing resource is an error", missing)
    c.says("naming the resource", missing, '"missing"')
    c.that("and the earlier output is left as it was", (moved / "main.exe").exists())
    write(greeter / "manifest.bjodat",
          '(package\n  (name (greeter))\n  (version "0.1.0")\n  (resources "../app"))\n')
    outside = run_bjo(app, "publish", "-o", str(moved))
    c.failed("a resource outside the package is refused", outside)
    c.says("as not a path inside it", outside, "not a path inside the package")
    write(greeter / "manifest.bjodat",
          '(package\n  (name (greeter))\n  (version "0.1.0")\n  (resources "data"))\n')

    # --whole-stdlib: the whole standard library, sources and docs, without records.
    whole = work / "whole"
    whole_stdlib = run_bjo(app, "publish", "--whole-stdlib", "-o", str(whole))
    c.worked("--whole-stdlib publishes", whole_stdlib)
    c.that("with the standard library's sources",
           (whole / "lib" / "std" / "prelude.bjo").exists()
           and (whole / "lib" / "std" / "random.dll").exists())
    c.that("and still no build records", not list(whole.rglob("*.bjobuild")))

    # A single file, outside any project.
    lone = work / "lone"
    write(lone / "lone.bjo", '(import (std prelude))\n(defun (main) (println "lone and published") 0)\n')
    single = run_bjo(lone, "publish", "-o", str(lone / "out"), "lone.bjo")
    c.worked("a single file publishes", single)
    lone_ran = subprocess.run(["dotnet", str(lone / "out" / "lone.exe")], cwd=str(work),
                              capture_output=True, text=True, timeout=600)
    c.says("and runs", lone_ran, "lone and published")

    # What publish refuses.
    c.failed("-o is refused by build", run_bjo(app, "build", "-o", "x"))
    c.failed("-d is refused by publish", run_bjo(app, "publish", "-d"))
    library = make_package(work / "library", "library", "0.1.0")
    c.failed("a library is refused", run_bjo(library, "publish"))


# ---------------------------------------------------------------------------
# Runtime settings
# ---------------------------------------------------------------------------

GC_MAIN = '''(import (std prelude))
(import/extern (server-gc? (: System.Runtime.GCSettings.IsServerGC bool #:get)))
(defun (main) (println (if server-gc? "server" "workstation")) 0)
'''


def runtime_manifest(app, settings):
    clause = f"\n  (runtime {settings})" if settings else ""
    write(app / "manifest.bjodat",
          f'(package\n  (name (rtapp))\n  (version "0.1.0"){clause})\n')


@test("runtime settings")
def test_runtime(work, c):
    app = work / "app"
    write(app / "src" / "main.bjo", GC_MAIN)
    runtime_manifest(app, "(gc-server #t) (tiered-pgo #f)")

    c.says("(runtime (gc-server #t)) gives the program server GC", run_bjo(app, "run"), "server")
    config = runtimeconfig_of(app)
    c.that("the runtimeconfig has the settings",
           '"System.GC.Server": true' in config and '"System.Runtime.TieredPGO": false' in config,
           config)
    c.that("server GC turns the GC's dynamic adaptation off by default",
           '"System.GC.DynamicAdaptationMode": 0' in config, config)
    c.says("a build after that has nothing to do", run_bjo(app, "build"), "Up to date")

    out = work / "out"
    c.worked("publish", run_bjo(app, "publish", "-o", str(out)))
    published = (out / "main.runtimeconfig.json")
    c.that("the published runtimeconfig has the settings",
           published.exists() and '"System.GC.Server": true' in published.read_text())

    # Only the manifest changes, so no source is newer than the program.
    runtime_manifest(app, "")
    rebuilt = run_bjo(app, "build")
    c.that("taking the settings out rebuilds the program",
           "Built" in said(rebuilt) and "Up to date" not in said(rebuilt), said(rebuilt)[-300:])
    c.says("which then has workstation GC", run_bjo(app, "run"), "workstation")
    c.that("and a runtimeconfig with only the defaults",
           "System.GC.Server" not in runtimeconfig_of(app)
           and '"System.Runtime.TieredCompilation.CallCountingDelayMs": 0' in runtimeconfig_of(app),
           runtimeconfig_of(app))

    runtime_manifest(app, "(call-counting-delay 100)")
    c.worked("build with .NET's call-counting delay", run_bjo(app, "build"))
    c.that("the delay the manifest gives replaces the default",
           '"System.Runtime.TieredCompilation.CallCountingDelayMs": 100' in runtimeconfig_of(app),
           runtimeconfig_of(app))

    # The standard library is precompiled, and without tiering its code is
    # never compiled again.
    runtime_manifest(app, "(tiered-compilation #f)")
    untiered = run_bjo(app, "build")
    c.worked("build with tiered compilation off", untiered)
    c.says("which warns that the precompiled code stays", untiered, "Warning: tiered-compilation is off")

    runtime_manifest(app, "(gc-server #t) (gc-dynamic-adaptation #t)")
    adapted = run_bjo(app, "build")
    c.worked("build with the adaptation asked for", adapted)
    c.that("a build with tiering on does not warn", "tiered-compilation is off" not in said(adapted))
    c.that("a program that asks for the adaptation keeps it",
           '"System.GC.DynamicAdaptationMode": 1' in runtimeconfig_of(app), runtimeconfig_of(app))

    runtime_manifest(app, "(gc-sever #t)")
    misspelled = run_bjo(app, "build")
    c.failed("an unknown setting is refused", misspelled)
    c.says("and the error lists the settings", misspelled, "is not a runtime setting. The settings are:")
    runtime_manifest(app, "(gc-server \"yes\")")
    c.says("a flag that is not #t or #f is refused", run_bjo(app, "build"), "is #t or #f")
    runtime_manifest(app, "(gc-heap-count 0)")
    c.says("a count under 1 is refused", run_bjo(app, "build"), "is a whole number from 1")
    runtime_manifest(app, "(call-counting-delay -1)")
    c.says("a delay under 0 is refused", run_bjo(app, "build"), "is a number of milliseconds from 0")

    # The compiler's own flag, in a single-file build.
    lone = work / "lone"
    write(lone / "gc.bjo", GC_MAIN)
    compiler = Path(subprocess.run([str(ROOT / "build_compiler.sh"), "--path"],
                                   capture_output=True, text=True, check=True).stdout.strip())
    built = subprocess.run(["dotnet", str(compiler), "--runtime", "gc-server=true", "gc.bjo"],
                           cwd=str(lone), capture_output=True, text=True, timeout=600)
    c.worked("--runtime gc-server=true in a single-file build", built)
    if (lone / "gc.exe").exists():
        ran = subprocess.run(["dotnet", "gc.exe"], cwd=str(lone),
                             capture_output=True, text=True, timeout=600)
        c.says("and the program has server GC", ran, "server")
    refused = subprocess.run(["dotnet", str(compiler), "--runtime", "gc-server=yes", "gc.bjo"],
                             cwd=str(lone), capture_output=True, text=True, timeout=600)
    c.failed("--runtime with a bad value is refused", refused)


# ---------------------------------------------------------------------------
# Native AOT
# ---------------------------------------------------------------------------

# The second line uses runtime parts that once read types by reflection, which
# a native executable cannot do: an atomic of a record, and the bounds of
# up-from and down-from without #:to. The vec walk crosses leaves.
AOT_MAIN = '''(import (std prelude))
(import (std atomic))
(type (: Named (Record (: name string))))
(import/extern (process-path (: System.Environment.ProcessPath string #:get)))
(import/extern (server-gc? (: System.Runtime.GCSettings.IsServerGC bool #:get)))
(defun (main)
  (def v (->vec (range 0 100)))
  (def named (record-ref (atomic-ref (make-atomic (Named (name "n")))) name))
  (def up (->list (take 3 (up-from 2147483645))))
  (def down (->list (take 2 (down-from -9223372036854775807L))))
  (def walked (loop (:for x (in-vec v #:from 3 #:to 70)) (:acc s (summing x))))
  (println #"checks ${named} ${up} ${down} ${walked}")
  (println (str process-path " " (if server-gc? "server" "workstation")))
  0)
'''
AOT_CHECKS = "checks n (2147483645 2147483646) (-9223372036854775807) 2412"


def aot_manifest(app, aot, runtime="", cpu="", trim=True):
    clauses = (("\n  (aot #t)" if aot else "")
               + (f'\n  (aot-cpu "{cpu}")' if cpu else "")
               + ("" if trim else "\n  (aot-trim #f)")
               + (f"\n  (runtime {runtime})" if runtime else ""))
    write(app / "manifest.bjodat", f'(package\n  (name (aotapp))\n  (version "0.1.0"){clauses})\n')


@test("native aot")
def test_native_aot(work, c):
    app = work / "app"
    write(app / "src" / "main.bjo", AOT_MAIN)
    native = app / "src" / ("main.native.exe" if os.name == "nt" else "main")

    aot_manifest(app, True, "(gc-server #t)")
    ran = run_bjo(app, "run")
    c.worked("(aot #t) builds and runs the program", ran)
    c.that("the native executable is beside the source", native.exists())
    c.says("bjo run starts the native executable", ran, str(native))
    c.says("which has the manifest's runtime settings", ran, "server")
    c.says("and needs no reflection the native executable lacks", ran, AOT_CHECKS)
    c.says("a build after that has nothing to do", run_bjo(app, "build"), "Up to date")

    native.unlink()
    c.that("a build without the native executable rebuilds it",
           "Built" in said(run_bjo(app, "build")) and native.exists())

    # The CPU is not in any file the build reads, so the record says it.
    aot_manifest(app, True, "(gc-server #t)", "native")
    c.says("(aot-cpu ...) rebuilds the program", run_bjo(app, "build"), "Built")
    record = app / "src" / "main.bjobuild"
    c.that("whose record names the CPU",
           record.exists() and "aot-cpu native" in record.read_text(errors="replace").splitlines())
    c.says("and a build after that has nothing to do", run_bjo(app, "build"), "Up to date")
    c.says("the program built for this CPU runs", run_bjo(app, "run"), "server")

    # Trimming the NuGet packages is the default; (aot-trim #f) keeps them.
    aot_manifest(app, True, "(gc-server #t)", "native", trim=False)
    c.says("(aot-trim #f) rebuilds the program", run_bjo(app, "build"), "Built")
    c.that("whose record says it keeps the packages",
           record.exists() and "aot-keep-packages yes" in record.read_text(errors="replace").splitlines())
    c.says("and a build after that has nothing to do", run_bjo(app, "build"), "Up to date")
    aot_manifest(app, True, "(gc-server #t)", "native")
    c.says("taking it out rebuilds it again", run_bjo(app, "build"), "Built")

    out = work / "out"
    c.worked("publish", run_bjo(app, "publish", "-o", str(out)))
    published = out / native.name
    c.that("the published directory has the native executable", published.exists())
    if published.exists():
        alone = subprocess.run([str(published)], cwd=str(work), capture_output=True, text=True, timeout=600)
        c.says("and it runs", alone, "server")
    # The executable has everything compiled in: no assemblies, no runtime.
    left = sorted(f.name for f in out.iterdir()) if out.exists() else []
    c.that("and nothing for dotnet is published beside it",
           not any(n.endswith((".exe", ".dll", ".json")) and n != native.name for n in left)
           and not any(n in left for n in ("lib", "runtime", "app", "external")), left)
    c.that("only a table of its native libraries",
           (out / (native.stem + ".bjolinks")).exists(), left)

    # A module whose body changes and whose interface does not: the
    # executable has its code compiled in, so it is built again.
    cutoff = work / "cutoff"
    aot_manifest(cutoff, True)
    write(cutoff / "src" / "main.bjo", '(import (std prelude))\n(import (aotapp word))\n'
                                       '(defun (main) (println (word)))\n')
    write(cutoff / "src" / "word.bjo", '(export word)\n(import (std prelude))\n'
                                       '(: (-> string))\n(defun (word) "first")\n')
    c.says("an AOT program that imports a module runs", run_bjo(cutoff, "run"), "first")
    time.sleep(1.1)
    write(cutoff / "src" / "word.bjo", '(export word)\n(import (std prelude))\n'
                                       '(: (-> string))\n(defun (word) "second")\n')
    c.says("a changed body in that module is in the native executable",
           run_bjo(cutoff, "run"), "second")

    aot_manifest(app, False)
    ran = run_bjo(app, "run")
    c.that("taking (aot #t) out rebuilds the program", "Built" in said(ran) or "Successfully" in said(ran),
           said(ran)[-300:])
    # The program's line is the last one: its process path, then the GC.
    printed = said(ran).strip().splitlines()[-1] if said(ran).strip() else ""
    c.that("and bjo run starts it under dotnet",
           not printed.startswith(str(native) + " ") and "workstation" in printed, printed)


# ---------------------------------------------------------------------------
# The REPL at a terminal
# ---------------------------------------------------------------------------

@test("repl at a terminal")
def test_repl_terminal(work, c):
    # The transcript tests in run_tests.py pipe their input, so the REPL reads
    # line by line there. At a terminal it uses the line editor, which draws
    # the prompt and echoes each key without a newline and without a flush.
    # A line-buffered standard output kept all of that until Enter.
    try:
        import pty, fcntl, termios, struct, select
    except ImportError:
        c.that("SKIPPED: no pseudo-terminals on this system", True)
        return

    # Made before the fork: the suite runs tests on threads, and the child of
    # a fork in a threaded process should do nothing but exec.
    env = {k: v for k, v in os.environ.items() if k not in ("INSIDE_EMACS", "BJOLANG_REPL_PLAIN")}
    env["TERM"] = "xterm-256color"
    pid, fd = pty.fork()
    if pid == 0:
        os.chdir(str(work))
        os.execve(str(BJO), [str(BJO), "repl"], env)

    # A size: with none, the editor has no width to lay the prompt out in.
    fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", 40, 120, 0, 0))
    seen = bytearray()

    def wait_for(wanted, seconds):
        """Reads until `wanted` is in what came since the last call, and
        answers the editor's questions for the cursor position as a terminal
        does. Whether it came."""
        start = len(seen)
        end = time.time() + seconds
        while time.time() < end:
            if wanted in seen[start:]:
                return True
            ready, _, _ = select.select([fd], [], [], 0.1)
            if ready:
                try:
                    chunk = os.read(fd, 4096)
                except OSError:
                    break
                seen.extend(chunk)
                for _ in range(chunk.count(b"\x1b[6n")):
                    os.write(fd, b"\x1b[5;6R")
        return wanted in seen[start:]

    try:
        c.that("the prompt is drawn before anything is typed", wait_for(b"bjo>", 60),
               bytes(seen[-300:]).decode("utf-8", "replace"))
        os.write(fd, b"(+ 40 2)")
        c.that("a key is echoed before Enter", wait_for(b"40", 10),
               bytes(seen[-300:]).decode("utf-8", "replace"))
        os.write(fd, b"\r")
        c.that("and Enter evaluates the entry", wait_for(b"42", 60),
               bytes(seen[-300:]).decode("utf-8", "replace"))
    finally:
        try:
            os.write(fd, b"\x04")
            wait_for(b"never", 2)
        except OSError:
            pass
        try:
            os.kill(pid, 9)
        except OSError:
            pass
        os.waitpid(pid, 0)
        os.close(fd)


# ---------------------------------------------------------------------------
# Builds at the same time
# ---------------------------------------------------------------------------

@test("builds at once")
def test_builds_at_once(work, c):
    # Three projects that share a path dependency. Each round changes the
    # shared module, so all three builds find it stale at the same moment. A
    # compiler builds it while it holds the module's lock; the others wait and
    # find it current. Without the lock and the atomic writes, a build could
    # read a `.dll` that another one was writing.
    shared = work / "shared"
    depends = '  (depends (package (name (shared)) (source (path (dir "../shared")))))\n'
    apps = [app_with(work / f"app{n}", depends, name=f"app{n}", uses="shared")
            for n in range(3)]

    waits = 0
    for n in range(3):
        make_package(shared, "shared", "0.1.0",
                     body=f'(import (std prelude))\n(export hello)\n'
                          f'(: hello (-> string))\n(defun (hello) "round {n}")\n')
        with ThreadPoolExecutor(max_workers=len(apps)) as pool:
            results = list(pool.map(lambda app: run_bjo(app, "run"), apps))
        waits += sum(said(r).count("Waiting for another build") for r in results)
        c.that(f"round {n}: three programs built at once all run",
               all(r.returncode == 0 for r in results),
               " | ".join(said(r)[-300:] for r in results if r.returncode != 0))
        c.that(f"round {n}: and all three have the new module",
               all(f"round {n}" in said(r) for r in results),
               " | ".join(said(r)[-200:] for r in results))

    # Measured: in each round two of the three builds wait. Over three rounds,
    # none at all would mean that the builds no longer meet at the lock.
    c.that("builds waited for another's lock on the shared module", waits > 0)

    leftovers = [str(p) for p in work.rglob("*.tmp")]
    c.that("no temporary file is left", not leftovers, ", ".join(leftovers))


# --- bjo bench ----------------------------------------------------------------

BENCH_A = """(import (std bench))

(: fib (-> int int))
(defun (fib n) (if (< n 2) n (+ (fib (- n 1)) (fib (- n 2)))))

(def/bench "work" (fib 12))
(def/bench "sized" #:params ((n [8 10])) (fib n))
(def/bench "gone" (fib 5))

(run-benches)
"""

BENCH_B = """(import (std bench))

(def/bench "other" #:group "g" (+ 1 2))

(run-benches)
"""

# A benchmark's time is not something to check: only what each command runs
# and what it says, with the targets made as small as the flags allow.
QUICK = ["--quick", "--min-samples", "2", "--max-time", "0.05"]


@test("bench")
def test_bench(work, c):
    app = work / "benchy"
    app.mkdir(parents=True)
    c.worked("init", run_bjo(app, "init"))
    write(app / "benches" / "a.bjo", BENCH_A)
    write(app / "benches" / "b.bjo", BENCH_B)

    listed = run_bjo(app, "bench", "--list")
    c.worked("bench --list runs every file under benches/", listed)
    c.says("and names each file", listed, "bjo bench: a.bjo")
    c.says("and lists their benchmarks", listed, "sized   n")
    c.says("of both files", listed, "other")

    one = run_bjo(app, "bench", "benches/a.bjo", "work", *QUICK)
    c.worked("bench one file with a name", one)
    c.says("prints the table", one, "median")
    c.that("and runs only what is named", "sized" not in said(one), said(one)[-300:])

    debug = run_bjo(app, "bench", "-d", "benches/b.bjo", *QUICK)
    c.says("-d is said to be ignored", debug, "always built in Release")
    c.says("and the build is Release", debug, "Release build")

    c.failed("--save with two files is refused",
             run_bjo(app, "bench", "benches/a.bjo", "benches/b.bjo", "--save", "x.bjodat"))

    # One menu over both files, its choice run by each file with --cases.
    menu = subprocess.run([str(BJO), "bench", "benches/a.bjo", "benches/b.bjo", *QUICK],
                          cwd=str(app), env={**os.environ, "BJO_BENCH_MENU": "1"},
                          input="1 n=8 3\nq\n", capture_output=True, text=True, timeout=600)
    c.worked("the menu over two files", menu)
    c.says("numbers them across the files", menu, "#3  other")
    c.says("under a heading per file and group", menu, "b.bjo: g")
    c.says("runs the narrowed case in its file", menu, "sized   8")
    c.that("and only it", "sized   10" not in said(menu), said(menu)[-400:])
    c.says("and the other file's case in its", menu, "other")

    # A/B against the last commit, in which `gone` was still there.
    make_repo(app, "with gone")
    write(app / "benches" / "a.bjo",
          BENCH_A.replace('(def/bench "gone" (fib 5))', '(def/bench "new" (fib 6))'))
    git(app, "commit", "--quiet", "-am", "gone is new")
    ab = run_bjo(app, "bench", "benches/a.bjo", "--against", "HEAD~1", "-N", "4", "--seed", "3",
                 "--against-warmup", "0.1", "--against-sample", "1", "--save", "ab.bjodat")
    c.worked("bench --against HEAD~1", ab)
    c.says("says what it compared", ab, "A/B against HEAD~1, 4 rounds, paired")
    c.says("and with which seed", ab, "seed 3")
    c.says("compares what both have", ab, "sized   10")
    c.says("lists what only this code has", ab, "only in this run: new")
    c.says("and what only the other side has", ab, "only in A (HEAD~1): gone")
    c.that("saves both sides", (app / "ab.bjodat").exists() and (app / "ab.against.bjodat").exists())
    c.that("and leaves no worktree behind", git(app, "worktree", "list").count("\n") == 1,
           git(app, "worktree", "list"))

    pairs = run_bjo(app, "bench", "benches/a.bjo", "work", "--against", "HEAD~1", "-N", "4",
                    "--processes", "2", "--against-warmup", "0.1", "--against-sample", "1")
    c.worked("--processes 2", pairs)
    c.says("tests the pairs' ratios", pairs, "2 process pairs (t-test on their log ratios)")
    c.says("and shows how far the processes differ", pairs, "between processes")

    c.failed("a ref that is nothing is refused",
             run_bjo(app, "bench", "benches/a.bjo", "--against", "no-such-ref"))
    c.that("and leaves no worktree behind either", git(app, "worktree", "list").count("\n") == 1)
    c.failed("--against with two files is refused",
             run_bjo(app, "bench", "benches/a.bjo", "benches/b.bjo", "--against", "HEAD"))


# --- bjo fmt ----------------------------------------------------------------

def fmt_text(where, text, *flags):
    """`bjo fmt -` on `text`."""
    return subprocess.run([str(BJO), "fmt", *flags, "-"], cwd=str(where), input=text,
                          capture_output=True, text=True, timeout=120)


def indentation_snippets():
    """The snippets of bjomode-tests.el's indentation tests, each indented as
    bjo-mode indents it, with the elisp string escapes undone."""
    source = (ROOT / "bjomode-tests.el").read_text()
    found = re.findall(r'\(bjo-deftest-indent (\S+)\n\s+"(?:[^"\\]|\\.)*"\n\s+"((?:[^"\\]|\\.)*)"\)', source)
    return [(name, re.sub(r'\\(.)', r'\1', text)) for name, text in found]


# Files Emacs indents the formatter's output of, to see that the two agree. A
# spread rather than everything: Emacs takes a second or more over a file.
FMT_CORPUS = ["TestFiles/007_named_let.bjo", "TestFiles/085_comprehension.bjo",
              "TestFiles/154_lib.bjo", "TestFiles/220_def.bjo", "TestFiles/226_cond_clauses.bjo",
              "TestFiles/270_loop_subloop_form.bjo", "TestFiles/011_patterns.bjo",
              "TestFiles/019_imported_trait.bjo", "TestFiles/263_raw_strings.bjo",
              "bjo/git.bjo", "bjo/lock.bjo", "lib/std/eq.bjo", "lib/std/datetime.bjo"]

EMACS_INDENT = """
(progn
  (require 'bjo-mode)
  (dolist (file command-line-args-left)
    (with-temp-buffer
      (insert-file-contents file)
      (let ((bjo-mode-hook nil)) (bjo-mode))
      (let ((inhibit-message t)) (indent-region (point-min) (point-max)))
      (write-region (point-min) (point-max) (concat file ".emacs") nil 'silent)))
  (setq command-line-args-left nil))
"""


@test("fmt")
def test_fmt(work, c):
    work.mkdir(parents=True, exist_ok=True)

    # Snippets whose line breaks are not the ones bjo fmt chooses. Emacs checks
    # how they are indented, with the corpus.
    rebroken = {"let-bindings", "impl-where", "try", "call-alignment", "match", "match-guard",
                "def-propagate", "cond", "bjoroutine", "defbjouble", "vec-elements",
                "comprehension", "loop-clauses", "arrow-elsewhere", "with-return"}
    snippets = indentation_snippets()
    for name, snippet in snippets:
        if name in rebroken:
            continue
        flat = "\n".join(line.lstrip(" \t") for line in snippet.split("\n"))
        laid = fmt_text(work, flat)
        c.that(f"fmt lays out bjo-mode's '{name}' snippet as it is", laid.stdout == snippet,
               f"wanted:\n{snippet}\ngot:\n{laid.stdout}{laid.stderr}")

    cases = [
        ("a line of closing brackets goes up to the code before it",
         "(defun (f)\n  (g)\n  )\n", "(defun (f)\n  (g))\n"),
        ("blank lines before it go with it",
         "(defun (f)\n  (g)\n\n)\n", "(defun (f)\n  (g))\n"),
        ("but not past a comment",
         "(defun (f)\n  (g) ; done\n  )\n", "(defun (f)\n  (g) ; done\n  )\n"),
        ("trailing whitespace goes, and the file ends in one newline",
         "(def x 1)   \n\n\n", "(def x 1)\n"),
        ("several blank lines become one",
         "(def x 1)\n\n\n\n\n(def y 2)\n\n(def z 3)\n", "(def x 1)\n\n(def y 2)\n\n(def z 3)\n"),
        ("no spaces just inside brackets", "( f  x )\n", "(f x)\n"),
        ("a tab between tokens becomes a space", "(f\tx)\n", "(f x)\n"),
        ("a ;;; comment keeps its place", "(defun (f)\n      ;;; here\n  1)\n",
         "(defun (f)\n      ;;; here\n  1)\n"),
        ("a string's lines are left as they are",
         '(defun (f)\n(g "one\n   two"\n"three"))\n', '(defun (f)\n  (g "one\n   two"\n     "three"))\n'),
        ("a raw string's too",
         '(def x """\n    a\n      b\n    """)\n', '(def x """\n    a\n      b\n    """)\n'),
        ("a character literal opens nothing", "(f #\\( #\\;\nx)\n", "(f #\\( #\\; x)\n"),
        ("a brace in an interpolation's string is not the hole's",
         '(f #"a ${(g "}")}"\nx)\n', '(f #"a ${(g "}")}" x)\n'),
        ("a failure part starts its own line",
         "(def (Ok n) (parse s) :leave-with 0)\n", "(def (Ok n) (parse s)\n  :leave-with 0)\n"),
        ("every failure part with something after it does, in a def* clause too",
         "(def* ((Ok a) (f x) :leave-with 1)\n      ((Some b) (g a) :default 0))\n",
         "(def* ((Ok a) (f x)\n        :leave-with 1)\n      ((Some b) (g a)\n        :default 0))\n"),
        ("a failure part with nothing after it can stay on the line",
         "(def (Ok a) (f x) :propagate)\n(def* ((Ok b) (g a) :propagate))\n",
         "(def (Ok a) (f x) :propagate)\n(def* ((Ok b) (g a) :propagate))\n"),
        ("and goes there when it is written below",
         "(def (Ok a) (f x)\n:propagate)\n", "(def (Ok a) (f x) :propagate)\n"),
        ("a :leave's arms stay after it",
         "(def (Ok n) (f s) :leave ((Err a) 1)\n((Err b) 2))\n",
         "(def (Ok n) (f s)\n  :leave ((Err a) 1)\n         ((Err b) 2))\n"),
        ("a keyword that is no failure part stays",
         "(f x :default 1)\n", "(f x :default 1)\n"),
        ("so does that of one written over several lines", "(cond\n((a) 1)\n(else 2))\n", "(cond\n  ((a) 1)\n  (else 2))\n"),
        ("each clause of a cond starts a line",
         "(cond ((a) 1) ((b) 2)\n(else 3))\n", "(cond\n  ((a) 1)\n  ((b) 2)\n  (else 3))\n"),
        ("a call that fits is on one line, however it was written",
         "(vec-append\n(g x)\n(h x))\n", "(vec-append (g x) (h x))\n"),
        ("an else clause keeps its body under its head",
         "(cond\n((a) 1)\n(else\n(f)\n(g)))\n", "(cond\n  ((a) 1)\n  (else\n   (f)\n   (g)))\n"),
        ("a clause with one form in its body is on one line if it fits",
         "(match x\n(None\n(f))\n(_\n(g)))\n", "(match x\n  (None (f))\n  (_ (g)))\n"),
        ("each statement of a loop's :do goes on a line of its own",
         "(loop (:for i xs)\n(:do\n(f i)\n(g i)))\n", "(loop (:for i xs)\n      (:do (f i)\n           (g i)))\n"),
        ("an arm after :leave with a name as its pattern does too",
         "(def (Some x) (f k)\n:leave (None\n(g)\n0))\n", "(def (Some x) (f k)\n  :leave (None\n          (g)\n          0))\n"),
        ("the setters of a record-set too wide for a line go under the first one",
         "(record-set m (field-one (compute-the-first-value 1 2 3)) (field-two (compute-the-second-value 4 5 6)) (field-three #t))\n",
         "(record-set m (field-one (compute-the-first-value 1 2 3))\n              (field-two (compute-the-second-value 4 5 6))\n              (field-three #t))\n"),
        ("a record-set whose record is not small is broken as a call is",
         "(record-set (some-long-function-that-returns (a-record-from 1 2 3) (and-more 4 5 6)) (field-one (compute 1)) (field-two (compute 2)))\n",
         "(record-set (some-long-function-that-returns (a-record-from 1 2 3) (and-more 4 5 6))\n            (field-one (compute 1))\n            (field-two (compute 2)))\n"),
        ("the list of names after a keyword of a defeffect is data",
         "(defeffect Fs\n  (fs-move (-> Path Unit))\n  #:cold (fs-move fs-list\n fs-info))\n",
         "(defeffect Fs\n  (fs-move (-> Path Unit))\n  #:cold (fs-move fs-list\n          fs-info))\n"),
        ("a cond on one line is broken", "(cond ((a) 1) (else 2))\n", "(cond\n  ((a) 1)\n  (else 2))\n"),
        ("each form of a begin over several lines starts a line",
         "(begin (f 1) (g 2)\n(h 3))\n", "(begin\n  (f 1)\n  (g 2)\n  (h 3))\n"),
        ("bindings over several lines go a line each",
         "(let ((a 1) (b 2)\n(c 3))\na)\n", "(let ((a 1)\n      (b 2)\n      (c 3))\n  a)\n"),
        ("those of a named let too",
         "(let go ((i 0) (acc Nil)\n(n 1))\n(go i acc n))\n",
         "(let go ((i 0)\n         (acc Nil)\n         (n 1))\n  (go i acc n))\n"),
        ("bindings on one line too", "(let ((a 1) (b 2)) a)\n", "(let ((a 1)\n      (b 2))\n  a)\n"),
        ("a tab in a string is written \\t", '(f "a\tb")\n', '(f "a\\tb")\n'),
        ("but not in an interpolation's hole", '(f #"a\t${(g\t1)}")\n', '(f #"a\\t${(g\t1)}")\n'),
        ("a tab in a comment becomes spaces", ";\tx\n", ";       x\n"),
        ("a call too long for its line has its arguments a line each, under the first",
         "(defun (f) (some-function-with-a-long-name (another-call (nested alpha) beta gamma) "
         "(third-call delta epsilon zeta eta) (fourth-call)))\n",
         "(defun (f)\n  (some-function-with-a-long-name (another-call (nested alpha) beta gamma)\n"
         "                                  (third-call delta epsilon zeta eta)\n"
         "                                  (fourth-call)))\n"),
        ("whatever its arguments are",
         "(defun (f) (joined \"one fairly long piece of text \" (int->string count) \" and another long piece \" "
         "name \" and more\"))\n",
         "(defun (f)\n  (joined \"one fairly long piece of text \"\n          (int->string count)\n"
         "          \" and another long piece \"\n          name\n          \" and more\"))\n"),
        ("an if's arms go four in",
         "(def answer (if (and (> first-number 1000) (< second-number 2000)) (compute-the-result first-number) "
         "(fallback-value 42)))\n",
         "(def answer\n  (if (and (> first-number 1000) (< second-number 2000))\n"
         "      (compute-the-result first-number)\n      (fallback-value 42)))\n"),
        ("a table is left as it is",
         "(import/extern\n  (clr-something-with-a-long-name (: Some.Namespace.Module.WithALongName "
         "(-> (List string) int (Option string)))))\n",
         "(import/extern\n  (clr-something-with-a-long-name (: Some.Namespace.Module.WithALongName "
         "(-> (List string) int (Option string)))))\n"),
        ("a macro is left as it is, but not what is in it",
         "(with-scope (some-function-with-a-long-name (another-call alpha beta gamma) "
         "(third-call delta epsilon zeta eta)))\n",
         "(with-scope (some-function-with-a-long-name (another-call alpha beta gamma)\n"
         "                                            (third-call delta epsilon zeta eta)))\n"),
        ("an export list keeps its lines, and is filled",
         "(export alpha-function beta-function gamma-function delta-function epsilon-function zeta-function\n"
         "  eta-function theta-function iota-function kappa-function lambda-function mu-function nu-function xi-function)\n",
         "(export\n  alpha-function beta-function gamma-function delta-function epsilon-function zeta-function\n"
         "  eta-function theta-function iota-function kappa-function lambda-function mu-function nu-function\n"
         "  xi-function)\n"),
        ("failing that, the list's first argument moves down",
         "(" + "f" * 60 + " a\n\"" + "x" * 62 + "\")\n",
         "(" + "f" * 60 + "\n a\n \"" + "x" * 62 + "\")\n"),
        ("a keyword argument stays with its value in a try over several lines",
         "(try (let ()\n(a 1))\n#:finally (b))\n",
         "(try\n  (let ()\n    (a 1))\n  #:finally (b))\n"),
        ("a clause's guard stays with its pattern when the clause is broken",
         "(match v\n((Some p) #:when (and (> p 0.0) (< p 1.0) (> p 0.0) (< p 1.0)) "
         "(go after (record-set options (alpha p)))))\n",
         "(match v\n  ((Some p) #:when (and (> p 0.0) (< p 1.0) (> p 0.0) (< p 1.0))\n"
         "   (go after (record-set options (alpha p)))))\n"),
        ("of the layouts that fit, the one with the fewest lines is chosen",
         "(Some (Tuple (substring s (string-cursor-start s) c)\n"
         "(substring s (string-cursor-forward s c (string-count sep)) (string-cursor-end s-longer))))\n",
         "(Some (Tuple\n       (substring s (string-cursor-start s) c)\n"
         "       (substring s (string-cursor-forward s c (string-count sep)) (string-cursor-end s-longer))))\n"),
        ("the first argument that moves down is the one that gains the most",
         "(raise (cast Exception (DurationOverflow. \"" + "z" * 80 + "\")))\n",
         "(raise (cast Exception\n             (DurationOverflow.\n              \"" + "z" * 80 + "\")))\n"),
        ("a continued string that fits is joined, what its lines keep kept",
         "(f\n      (g \"one \\\n             two \\\n                 three\"))\n",
         "(f (g \"one    two        three\"))\n"),
        ("a continued line indented less than the text joins as it reads",
         "(f \"one \\\ntwo\")\n", "(f \"one two\")\n"),
        ("as does one in an interpolated string, after its #\", what it keeps kept",
         "    (f #\"one \\\n          two\")\n", "(f #\"one  two\")\n"),
        ("spaces after a continuation's backslash go",
         "(f \"one \\   \n   two\")\n", "(f \"one two\")\n"),
        ("a string with a line break of its own keeps its continuations, which move with it",
         "(f\n   \"one \\\n    two\nthree\")\n", "(f \"one \\\n    two\nthree\")\n"),
        ("an escaped backslash before a line break is no continuation",
         "    (f \"a\\\\\nb\")\n", "(f \"a\\\\\nb\")\n"),
        ("a string too long for any line is split after its last space that fits",
         '(f "one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen '
         'seventeen")\n',
         '(f "one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen \\\n'
         '    seventeen")\n'),
        ("as is an interpolated string, never in a hole",
         '(f #"one two three four five six seven eight nine ten eleven twelve thirteen fourteen ${(g "a b c d e f")} xx")\n',
         '(f #"one two three four five six seven eight nine ten eleven twelve thirteen fourteen \\\n'
         '     ${(g "a b c d e f")} xx")\n'),
        ("a string that fits nowhere with its brackets is split rather than moved down",
         '(f (g (h "' + 'word ' * 18 + 'words!")))\n',
         '(f (g (h "' + 'word ' * 18 + '\\\n          words!")))\n'),
        ("a string that fits once it is moved down is moved, not split",
         '(defun (g) (fail "this message is long enough that it runs past the limit when written at this column, really"))\n',
         '(defun (g)\n  (fail\n   "this message is long enough that it runs past the limit when written at this column, really"))\n'),
        ("a string is not split in brackets or a code span of its text",
         '(defun (g) (f "a short lead: (example (with many words) inside its brackets that run on and on and on past it)"))\n',
         '(defun (g)\n  (f\n   "a short lead: (example (with many words) inside its brackets that run on and on and on past it)"))\n'),
        ("a string with nowhere to split is left too wide",
         '(f "' + 'z' * 110 + '")\n',
         '(f\n "' + 'z' * 110 + '")\n'),
        ("the first argument moves down early when the arguments fit under the head but not under it",
         "(some-quite-long-function-name-here-indeed (first 1) (second-argument-is-a-call-with-a-very-long-name-that-goes-on (nested 4 5 6) 7 8))\n",
         "(some-quite-long-function-name-here-indeed\n (first 1)\n (second-argument-is-a-call-with-a-very-long-name-that-goes-on (nested 4 5 6) 7 8))\n"),
        ("arguments that fit under the first one stay there",
         "(string-append (compute-the-first-part-of-the-message alpha beta) (compute-the-second-part-of-the-message gamma delta epsilon))\n",
         "(string-append (compute-the-first-part-of-the-message alpha beta)\n               (compute-the-second-part-of-the-message gamma delta epsilon))\n"),
        ("a doc's string is not split, a published doc having no columns",
         '(:doc f (summary "one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen"))\n',
         '(:doc f\n  (summary\n   "one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen"))\n'),
        ("nor is a raw string, which has no escapes",
         '(f """one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen""")\n',
         '(f\n """one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen""")\n'),
        # Signatures: the type stays on the first line while it can, the
        # (where ...) has a row, and the markers have a row together.
        ("a signature too wide gives its where and its markers a row each, the type staying",
         "(: in-parts (-> %c (-> %p %r) (#:parts int) (#:size int) (Vec %r)) (where (Chunkable %c #:chunk %p)) #:elsewhere f #:sync)\n",
         "(: in-parts (-> %c (-> %p %r) (#:parts int) (#:size int) (Vec %r))\n   (where (Chunkable %c #:chunk %p))\n   #:elsewhere f #:sync)\n"),
        ("a signature's markers stay on one row, with no where",
         "(: lookup (-> (Map string (Vec (Tuple int string))) string (Option (Vec (Tuple int string)))) #:sync #:inline #:no-inline)\n",
         "(: lookup (-> (Map string (Vec (Tuple int string))) string (Option (Vec (Tuple int string))))\n   #:sync #:inline #:no-inline)\n"),
        ("then an arrow too wide is filled, with its result on a line of its own",
         "(: build (-> (EqualityComparer %k) (Array int) (Array (Tuple %k %v)) (Array int) (Array (Tuple %k %v)) int int int (Tuple (TrieNode (Tuple %k %v)) int)) #:no-inline)\n",
         "(: build (-> (EqualityComparer %k) (Array int) (Array (Tuple %k %v)) (Array int) (Array (Tuple %k %v))\n             int int int\n             (Tuple (TrieNode (Tuple %k %v)) int))\n   #:no-inline)\n"),
        ("a signature with no name is broken the same way",
         "(: (-> %s (Map %k %v) (Map %k %v) (Map %k %v) (Map %k %v)) (where (Eq %k) (Iterable %s #:elem (Tuple %k %v)) (Ord %k)) #:inline)\n",
         "(: (-> %s (Map %k %v) (Map %k %v) (Map %k %v) (Map %k %v))\n   (where (Eq %k) (Iterable %s #:elem (Tuple %k %v)) (Ord %k))\n   #:inline)\n"),
        ("a marker with a value keeps it, in a signature with no name and no where",
         "(: (-> (Map string (Vec (Tuple int string))) string (Map string (Vec (Tuple int string))) bool) #:elsewhere f #:inline)\n",
         "(: (-> (Map string (Vec (Tuple int string))) string (Map string (Vec (Tuple int string))) bool)\n   #:elsewhere f #:inline)\n"),
        ("a signature that fits is left on its line",
         "(: up-from (-> %n (#:by %n) (#:to %n) (UpFrom %n)) (where (Num %n) (Ordered %n)) #:inline)\n",
         "(: up-from (-> %n (#:by %n) (#:to %n) (UpFrom %n)) (where (Num %n) (Ordered %n)) #:inline)\n"),
        ("an arrow that is not in a signature is a call",
         "(def result (-> (first-step-of-the-pipeline input) (second-step-of-the-pipeline #:option 1) (third-step-of-the-pipeline)))\n",
         "(def result\n  (-> (first-step-of-the-pipeline input)\n      (second-step-of-the-pipeline #:option 1)\n      (third-step-of-the-pipeline)))\n"),
        ("a loop's => stays with its value",
         "(def total (loop (:for x (range 0 100)) (:for y (range 0 100)) (:when (even? (+ x y))) (:acc total (summing (* x y))) => (/ total 2)))\n",
         "(def total\n  (loop (:for x (range 0 100))\n        (:for y (range 0 100))\n        (:when (even? (+ x y)))\n        (:acc total (summing (* x y)))\n    => (/ total 2)))\n"),
        ("the list of a hash macro stays with its name, an entry a line",
         "(def m #map((\"alpha\" 1) (\"beta\" 2) (\"gamma\" 3) (\"delta\" 4) (\"epsilon\" 5) (\"zeta\" 6) (\"eta\" 7) (\"theta\" 8) (\"iota\" 9)))\n",
         "(def m\n  #map((\"alpha\" 1)\n       (\"beta\" 2)\n       (\"gamma\" 3)\n       (\"delta\" 4)\n       (\"epsilon\" 5)\n       (\"zeta\" 6)\n       (\"eta\" 7)\n       (\"theta\" 8)\n       (\"iota\" 9)))\n"),
        ("a string too wide for any line goes as far left as it can",
         "(defun (f) (g \"" + "y" * 110 + "\"))\n", "(defun (f)\n  (g\n   \"" + "y" * 110 + "\"))\n"),
        ("no two clauses of a loop share a line, even when they fit",
         "(loop (:for x xs) (:acc n (counting)) => n)\n",
         "(loop (:for x xs)\n      (:acc n (counting))\n  => n)\n"),
        ("those of a subloop neither",
         "(loop (:for x xs) (:subloop (:for y x) (:do (f y))))\n",
         "(loop (:for x xs)\n      (:subloop (:for y x)\n                (:do (f y))))\n"),
        ("a loop with one clause may be on one line", "(loop (:for x xs)\n=> x)\n", "(loop (:for x xs) => x)\n"),
        ("so may a call of a named let's loop", "(loop rest\n(f 1))\n", "(loop rest (f 1))\n"),
        ("a comprehension's clauses may share a line",
         "{listing x\n(:for x xs)\n(:when (p x))}\n", "{listing x (:for x xs) (:when (p x))}\n"),
        ("an if with a list in it, over lines, is broken", "(if (p x)\n1 2)\n", "(if (p x)\n    1\n    2)\n"),
        ("one of names only may be on one line", "(if p\n1\n2)\n", "(if p 1 2)\n"),
        ("a record is a field a line", "(type (: P (Record (: x int) (: y int))))\n",
         "(type (: P (Record (: x int)\n                   (: y int))))\n"),
        ("a return type stays with the parameters", "(defun (f x) : int\nx)\n", "(defun (f x) : int\n  x)\n"),
        ("a cond's :def and :match clauses are laid out as what they are",
         "(cond (:def x (f)) (:match (Some y) (g) (h y) (k y)) (else 1))\n",
         "(cond\n  (:def x (f))\n  (:match (Some y) (g)\n   (h y)\n   (k y))\n  (else 1))\n"),
        ("comments force the line breaks they need",
         "(f a ; one\n b)\n(g\n;; two\nc)\n", "(f a ; one\n   b)\n(g\n ;; two\n c)\n"),
        ("a quantity literal is one token, whatever is in it",
         "(def gamma <0.351 mSv m^2/(GBq  h)>)\n(defun (f) <100 km/h>)\n(f #'(g ,<1 m>) <-.5 s> (< 1 2))\n",
         "(def gamma <0.351 mSv m^2/(GBq  h)>)\n(defun (f) <100 km/h>)\n(f #'(g ,<1 m>) <-.5 s> (< 1 2))\n"),
        ("strings with nothing between them stay so", '(f "a""b" #"c""d")\n', '(f "a""b" #"c""d")\n'),
        ("the value of a def* clause starts on the line of its name",
         "(def* (a 1) (first (if (p x)\n1 2)))\n",
         "(def* (a 1)\n      (first (if (p x)\n                 1\n                 2)))\n"),
        ("a table keeps its columns",
         "(import/extern\n  (a   (: X.A (-> int)))\n  (bcd (: X.B (-> int))))\n",
         "(import/extern\n  (a   (: X.A (-> int)))\n  (bcd (: X.B (-> int))))\n"),
        ("a top-level import/extern is kept as written",
         "(import/extern\n (a (: X.A (-> int)\n     #:exceptions (E.A E.B\n         E.C))))\n",
         "(import/extern\n (a (: X.A (-> int)\n     #:exceptions (E.A E.B\n         E.C))))\n"),
        ("a match of one arm stays on one line",
         "(match p ((Tuple a b) a))\n", "(match p ((Tuple a b) a))\n"),
        ("but not one of two arms",
         "(match p ((Tuple a b) a) (_ 0))\n", "(match p\n  ((Tuple a b) a)\n  (_ 0))\n"),
        ("and a match of one arm over lines stays so",
         "(match p\n  ((Tuple a b) a))\n", "(match p\n  ((Tuple a b) a))\n"),
        ("a ternary if stays on one line",
         '(f (if (some? x) "yes" "no"))\n', '(f (if (some? x) "yes" "no"))\n'),
        ("but not one over lines",
         '(f (if (some? x)\n"yes" "no"))\n', '(f (if (some? x)\n       "yes"\n       "no"))\n'),
        ("and not one with a form that branches or has a body",
         "(f (if (p x) (g (fun (y) y)) 2))\n", "(f (if (p x)\n       (g (fun (y) y))\n       2))\n"),
        ("a defun of one straight-line form stays on one line",
         "(defun (sq x) (* x x))\n", "(defun (sq x) (* x x))\n"),
        ("but not one with an if in its body",
         "(defun (f x) (if (p x) 1 2))\n", "(defun (f x)\n  (if (p x) 1 2))\n"),
        ("and not one of two forms",
         '(defun (h x) "doc" (* x x))\n', '(defun (h x)\n  "doc"\n  (* x x))\n'),
        ("a str keeps its lines when they fit",
         '(f (str "a" (g x) "b"\n(h y)))\n', '(f (str "a" (g x) "b"\n        (h y)))\n'),
        ("a str too wide is filled, not split at each argument",
         '(f (str "' + "a" * 50 + '" (g x) "' + "b" * 60 + '"))\n',
         '(f (str "' + "a" * 50 + '" (g x)\n        "' + "b" * 60 + '"))\n'),
        ("a str that fits only without the brackets after it is filled",
         '(f (str "' + "a" * 87 + '" "z"))\n', '(f (str "' + "a" * 87 + '"\n        "z"))\n'),
        ("a str whose overflow filling cannot help keeps its lines",
         '(def t (str "a\\n"\n"' + "b" * 110 + '\\n"\n"c\\n"))\n',
         '(def t\n  (str "a\\n"\n       "' + "b" * 110 + '\\n"\n       "c\\n"))\n'),
        ("a broken function type has its keyword parameters on a line, and its result on one",
         "(: (-> OutputPort %rows (#:separator char) (#:quote-char (Option char)) (#:quote-all? bool) "
         "(#:crlf? bool) void))\n",
         "(: (-> OutputPort %rows\n       (#:separator char) (#:quote-char (Option char)) (#:quote-all? bool) "
         "(#:crlf? bool)\n       void))\n"),
        ("keyword parameters that come first start on the arrow's line",
         "(: f (-> (#:commands (Map string Command)) (#:typography bool) (#:title string) "
         "(#:heading-offset int) (#:id-prefix string) Setup))\n",
         "(: f (-> (#:commands (Map string Command)) (#:typography bool) (#:title string) (#:heading-offset int)\n"
         "         (#:id-prefix string)\n         Setup))\n"),
        ("the result of a broken function type is on a line of its own",
         "(: g (-> " + "a" * 30 + " " + "b" * 30 + " " + "c" * 30 + " d e))\n",
         "(: g (-> " + "a" * 30 + " " + "b" * 30 + " " + "c" * 30 + "\n         d\n         e))\n"),
        ("two bindings of a named let stay on one line",
         "(let go ((i 0) (acc Nil)) (go i acc))\n", "(let go ((i 0) (acc Nil))\n  (go i acc))\n"),
        ("but not three",
         "(let go ((i 0) (a 1) (b 2)) (go i a b))\n",
         "(let go ((i 0)\n         (a 1)\n         (b 2))\n  (go i a b))\n"),
        ("and not two over lines",
         "(let go ((i 0)\n(acc Nil)) (go i acc))\n", "(let go ((i 0)\n         (acc Nil))\n  (go i acc))\n"),
    ]
    for label, given, wanted in cases:
        laid = fmt_text(work, given)
        c.that(f"fmt: {label}", laid.stdout == wanted, f"wanted:\n{wanted!r}\ngot:\n{laid.stdout!r}{laid.stderr}")

    chain = ("(cond\n  (a 1)\n  (:def x (f))\n  (:def (Tuple y z) (g x))\n  ((p y) 2)\n"
             "  (else\n   (def w (h z))\n   (k w)\n   w))\n")
    rewrites = [
        ("a single datum loses its brackets",
         "(case b ((5) x) ((#\\a) x) (('s) x) ((\"t\") x) ((1 2) y) ((else) z) (else z))\n",
         "(case b\n  (5 x)\n  (#\\a x)\n  ('s x)\n  (\"t\" x)\n  ((1 2) y)\n  ((else) z)\n  (else z))\n"),
        ("an if chain is a cond", "(if a 1 (if b 2 3))\n", "(cond\n  (a 1)\n  (b 2)\n  (else 3))\n"),
        ("bindings before a test are :def, and the last ones def",
         "(if a 1 (let* ((x (f)) ((Tuple y z) (g x))) (if (p y) 2 (let ((w (h z))) (k w) w))))\n", chain),
        ("a begin branch of a chain is the clause's body",
         "(if a (begin (f) 1) (if b 2 (begin (g) 3)))\n",
         "(cond\n  (a\n   (f)\n   1)\n  (b 2)\n  (else\n   (g)\n   3))\n"),
        ("a (let () ...) branch too", "(if a (let () (f) 1) 2)\n",
         "(cond\n  (a\n   (f)\n   1)\n  (else 2))\n"),
        ("a statement before a test ends the chain",
         "(if a 1 (if b 4 (let ((x 1)) (g) (if x 2 3))))\n",
         "(cond\n  (a 1)\n  (b 4)\n  (else\n   (def x 1)\n   (g)\n   (if x 2 3)))\n"),
        ("a let that ends a body is defs",
         "(defun (f a)\n  (g)\n  (let* ((x a) (y x)) (h x) y))\n",
         "(defun (f a)\n  (g)\n  (def x a)\n  (def y x)\n  (h x)\n  y)\n"),
        ("the comments stay with their forms",
         "(if a ; one\n    1\n    ;; two\n    (if b 2\n    ;; more\n    (let (;; three\n          (x 1))\n      ;; four\n      (f x))))\n",
         "(cond\n  (a ; one\n   1)\n  ;; two\n  (b 2)\n  ;; more\n  (else\n   ;; three\n   (def x 1)\n   ;; four\n   (f x)))\n"),
        ("an else branch that mixes let and def",
         "(if a 1 (let ((x 1)) (def y x) (f y)))\n",
         "(cond\n  (a 1)\n  (else\n   (def x 1)\n   (def y x)\n   (f y)))\n"),
        ("a then branch that mixes let and def",
         "(if a (let ((x 1)) (def y x) (f y)) 2)\n",
         "(cond\n  (a\n   (def x 1)\n   (def y x)\n   (f y))\n  (else 2))\n"),
        ("matches that pass a failure through are :propagate",
         "(defun (f p)\n  (match (g p)\n    ((Err e) (Err e))\n    ((Ok t) (match (h t) ((Ok c) (Ok (k c))) ((Err e) (Err e))))))\n",
         "(defun (f p)\n  (def (Ok t) (g p) :propagate)\n  (def (Ok c) (h t) :propagate)\n  (Ok (k c)))\n"),
        ("a short failure arm is :leave-with",
         "(defun (f k)\n  (match (g k)\n    ((Some v) (def n (h v)) (* n 2))\n    (None 0)))\n",
         "(defun (f k)\n  (def (Some v) (g k)\n    :leave-with 0)\n  (def n (h v))\n  (* n 2))\n"),
        ("a failure arm that uses its names is :leave",
         "(defun (f s)\n  (match (g s)\n    ((Ok n) (log n) n)\n    ((Err why) (h why))))\n",
         "(defun (f s)\n  (def (Ok n) (g s)\n    :leave ((Err why) (h why)))\n  (log n)\n  n)\n"),
        ("a match in an arm in return position",
         "(defun (f x)\n  (cond\n    ((p x) 1)\n    (else (match (g x) ((Err e) (Err e)) ((Ok v) (h v))))))\n",
         "(defun (f x)\n  (cond\n    ((p x) 1)\n    (else\n     (def (Ok v) (g x) :propagate)\n     (h v))))\n"),
    ]
    kept = [
        ("a plain if", "(if a 1 2)"),
        ("a single if with a let", "(if a 1 (let ((x 1)) (f x)))"),
        ("a single if with a let and statements", "(if a 1 (let ((x 1)) (g) (if x 2 3)))"),
        ("a single if with a (let () ...) after it", "(if a 1 (let () (g) 2))"),
        ("a let that binds a fun", "(defun (f) (let ((g (fun (x) 1))) (g 1)))"),
        ("a let that binds a short lambda", "(defun (f) (let ((g #(+ & 1))) (g 1)))"),
        ("an if whose let binds a fun", "(if a 1 (let ((g (fun (x) 1))) (g 1)))"),
        ("a name its own value mentions", "(defun (f x) (let ((x (g x))) x))"),
        ("a name mentioned in a string", '(defun (f x) (let ((x #"a${x}")) x))'),
        ("a let whose bindings would see each other", "(defun (f x) (let ((x 1) (y x)) y))"),
        ("a let* that binds a name twice", "(defun (f) (let* ((x 1) (x 2)) x))"),
        ("a name an earlier form mentions", "(defun (f x) (g x) (let ((x 1)) x))"),
        ("a body with a local function", "(defun (f) (let ((x 1)) (defun (g) x) (g)))"),
        ("a let that is not last", "(defun (f) (let ((x 1)) (g x)) 2)"),
        ("a capital, which a pattern might read as a constructor", "(defun (f) (let ((X 1)) X))"),
        ("a let in a :do, whose defs would be seen below",
         "(cond (a 1) (:do (let ((x 1)) (g x))) (else 2))"),
        ("a named let", "(defun (f) (let go ((x 1)) (go x)))"),
        ("quoted data", "(f '(case x ((5) (if a b (if c d e)))))"),
        ("a template", "(f #'(if ,a 1 (if b 2 3)))"),
        ("a pattern", "(syntax-match s ((if a b (if c d e)) 1))"),
        ("a comment in a datum list", "(case x ((5 ; five\n) 1) (else 2))"),
        ("a let branch whose def binds the let's name", "(if a 1 (let ((x 1)) (def x 2) x))"),
        ("a match with two short arms", "(defun (f o) (match o ((Some v) v) (None 0)))"),
        ("a match that passes both arms through", "(defun (f r) (match r ((Ok v) (Ok v)) ((Err e) (Err e))))"),
        ("a match with three arms", "(defun (f o) (match o (A 1) (B (g) 2) (C 3)))"),
        ("a match that is not last", "(defun (f o) (match o ((Some v) (g v) v) (None 0)) 1)"),
        ("a match in a loop", "(defun (f xs) (let go ((xs xs)) (match (g xs) ((Ok n) (go n)) ((Err e) (Err e)))))"),
        ("a match in a lambda", "(defun (f) (fun (o) (match o ((Some v) (g v) v) (None 0))))"),
        ("a match with a guard", "(defun (f o) (match o ((Some v) #:when (p v) (g v) v) (_ 0)))"),
        ("a match whose name an earlier form has", "(defun (f o) (g v) (match o ((Some v) (h v) v) (None 0)))"),
        ("a match whose scrutinee has the name", "(defun (f v) (match (g v) ((Some v) (h v) v) (None 0)))"),
        ("a match whose kept pattern is a name", "(defun (f o) (match o (None 0) (other (g other) other)))"),
        ("a list recursion", "(defun (f xs) (match xs (Nil 0) ((Cons x rest) (g x) (f rest))))"),
        ("a match that would keep its Err arm", "(defun (f r) (match r ((Ok v) v) ((Err e) (g e) 2)))"),
        ("a comment in a pass-through arm", "(defun (f r) (match r ((Ok v) (g v) v) ((Err e) ; why\n (Err e))))"),
    ]
    for label, given, wanted in rewrites:
        for text in (given, wanted):
            laid = fmt_text(work, text, "--rewrite")
            c.that(f"fmt --rewrite: {label}", laid.stdout == wanted,
                   f"wanted:\n{wanted!r}\ngot:\n{laid.stdout!r}{laid.stderr}")
        plain = fmt_text(work, given).stdout
        c.that(f"fmt without --rewrite does not: {label}",
               "".join(plain.split()) == "".join(given.split()), plain)
    for label, given in kept:
        laid = fmt_text(work, given + "\n", "--rewrite")
        plain = fmt_text(work, given + "\n")
        c.that(f"fmt --rewrite leaves {label}", laid.stdout and laid.stdout == plain.stdout,
               laid.stdout + laid.stderr)

    for label, given, wanted in [
        ("an unclosed bracket", "(f\n", "a ( that is never closed"),
        ("a bracket closed by the wrong one", "(f]\n", "wants a )"),
        ("a stray closing bracket", "(f))\n", "closes nothing"),
        # fmt reads with the compiler's lexer, so it refuses what the compiler
        # cannot read, with the compiler's message.
        ("a string that does not end", '(f "x\n', "Unterminated string at -:1:4"),
        ("a tab after a backslash", '(f "a \\\tc")\n', "a backslash before a space is an escape only"),
        ("an interpolated raw string", '(f #"""a""")\n', "cannot be a raw one"),
        ("a number the compiler does not read", "(f 1abc)\n", "'1abc' is not a number"),
    ]:
        refused = fmt_text(work, given)
        c.that(f"fmt refuses {label}", refused.returncode != 0 and refused.stdout == ""
               and wanted in refused.stderr, refused.stdout + refused.stderr)

    app = work / "laid"
    app.mkdir()
    run_bjo(app, "init")
    write(app / "src" / "main.bjo", "(defun (main)\n(println \"hi\")\n0\n)\n")
    write(app / "tests" / "fine.bjo", "(defun (main) 0)\n")
    shown = run_bjo(app, "fmt", "--diff")
    c.worked("fmt --diff succeeds", shown)
    c.that("and prints the change as a unified diff",
           "--- src/main.bjo\n+++ src/main.bjo\n@@ -1,4 +1,3 @@\n (defun (main)\n"
           "-(println \"hi\")\n-0\n-)\n+  (println \"hi\")\n+  0)\n" in shown.stdout, shown.stdout)
    c.that("and writes nothing", "\n0\n)" in (app / "src" / "main.bjo").read_text())
    c.failed("fmt --diff --check fails as --check does", run_bjo(app, "fmt", "--diff", "--check"))
    piped = subprocess.run([str(BJO), "fmt", "--diff", "-"], cwd=str(work), input="(f\nx)\n",
                           capture_output=True, text=True, timeout=120)
    c.that("fmt --diff - prints the diff of standard input",
           piped.stdout == "--- -\n+++ -\n@@ -1,2 +1,1 @@\n-(f\n-x)\n+(f x)\n", piped.stdout + piped.stderr)
    check = run_bjo(app, "fmt", "--check")
    c.failed("fmt --check fails on a file that is not laid out", check)
    c.says("and names it", check, "src/main.bjo: not formatted")
    c.that("and changes nothing", "\n0\n)" in (app / "src" / "main.bjo").read_text())
    c.worked("fmt lays out the project", run_bjo(app, "fmt"))
    c.that("and writes the file", (app / "src" / "main.bjo").read_text()
           == "(defun (main)\n  (println \"hi\")\n  0)\n", (app / "src" / "main.bjo").read_text())
    c.worked("after which fmt --check passes", run_bjo(app, "fmt", "--check"))
    # A line the layout moves past 102 columns, and cannot break (nothing in
    # a table is), is pointed out; one that was that wide already is not.
    long_call = "(import/class (" + "f" * 61 + " a\n\"" + "x" * 62 + "\"))\n"
    already = "(h \"" + "y" * 110 + "\")\n"
    write(app / "src" / "wide.bjo", long_call + already)
    laid = run_bjo(app, "fmt", "src/wide.bjo")
    c.says("fmt names a line it laid out wider than 102 columns", laid,
           "src/wide.bjo:2: 143 columns, more than 102; break the line")
    c.that("and not one that was that wide already", "wide.bjo:3" not in said(laid), said(laid))
    piped = fmt_text(work, long_call)
    c.that("fmt - names it on standard error", "-:2: 143 columns" in piped.stderr, piped.stderr)
    c.failed("fmt refuses a name that is not there", run_bjo(app, "fmt", "nosuch.bjo"))
    c.failed("fmt refuses a flag it does not know", run_bjo(app, "fmt", "--wat"))

    # The record of laid-out files, in .bjo/fmt. A file changed in the 2
    # seconds before the record is written is recorded with the time -1, so
    # the files get a time in the past.
    main = app / "src" / "main.bjo"
    laid_text = main.read_text()
    past = time.time() - 3600
    for f in [*(app / "src").glob("*.bjo"), *(app / "tests").glob("*.bjo")]:
        os.utime(f, (past, past))
    c.worked("fmt --check records the laid-out files", run_bjo(app, "fmt", "--check", "src/main.bjo"))
    record = app / ".bjo" / "fmt"
    lines = record.read_text().splitlines() if record.exists() else []
    c.that("the record starts with the formatter's stamp", lines and lines[0].startswith("stamp "), lines)
    entry = [l.split(" ") for l in lines[1:] if l.endswith(" src/main.bjo")]
    c.that("and has the size, time and hash of each file",
           len(entry) == 1 and entry[0][0] == str(len(laid_text.encode())) and entry[0][1] != "-1"
           and len(entry[0][2]) == 64, lines)
    # Same size, same time: the file is not read again.
    unlaid = laid_text.replace("  (println", "(println").replace("  0)", "0    )")
    assert len(unlaid) == len(laid_text)
    main.write_text(unlaid)
    os.utime(main, (past, past))
    c.worked("fmt skips a file whose size and time are as recorded", run_bjo(app, "fmt", "--check", "src/main.bjo"))
    os.utime(main, (past + 60, past + 60))
    changed = run_bjo(app, "fmt", "--check", "src/main.bjo")
    c.failed("and reads it again when its time changes", changed)
    c.says("and names it", changed, "src/main.bjo: not formatted")
    c.that("and drops it from the record", not record.read_text().endswith(" src/main.bjo\n"),
           record.read_text())
    main.write_text(laid_text)
    os.utime(main, (past + 120, past + 120))
    c.worked("a file with the text of its hash passes", run_bjo(app, "fmt", "--check", "src/main.bjo"))
    record.write_text("stamp old\n1 1 x src/main.bjo\n")
    main.write_text(unlaid)
    os.utime(main, (1, 1))
    c.failed("a record of another formatter is not used", run_bjo(app, "fmt", "--check", "src/main.bjo"))
    main.write_text("(f\n")
    c.failed("fmt still refuses a file it cannot read", run_bjo(app, "fmt", "src/main.bjo"))
    main.write_text(laid_text)
    c.worked("fmt --rewrite works", run_bjo(app, "fmt", "--rewrite", "--check", "src/main.bjo"))
    c.that("and has a record of its own", (app / ".bjo" / "fmt-rewrite").exists())

    if shutil.which("emacs") is None:
        print("    (no emacs: the comparison with bjo-mode is skipped)")
        return
    copies = []
    laid = fmt_text(work, "\n".join(snippet for _, snippet in snippets))
    if c.that("fmt lays out bjo-mode's snippets", laid.returncode == 0, laid.stderr):
        copy = work / "snippets.bjo"
        copy.write_text(laid.stdout)
        copies.append(("snippets", copy))
    for i, rel in enumerate(FMT_CORPUS):
        laid = fmt_text(work, (ROOT / rel).read_text())
        if c.that(f"fmt lays out {rel}", laid.returncode == 0, laid.stderr):
            copy = work / f"corpus-{i}.bjo"
            copy.write_text(laid.stdout)
            copies.append((rel, copy))
    emacs = subprocess.run(["emacs", "-Q", "--batch", "-l", str(ROOT / "bjomode.el"),
                            "--eval", EMACS_INDENT, *[str(p) for _, p in copies]],
                           capture_output=True, text=True, timeout=600)
    c.that("emacs indents the corpus", emacs.returncode == 0, emacs.stderr[-500:])
    for rel, copy in copies:
        again = Path(str(copy) + ".emacs")
        laid = copy.read_text()
        indented = again.read_text() if again.exists() else ""
        first = next((i for i, (a, b) in enumerate(zip(laid.split("\n"), indented.split("\n"))) if a != b), None)
        c.that(f"bjo-mode leaves fmt's {rel} as it is", laid == indented,
               f"first difference at line {first + 1 if first is not None else '?'}")


# --- bjo task ----------------------------------------------------------------

TASKS_BJO = """(export build deploy count status Level)
(import (std prelude))
(import (std argparse))
(import (bjo task))

(:doc Level (summary "How careful to be."))
(def/cmdline-choices (: Level (Union Fast Safe)))

(:doc build (summary "Builds it."))
(: (-> void))
(defun (build)
  (once 'build (println "building")))

(:doc deploy
  (summary "Publishes.")
  (arg host "The server.")
  (key #:dry-run "Change nothing.")
  (key #:jobs "How many at once.")
  (key #:level "How careful."))
(: (-> string (#:dry-run bool) (#:jobs int) (#:level Level) void))
(defun (deploy host #:dry-run #f #:jobs 4 #:level Safe)
  (build)
  (build)
  (println #"deploy ${host} dry-run=${dry-run} jobs=${jobs} level=${(written level)}"))

(:doc count
  (summary "Counts its arguments.")
  (arg words "What to count."))
(: (-> (List string) void))
(defun (count words)
  (println #"${(list-length words)} words"))

(:doc status
  (summary "Exits with a code.")
  (arg code "The code.")
  (returns "The code."))
(: (-> int int))
(defun (status code) code)
"""


# ---------------------------------------------------------------------------
# bjo dep: edits to the manifest
# ---------------------------------------------------------------------------

DEP_MANIFEST = """(package
  (name (app)) ; the app
  (version "0.1.0")
  (depends
    ;; first
    (package (name (a)) (source (path (dir "../a")))) ; why a
    (package (name (b)) (source (path (dir "../b"))))) ; end of depends
  (packages (nuget (id "X.One") (version "1.0.0"))))
"""


@test("dep")
def test_dep(work, c):
    app = work / "app"
    app.mkdir()
    run_bjo(app, "init")
    made = (app / "manifest.bjodat").read_text()

    # A git dependency, at least its newest version tag.
    origin = work / "origin"
    release(origin, "lib", "0.3.1")
    release(origin, "lib", "0.10.0")
    added = run_bjo(app, "dep", "add", "lib", "--git", str(origin))
    c.worked("dep add --git adds a dependency", added)
    c.says("at least the newest tag, compared as versions", added, "(lib) 0.10.0 or newer in depends")
    text = (app / "manifest.bjodat").read_text()
    c.that("and writes it as a (depends ...) clause after the last clause, before the comments",
           text.startswith('(package\n  (name (app))\n  (version "0.1.0")\n  (depends\n'
                           '    (package (name (lib))\n'
                           '             (version (version-at-least "0.10.0"))\n'
                           f'             (source (git (url "{origin}")))))\n\n  ;; What'), text)
    c.that("and keeps the comments", ";; A package on disk, instead of one to fetch:" in text, text)
    fetched = run_bjo(app, "fetch")
    c.worked("bjo fetch fetches it", fetched)
    c.says("at the version written", fetched, "added (lib) 0.10.0")
    c.failed("dep add refuses a name that is there", run_bjo(app, "dep", "add", "lib", "--path", "../x"))
    c.says("and says where", run_bjo(app, "dep", "add", "lib", "--path", "../x", "--dev"),
           "(lib) is already in depends")
    c.worked("dep add --path --dev adds to dev-depends",
             run_bjo(app, "dep", "add", "bjolang http", "--path", "../http", "--dev"))
    c.that("with a name of two parts", "(package (name (bjolang http))\n" in
           (app / "manifest.bjodat").read_text(), (app / "manifest.bjodat").read_text())
    listed = run_bjo(app, "dep", "list")
    c.worked("dep list", listed)
    c.that("and writes no colour to a pipe", "\x1b" not in listed.stdout, repr(listed.stdout))
    rows = [l.split() for l in listed.stdout.splitlines()]
    c.that("has a header", rows and rows[0] == ["package", "clause", "wants", "uses", "source"], listed.stdout)
    c.that("a row for the git dependency, with what it wants and what the lock chose",
           ["(lib)", "depends", ">=", "0.10.0", "0.10.0", "git", str(origin)] in rows, listed.stdout)
    c.that("and one for the path dependency, which wants any version",
           ["(bjolang", "http)", "dev-depends", "any", "path", "../http"] in rows, listed.stdout)
    c.failed("dep list takes no arguments", run_bjo(app, "dep", "list", "x"))
    c.worked("dep remove removes from the clause that has it", run_bjo(app, "dep", "remove", "bjolang http"))
    c.worked("dep remove lib", run_bjo(app, "dep", "remove", "lib"))
    c.that("and the manifest is as bjo init made it", (app / "manifest.bjodat").read_text() == made,
           (app / "manifest.bjodat").read_text())
    c.says("dep list shows a package bjo.lock still has as unused", run_bjo(app, "dep", "list"), "(unused)")
    run_bjo(app, "fetch")
    c.says("and after a fetch, that the manifest names none", run_bjo(app, "dep", "list"),
           "names no dependencies")
    c.failed("dep remove refuses a name that is not there", run_bjo(app, "dep", "remove", "lib"))

    untagged = work / "untagged"
    make_package(untagged, "u", "0.1.0")
    make_repo(untagged)
    c.says("a repository with no version tags is refused",
           run_bjo(app, "dep", "add", "u", "--git", str(untagged)), "has no version tags")
    c.says("so is a version that is not one",
           run_bjo(app, "dep", "add", "u", "--path", "../u", "--version", "1.x"), "'1.x' is not a version")
    c.says("and a name that is not one", run_bjo(app, "dep", "add", "a(b", "--path", "../u"),
           "is not a package name")
    c.says("and a dependency with no source", run_bjo(app, "dep", "add", "u"), "--git URL or --path DIR")
    c.that("none of which changed the manifest", (app / "manifest.bjodat").read_text() == made)

    # Comments, entries on one line, and entries in the middle.
    edited = work / "edited"
    write(edited / "manifest.bjodat", DEP_MANIFEST)
    c.worked("dep add after an entry with a comment after the clause",
             run_bjo(edited, "dep", "add", "c", "--path", "../c"))
    c.worked("dep add --nuget with a version to a clause on one line",
             run_bjo(edited, "dep", "add", "--nuget", "X.Two", "--version", "2.0.0"))
    c.that("each goes under the first entry, and the comments stay",
           (edited / "manifest.bjodat").read_text() == DEP_MANIFEST
           .replace('(package (name (b)) (source (path (dir "../b"))))) ; end of depends',
                    '(package (name (b)) (source (path (dir "../b"))))\n'
                    '    (package (name (c))\n             (source (path (dir "../c"))))) ; end of depends')
           .replace('(packages (nuget (id "X.One") (version "1.0.0"))))',
                    '(packages (nuget (id "X.One") (version "1.0.0"))\n'
                    '            (nuget (id "X.Two") (version "2.0.0"))))'),
           (edited / "manifest.bjodat").read_text())
    c.worked("dep remove a, with the comment after it", run_bjo(edited, "dep", "remove", "a"))
    c.worked("dep remove --nuget ignores the case of the id",
             run_bjo(edited, "dep", "remove", "--nuget", "x.one"))
    text = (edited / "manifest.bjodat").read_text()
    c.that("the entry goes with its line and its comment, and the comment before it stays",
           "    ;; first\n    (package (name (b))" in text and "why a" not in text, text)
    for name in ("b", "c"):
        run_bjo(edited, "dep", "remove", name)
    run_bjo(edited, "dep", "remove", "--nuget", "X.Two")
    c.that("the last entry of a clause takes the clause with it",
           (edited / "manifest.bjodat").read_text()
           == '(package\n  (name (app)) ; the app\n  (version "0.1.0")\n  )\n',
           (edited / "manifest.bjodat").read_text())
    c.failed("dep takes no build flags", run_bjo(edited, "dep", "-d", "add", "x", "--path", "y"))
    c.failed("dep refuses a verb it does not know", run_bjo(edited, "dep", "frob"))
    c.failed("dep needs a project", run_bjo(work, "dep", "add", "x", "--path", "y"))

    # The newest NuGet version, from the sources NuGet.config names.
    if not shutil.which("dotnet"):
        c.that("SKIPPED: no dotnet on PATH", True)
        return
    feed, env, _ = make_feed(work)
    nuget_config(app, feed)
    newest = run_bjo(app, "dep", "add", "--nuget", "bjo.testgreeter", env=env)
    c.worked("dep add --nuget with no version", newest)
    c.says("adds the newest, as the feed spells its id", newest, "NuGet package Bjo.TestGreeter 1.1.0")
    c.that("in a (packages ...) clause", '(packages\n    (nuget (id "Bjo.TestGreeter") (version "1.1.0")))'
           in (app / "manifest.bjodat").read_text(), (app / "manifest.bjodat").read_text())
    c.that("dep list names it", ["Bjo.TestGreeter", "packages", "1.1.0", "nuget"]
           in [l.split() for l in run_bjo(app, "dep", "list").stdout.splitlines()])
    c.says("a package no source has is refused",
           run_bjo(app, "dep", "add", "--nuget", "No.Such.Package", env=env), "no NuGet package No.Such.Package")


@test("task")
def test_task(work, c):
    loose = work / "loose"
    loose.mkdir(parents=True)

    none = run_bjo(loose, "task")
    c.failed("bjo task with no tasks.bjo is refused", none)
    c.says("and it says there is none", none, "there is no tasks.bjo")

    write(loose / "tasks.bjo", TASKS_BJO)
    listed = run_bjo(loose, "task")
    c.worked("bjo task lists the tasks", listed)
    c.says("with their summaries", listed, "  deploy                Publishes.")
    c.that("and builds no entry point", not (loose / ".bjo" / "tasks" / "main.exe").exists())
    c.that("and lists no type", "Level" not in listed.stdout, listed.stdout)

    ran = run_bjo(loose, "task", "deploy", "prod", "--dry-run", "--jobs", "8", "--level", "fast")
    c.worked("bjo task runs a task with typed arguments", ran)
    c.says("and gives it the values", ran, "deploy prod dry-run=#t jobs=8 level=Fast")
    c.that("once runs build one time", ran.stdout.count("building") == 1, ran.stdout)

    defaults = run_bjo(loose, "task", "deploy", "prod")
    c.says("an absent keyword takes its default", defaults, "deploy prod dry-run=#f jobs=4 level=Safe")

    wrong = run_bjo(loose, "task", "deploy", "--jobs", "four", "prod")
    c.that("a wrong argument exits with 2", wrong.returncode == 2, said(wrong))
    c.says("and names the option", wrong, "bjo task deploy: --jobs takes an int, not 'four'.")
    c.that("and the task does not run", "deploy prod" not in wrong.stdout, wrong.stdout)

    helped = run_bjo(loose, "task", "deploy", "--help")
    c.worked("bjo task NAME --help", helped)
    c.says("shows the usage", helped, "Usage: bjo task deploy [OPTIONS] HOST")
    c.says("and the docs of the arguments", helped, "--jobs INT        How many at once. [default: 4]")
    c.says("and the choices", helped, "--level fast|safe")

    unknown = run_bjo(loose, "task", "dploy")
    c.that("an unknown task exits with 2", unknown.returncode == 2, said(unknown))
    c.says("and suggests one", unknown, "Did you mean deploy?")

    counted = run_bjo(loose, "task", "count", "a", "b", "--", "--c")
    c.says("a List parameter takes the rest", counted, "3 words")
    c.that("an int task gives the exit code", run_bjo(loose, "task", "status", "7").returncode == 7)

    # An edit adds a task, and the entry point is written again.
    write(loose / "tasks.bjo", TASKS_BJO.replace("(export build", "(export hello build") + """
(:doc hello (summary "Says hello."))
(: (-> void))
(defun (hello) (println "hello"))
""")
    c.says("an edit to tasks.bjo adds a task", run_bjo(loose, "task", "hello"), "hello")

    # task-run gives the program the terminal; task-run! ends the task when
    # the program fails.
    write(loose / "tasks.bjo", """(export shell shell-or-stop shell-in)
(import (std prelude))
(import (bjo task))
(:doc shell (summary "Runs sh.") (arg script "The script.") (returns "Its exit code."))
(: (-> string int))
(defun (shell script)
  (println "before")
  (match (task-run ["sh" "-c" script]) ((Ok code) code) ((Err e) (raise e))))
(:doc shell-or-stop (summary "Runs sh, and stops when it fails.") (arg script "The script."))
(: (-> string void))
(defun (shell-or-stop script)
  (task-run! ["sh" "-c" script])
  (println "after"))
(:doc shell-in (summary "Runs sh in a directory.") (arg dir "The directory.") (arg script "The script."))
(: (-> string string void))
(defun (shell-in dir script)
  (task-run! ["sh" "-c" script] #:directory (Some dir)))
""")
    shell = run_bjo(loose, "task", "shell", "echo from-sh; exit 3")
    c.that("task-run gives the exit code", shell.returncode == 3, said(shell))
    c.that("and the output is in order", "before\nfrom-sh\n" in shell.stdout, shell.stdout)
    stopped = run_bjo(loose, "task", "shell-or-stop", "exit 4")
    c.that("task-run! ends the task with the code", stopped.returncode == 4, said(stopped))
    c.says("and names the command", stopped, "bjo task: sh -c exit 4 exited with 4")
    c.that("and the task does not go on", "after" not in stopped.stdout, stopped.stdout)
    c.says("task-run! goes on when it works", run_bjo(loose, "task", "shell-or-stop", "true"), "after")
    (loose / "sub").mkdir(exist_ok=True)
    c.says("#:directory sets the working directory",
           run_bjo(loose, "task", "shell-in", "sub", "basename $(pwd)"), "sub")

    # Every export has docs, and is a task or a type.
    write(loose / "tasks.bjo", "(export bare)\n(import (std prelude))\n(: (-> void))\n(defun (bare) (println 1))\n")
    bare = run_bjo(loose, "task")
    c.failed("an export without docs is refused", bare)
    c.says("and it names the export", bare, "bare is exported and has no (:doc bare ...)")
    write(loose / "tasks.bjo", '(export answer)\n(import (std prelude))\n'
                               '(:doc answer (summary "A value."))\n(: string)\n(def answer "x")\n')
    value = run_bjo(loose, "task")
    c.failed("an exported value is refused", value)
    c.says("and it says what tasks.bjo exports", value, "answer is exported and is not a task")
    write(loose / "tasks.bjo", '(export name)\n(import (std prelude))\n'
                               '(:doc name (summary "A string.") (returns "It."))\n(: (-> string))\n'
                               '(defun (name) "x")\n')
    returns = run_bjo(loose, "task")
    c.failed("a function that returns a string is refused", returns)
    c.says("and it says what a task returns", returns, "A task returns void, or an int")

    # In a project: tasks.bjo in the root, found from below it, with a
    # package that only the tasks depend on.
    helper = make_package(work / "helper", "helper", "0.1.0")
    project = work / "proj"
    write(project / "manifest.bjodat",
          '(package\n  (name (proj))\n  (version "0.1.0")\n'
          '  (task-depends (package (name (helper)) (source (path (dir "../helper"))))))\n')
    write(project / "src" / "core.bjo", '(import (std prelude))\n(export one)\n(: one (-> int))\n(defun (one) 1)\n')
    write(project / "tasks.bjo", '(export greet)\n(import (std prelude))\n(import (helper core))\n'
                                 '(:doc greet (summary "Greets."))\n(: (-> void))\n'
                                 '(defun (greet) (println (hello)) (println (current-directory)))\n')
    (project / "src" / "deep").mkdir(parents=True)
    greeted = run_bjo(project / "src" / "deep", "task", "greet")
    c.worked("bjo task in a project, from a directory below its root", greeted)
    c.says("with a package from task-depends", greeted, "helper 0.1.0")
    c.says("and it runs in the project's root", greeted, "/proj\n")


# --- bjo sz ------------------------------------------------------------------

SZ_BJO = """(export configure)
(import (std prelude))
(import (samizdat author))
(import (samizdat doc))
(import (samizdat expand))

(: shout Command)
(defun (shout cx c) (inline (Str (string-upcase (body-text cx c)))))

(: configure (-> Setup Setup))
(defun (configure s)
  (record-set s (commands (map-set (record-ref s commands) "shout" shout))))
"""


@test("completions")
def test_completions(work, c):
    version = run_bjo(work, "--version")
    c.worked("bjo --version", version)
    c.that("names bjo and its version", version.stdout.startswith("bjo "), version.stdout)
    c.says("and .NET", version, ".NET ")
    c.says("and where bjo is", version, "Installed at ")
    c.failed("bjo version takes no arguments", run_bjo(work, "version", "x"))

    c.failed("bjo completions needs a shell", run_bjo(work, "completions"))
    unknown = run_bjo(work, "completions", "tcsh")
    c.failed("bjo completions rejects a shell it does not know", unknown)
    c.says("and names the ones it knows", unknown, "bash, fish or zsh")

    scripts = {}
    for shell in ("bash", "fish", "zsh"):
        printed = run_bjo(work, "completions", shell)
        c.worked(f"bjo completions {shell}", printed)
        scripts[shell] = work / f"bjo.{shell}"
        write(scripts[shell], printed.stdout)
    for shell in ("bash", "fish", "zsh"):
        if shutil.which(shell):
            checked = subprocess.run([shell, "-n", str(scripts[shell])], capture_output=True, text=True)
            c.that(f"the {shell} script parses", checked.returncode == 0, checked.stderr)

    project = work / "tasky"
    project.mkdir()
    write(project / "manifest.bjodat", '(package (name (tasky)) (version "0.1.0"))\n')
    write(project / "tasks.bjo", TASKS_BJO)
    (project / "src").mkdir()
    names = run_bjo(project / "src", "completions", "--tasks")
    c.worked("bjo completions --tasks", names)
    c.that("prints the task names of the project, types left out",
           names.stdout.split() == ["build", "deploy", "count", "status"], names.stdout)
    c.that("and compiles nothing", not (project / ".bjo" / "tasks").exists())
    empty = run_bjo(work, "completions", "--tasks")
    c.that("prints nothing without a tasks.bjo", empty.returncode == 0 and empty.stdout == "", said(empty))

    env = dict(os.environ, PATH=f"{BJO.parent}{os.pathsep}{os.environ.get('PATH', '')}")

    def bash_completes(words, cword):
        script = f'source "{scripts["bash"]}"; COMP_WORDS=({words}); COMP_CWORD={cword}; _bjo; echo "${{COMPREPLY[*]}}"'
        done = subprocess.run(["bash", "-c", script], cwd=project, env=env, capture_output=True, text=True)
        return done.stdout.split()

    c.that("bash completes the commands", "completions" in bash_completes('bjo ""', 1))
    c.that("and the dep subcommands", bash_completes('bjo dep ""', 2) == ["add", "remove", "list"])
    c.that("and the flags of a command", bash_completes('bjo fmt --c', 2) == ["--check"])
    c.that("and the task names", bash_completes('bjo task d', 2) == ["deploy"])

    if shutil.which("fish"):
        def fish_completes(line):
            script = f'source "{scripts["fish"]}"; complete -C "{line}"'
            done = subprocess.run(["fish", "-c", script], cwd=project, env=env, capture_output=True, text=True)
            return [l.split("\t")[0] for l in done.stdout.splitlines()]

        c.that("fish completes the dep subcommands", fish_completes("bjo dep ") == ["add", "list", "remove"])
        c.that("and the task names", fish_completes("bjo task -d ") == ["build", "count", "deploy", "status"])
        c.that("and nothing after a task named like a command", fish_completes("bjo task build ") == [])


@test("sz")
def test_sz(work, c):
    loose = work / "loose"
    write(loose / "docs" / "a.sz", '(meta (title "A"))\n@section{One}\nSee @link["sub/b.sz"]{b}.\n')
    write(loose / "docs" / "sub" / "b.sz", "@section{Two}\n")

    md = run_bjo(loose, "sz", "md", "docs/a.sz")
    c.worked("bjo sz md writes Markdown", md)
    c.that("beside the source, with the links to .sz files rewritten",
           (loose / "docs" / "a.md").exists()
           and (loose / "docs" / "a.md").read_text() == "# A\n\n## One\n\nSee [b](sub/b.md).\n",
           said(md))
    c.worked("--check passes when the output is up to date", run_bjo(loose, "sz", "md", "--check", "docs/a.sz"))
    write(loose / "docs" / "a.md", "edited\n")
    stale = run_bjo(loose, "sz", "md", "--check", "docs/a.sz")
    c.failed("--check fails when it is not", stale)
    c.says("and names the output", stale, "docs/a.md is not what docs/a.sz gives")
    c.that("and writes nothing", (loose / "docs" / "a.md").read_text() == "edited\n")

    out = run_bjo(loose, "sz", "html", "--fragment", "-o", "-", "docs/sub/b.sz")
    c.worked("bjo sz html -o - writes to standard output", out)
    c.that("only the output", out.stdout == '<h2 id="two">Two</h2>\n', out.stdout)

    built = run_bjo(loose, "sz", "build", "docs", "-o", "site")
    c.worked("bjo sz build writes a site", built)
    c.that("under the same relative paths", (loose / "site" / "sub" / "b.html").exists(), said(built))
    c.says("and says what it wrote", built, "2 files, 2 written, 0 with errors.")
    c.says("a second build writes nothing", run_bjo(loose, "sz", "build", "docs", "-o", "site"),
           "2 files, 0 written, 0 with errors.")

    c.says("bjo sz outline shows the headings and their ids", run_bjo(loose, "sz", "outline", "docs/a.sz"),
           "One  #one")
    write(loose / "bad.sz", "@shout{x}\n")
    bad = run_bjo(loose, "sz", "check", "bad.sz")
    c.failed("bjo sz check fails for an unknown command", bad)
    c.says("and says where it is", bad, "bad.sz:1:1: @shout: there is no such command")
    write(loose / "links.sz", '@section{Here}\n@link["docs/a.sz#one"]{ok} @link["docs/a.sz#two"]{bad} @link["#here"]{self}\n')
    listed = run_bjo(loose, "sz", "links", "links.sz")
    c.worked("bjo sz links lists the links", listed)
    c.says("with their text", listed, "docs/a.sz#two  bad")
    linked = run_bjo(loose, "sz", "links", "--check", "links.sz")
    c.failed("bjo sz links --check fails for a link to an id that is not there", linked)
    c.says("and names the link and why", linked,
           "links.sz: docs/a.sz#two  bad: docs/a.sz has no heading or anchor with the id two")
    c.that("and only that link", "#one" not in linked.stdout and "#here" not in linked.stdout, linked.stdout)
    c.says("and counts them", linked, "1 broken link.")
    write(loose / "links.sz", '@link["docs/a.sz#one"]{ok}\n')
    c.worked("--check passes when every link goes somewhere", run_bjo(loose, "sz", "links", "--check", "links.sz"))
    wrong = run_bjo(loose, "sz", "mdd")
    c.that("an unknown command exits with 2", wrong.returncode == 2, said(wrong))
    c.says("and says the nearest one", wrong, "Did you mean md?")

    # sz.bjo adds the project's own commands to each command of bjo sz.
    write(loose / "sz.bjo", SZ_BJO)
    shouted = run_bjo(loose, "sz", "html", "--fragment", "-o", "-", "bad.sz")
    c.worked("with sz.bjo, its commands work", shouted)
    c.that("as it defines them", shouted.stdout == "<p>X</p>\n", said(shouted))
    c.says("and bjo sz commands lists them", run_bjo(loose, "sz", "commands"), "@shout")
    c.that("the entry point is in .bjo/sz", (loose / ".bjo" / "sz" / "main.bjo").exists())


def run_test(name, fn):
    """One test in its own work directory. Returns its checks and seconds."""
    work = WORK / name.replace(" ", "_")
    work.mkdir(parents=True, exist_ok=True)
    c = Checks(name)
    started = time.time()
    try:
        fn(work, c)
    except Exception as e:
        c.that("the test ran to the end", False, f"{type(e).__name__}: {e}")
    return c, time.time() - started


def parse_args(argv):
    """Patterns, and `-j N`: how many tests run at the same time."""
    patterns, jobs = [], os.cpu_count() or 4
    args = iter(argv)
    for arg in args:
        if arg == "-j":
            jobs = int(next(args))
        elif arg.startswith("-j"):
            jobs = int(arg[2:])
        else:
            patterns.append(arg)
    return patterns, max(1, jobs)


def main():
    patterns, jobs = parse_args(sys.argv[1:])

    if not BJO.exists():
        print(f"{RED}No bjo launcher at {BJO}{NC}")
        return 1

    # The standard library first, in one process. The tests run at the same
    # time, and with a stale standard library several of them would rebuild
    # the same module at once.
    stdlib = subprocess.run([str(ROOT / "build_std.sh")], stdin=subprocess.DEVNULL,
                            capture_output=True, text=True)
    if stdlib.returncode != 0:
        print(f"{RED}The standard library does not build:{NC}\n{said(stdlib)[-2000:]}")
        return 1

    # The launcher builds what is missing or stale, so this also says whether
    # `bjo` itself still compiles.
    ready = subprocess.run([str(BJO), "help"], capture_output=True, text=True)
    if ready.returncode != 0:
        print(f"{RED}bjo does not run:{NC}\n{said(ready)}")
        return 1

    if WORK.exists():
        shutil.rmtree(WORK)
    WORK.mkdir(parents=True)

    print(f"{BLUE}=== bjo tests ==={NC}\n")
    total, failed = 0, 0
    started = time.time()

    selected = [(name, fn) for name, fn in TESTS
                if not patterns or any(p in name for p in patterns)]

    # Each test has its own work directory, and nothing a test runs writes
    # outside it: `bjo` keeps its state in the project's `.bjo/`, and the
    # NuGet tests restore into a package cache of their own. So the tests run
    # at the same time. The results are printed in the order of the file.
    with ThreadPoolExecutor(max_workers=jobs) as pool:
        futures = [pool.submit(run_test, name, fn) for name, fn in selected]
        for (name, _), future in zip(selected, futures):
            c, seconds = future.result()
            total += c.total
            failed += len(c.failures)
            mark = f"{GREEN}PASS{NC}" if not c.failures else f"{RED}FAIL{NC}"
            print(f"  [{mark}] {name} ({c.total - len(c.failures)}/{c.total}, {seconds:.1f}s)",
                  flush=True)
            for failure in c.failures:
                print(f"         {YELLOW}{failure}{NC}")

    print(f"\n{BLUE}=== Summary ==={NC}")
    print(f"Checks: {total - failed}/{total} held")
    print(f"Time:   {time.time() - started:.1f}s")
    if failed:
        print(f"\n{RED}{failed} checks failed.{NC}")
        return 1
    print(f"\n{GREEN}Everything bjo was asked to do, it did.{NC}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
