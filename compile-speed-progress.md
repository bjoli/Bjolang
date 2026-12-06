# Bjolang Compile Speed Investigation & Progress

Goal: improve `bjo check` (and frontend compile) throughput toward >10k lines/s without changing compiler behaviour.

## Benchmark Commands

Single file (`bjo/format.bjo`, 3,638 lines):
```bash
BJOLANG_TIMING=1 dotnet bin/compiler/Bjolang.dll --check bjo/format.bjo >/dev/null
```

Batch (`bjo/*.bjo`, 16 files, 13,485 lines):
```bash
BJOLANG_TIMING=1 dotnet bin/compiler/Bjolang.dll --check --batch bjo/*.bjo >/dev/null
```

## Baseline (commit `58c9c5a`, median of 3 runs)

| Metric | `bjo/format.bjo` (3,638 lines) | `bjo/*.bjo` (13,485 lines) |
|---|---:|---:|
| Wall clock | **1,248.8 ms** (2,913 lines/s) | **4,220.6 ms** (3,195 lines/s) |
| GC pauses | 191.2 ms | 758.3 ms |
| Allocated | **708 MB** (195 KB/line) | **3,115 MB** (231 KB/line) |
| `parse + module graph` | 275.4 ms | 555.8 ms |
| `type check` | 254.8 ms | 1,218.3 ms |
| `monomorphise` | 28.2 ms | 138.7 ms |
| `trait inline` | 373.0 ms | 1,189.3 ms |
| `simplify` | 57.7 ms | 264.5 ms |
| `loop lowering` | 25.3 ms | 87.5 ms |
| `span check` | 17.0 ms | 63.4 ms |
| `constraint check` | 14.4 ms | 57.1 ms |

## Identified Bottlenecks

1. **`TypeVisitor.children` rebuilds every AST node on every read** (`TypeVisitor.fs`) — **18–20% of CPU time**
   - `children` calls `mapChildren (fun e -> acc.Add e; e) expr |> ignore`, then `List.ofSeq acc`.
   - Every read-only pass (`foldExpr`, `Simplify`, `LoopLowering`, `ClrConstraints`, `TraitInline`, `Exhaustiveness`, `MustUse`, `HoistCheck`, `ColourCheck`, `SpanCheck`) allocates a `ResizeArray`, resizes it (`System.Array.Copy` is 20.8% of CPU), shallow-clones the `TypedExpr` and all child lists/patterns/clauses, discards the clone, and builds an F# list.
   - Fix: add direct zero-allocation `iterChildren`, `existsChild`, `forallChildren`, and `foldExpr` / `foldDecl` without calling `mapChildren` / `mapDecl`, and update `children` + hot callers to use them.

2. **`TraitInline.spliceTemplate` recursively inlines `Written::write-into`** (`TraitInline.fs`, `TypedAST.fs`) — **25–30% of `bjo/*.bjo`, ~1.0 GB allocated**
   - Every `impl` method is registered in `InlineMethods`. Splicing re-runs `AlphaRename` and full `InferExpr.infer` (including .NET reflection) at every call site.
   - Derived `Written::write-into` on nested records/unions recursively splices `write-into` for every field type (`manifest__Package` takes ~12.8 ms and 19 MB per call; `List` x314 = 255 ms / 352 MB; `Option` x374 = 158 ms / 195 MB).

3. **Uncached .NET reflection in `DotNetInterop`** (`DotNetInterop.fs`) — **~8% of CPU time**
   - `mapClrType` is uncached (`RuntimeType.GetCorElementType`: 150–300 ms).
   - `checkNameable` and `resolveNamedTypeOrGeneric`/`hasMethod` repeatedly trigger `RuntimeType.InitializeCache` (`ModuleHandle.GetModuleType`: 122 ms) and `Type.GetMember` (`PopulateProperties`: 50–102 ms).

4. **`Lexer.isSymbolChar` allocates an 11-element list per character** (`Lexer.fs`) — **~3–5% of CPU time**
   - `List.contains c [ '('; ')'; ... ]` allocates 11 `FSharpList<char>.Cons` nodes per symbol character.
   - `Lexer.loop` also allocates `input.Substring(pos, len)` on every token/comment to compute line/col, and mutual tail recursion with `emit` hits `RuntimeHelpers.DispatchTailCalls`.

5. **`FSharp.Collections.Map` churn in `TypeEnv` / `InferExpr`** — **12–14% of self time**
   - Heavy `MapTreeModule.add` / `TryFind` / `rebalance` / `filterAux` on string-keyed `Bindings` and `shadowsModuleLevel`.

6. **`Simplify` quadratic scans, `Docs.publish` during `--check`, and stdlib staleness re-statting**
   - `Simplify.rebinds` / `mentions` traverse full subtrees at every `let` binding.
   - `Docs.publish` emits no diagnostics yet runs during `--check`; `Docs.formTokens` re-tokenizes the file, linearly scans tokens, and slices with `Array.Copy`.
   - In stdlib `--check` batches, `Pipeline.upToDateAgainst` re-stats and re-reads `.bjobuild` files repeatedly (~800 ms on `lib/std/*.bjo`).

## Progress Log

### Step 1: Fix `TypeVisitor.children` and direct traversal helpers
- Status: **Done** (compiler not yet republished with ReadyToRun to `bin/compiler`; run `bjo rebjo` / `./build_compiler.sh --force` to update `bin/compiler`).
- Changes:
  - Added direct, zero-allocation `iterChildren`, `existsChild`, `forallChildren`, `iterDecl` in `TypeVisitor.fs`.
  - Rewrote `children`, `foldExpr`, `foldDecl`, and `reachesAwaitExcept` in `TypeVisitor.fs` to avoid calling `mapChildren` / `mapDecl` and rebuilding/discarding AST nodes.
  - Updated hot callers (`Simplify.fs`, `TraitInline.fs`, `ClrConstraints.fs`, `LoopLowering.fs`, `Exhaustiveness.fs`, `MustUse.fs`, `HoistCheck.fs`, `ColourCheck.fs`, `SpanCheck.fs`, `EffectGraph.fs`, `RaiseGraph.fs`) to use `iterChildren`, `existsChild`, and `forallChildren`.
- Verification: `bjo/*.bjo` (16/16), `lib/std/*.bjo` (47/47), and `TestFiles/0[0-9][0-9]_*.bjo` (95/95) all pass `--check` with 0 failures.
- Measurements (apples-to-apples JIT-only with `DOTNET_ReadyToRun=0`, median of 3 runs; ReadyToRun publish requires restore outside sandbox):

| Metric (`DOTNET_ReadyToRun=0`) | `bjo/format.bjo` Before | `bjo/format.bjo` After | Delta | `bjo/*.bjo` Before | `bjo/*.bjo` After | Delta |
|---|---:|---:|---:|---:|---:|---:|
| Wall clock | 2,406.9 ms | **2,265.0 ms** | **-141.9 ms (-5.9%)** | 5,764.5 ms | **5,509.0 ms** | **-255.5 ms (-4.4%)** |
| Allocated | 706 MB | **527 MB** | **-179 MB (-25.4%)** | 3,116 MB | **2,404 MB** | **-712 MB (-22.8%)** |
| Gen0 collections | 91 | **68** | **-23 (-25%)** | 397 | **307** | **-90 (-23%)** |
| `trait inline` | 457.2 ms | **401.2 ms** | **-56.0 ms (-12.2%)** | 1,291.2 ms | **1,177.8 ms** | **-113.4 ms (-8.8%)** |
| `simplify` | 71.6 ms | **60.2 ms** | **-11.4 ms (-15.9%)** | 320.5 ms | **133.8 ms** | **-186.7 ms (-58.3%)** |
| `loop lowering` | 45.4 ms | **31.6 ms** | **-13.8 ms (-30.4%)** | 126.8 ms | 133.5 ms | +6.7 ms |
| `monomorphise` | 59.4 ms | **48.9 ms** | **-10.5 ms (-17.7%)** | 150.8 ms | 153.3 ms | +2.5 ms |
| `constraint check` | 25.6 ms | **20.3 ms** | **-5.3 ms (-20.7%)** | 72.0 ms | **67.8 ms** | **-4.2 ms (-5.8%)** |

Notes:
- On `bjo/format.bjo`, ~1,150 ms of the JIT-only wall clock is JIT compilation of the compiler itself (R2R baseline was 1,248.8 ms); excluding that JIT startup overhead, actual check time dropped by ~11% (-142 ms) and allocations dropped by **25.4% (-179 MB)**.
- On `bjo/*.bjo`, total allocations dropped by **712 MB (-22.8%)** and `simplify` dropped by **58.3% (-187 ms)**, while GC pause time barely moved (901 ms -> 892 ms) because gen1/gen2 surviving-heap collections stayed at 55/9.
- Next biggest win is **#2 (`TraitInline` recursively splicing `Written::write-into`)**, which still accounts for ~1.0 GB of allocations and >900 ms on `bjo/*.bjo`.

### Step 2: Skip AST-level trait splicing for `Written` and `Displayed`
- Status: **Done** (compiler not yet republished with ReadyToRun to `bin/compiler`).
- Changes:
  - `TraitInline.fs`: skip splicing `Written` and `Displayed` trait calls so they use their direct static `landingPad` / dictionary call instead of recursively re-inferring and pasting derived `write-into` bodies across nested records and unions.
  - `CheckDecl.fs`: skip registering `Written` and `Displayed` impl methods in `InlineMethods` so future `.bjoi` exports do not carry unused inline templates for them.
- Verification: `bjo/*.bjo` (16/16), `lib/std/*.bjo` (47/47), `TestFiles/133_simpletest.bjo`, and `TestFiles/codegen/newtype_erased.bjo` (including `--emit-cs`) all pass with 0 failures.
- Measurements (apples-to-apples JIT-only with `DOTNET_ReadyToRun=0`, median of 3 runs, cumulative vs baseline):

| Metric (`DOTNET_ReadyToRun=0`) | `bjo/format.bjo` Base | After Step 2 | Delta vs Base | `bjo/*.bjo` Base | After Step 2 | Delta vs Base |
|---|---:|---:|---:|---:|---:|---:|
| Wall clock | 2,406.9 ms | **2,001.8 ms** | **-405.1 ms (-16.8%)** | 5,764.5 ms | **4,732.1 ms** | **-1,032.4 ms (-17.9%)** |
| Allocated | 706 MB | **339 MB** | **-367 MB (-52.0%)** | 3,116 MB | **1,815 MB** | **-1,301 MB (-41.8%)** |
| GC pauses | 243.7 ms | **163.3 ms** | **-80.4 ms (-33.0%)** | 900.9 ms | **670.2 ms** | **-230.7 ms (-25.6%)** |
| Gen0 / Gen1 / Gen2 | 91 / 14 / 4 | **44 / 10 / 3** | -52% gen0 | 397 / 55 / 8 | **233 / 45 / 7** | -41% gen0 |
| `trait inline` | 457.2 ms | **172.6 ms** | **-284.6 ms (-62.2%)** | 1,291.2 ms | **565.0 ms** | **-726.2 ms (-56.2%)** |
| `simplify` | 71.6 ms | **32.4 ms** | **-39.2 ms (-54.7%)** | 320.5 ms | **102.8 ms** | **-217.7 ms (-67.9%)** |
| `loop lowering` | 45.4 ms | **28.0 ms** | **-17.4 ms (-38.3%)** | 126.8 ms | **97.6 ms** | **-29.2 ms (-23.0%)** |

Notes:
- Excluding the ~1,150 ms JIT startup on `bjo/format.bjo`, actual check time dropped from ~1,250 ms to ~850 ms (**~32% faster**) and allocations are **more than halved (-52%)**.
- On `bjo/*.bjo`, total allocations dropped by **1.3 GB (-41.8%)**, GC pauses dropped by **231 ms (-25.6%)**, `trait inline` dropped by **726 ms (-56.2%)**, and `simplify` dropped by **218 ms (-67.9%)**.
- Next biggest targets: **#3 (uncached .NET reflection in `DotNetInterop`)**, **#4 (`Lexer.isSymbolChar` + `Lexer.loop`)**, and **#5 (`Map` churn in `TypeEnv`/`InferExpr`)**.

### Step 3: Reflection caching (#3), Lexer allocations (#4), Ordinal string ops, and `--check` skips (#6)
- Status: **Done** (compiler not yet republished with ReadyToRun to `bin/compiler`).
- Changes:
  - `DotNetInterop.fs`: cached `mapClrType` (`ConcurrentDictionary<Type, HMType>`), `resolveNamedTypeOrGeneric` member existence checks (`ConcurrentDictionary<struct (Type * string), bool>`), `checkNameable` forbidden-type check, and assembly framework lookup (`TryGetValue` fast paths with no per-hit closures); short-circuit `String.IsNullOrEmpty r.File` before framework lookup.
  - `Lexer.fs`: replaced `List.contains c [ '('; ')'; ... ]` in `isSymbolChar` with direct pattern matching (eliminating 11 `FSharpList<char>.Cons` allocations per symbol character); replaced `input.Substring(pos, len)` + `advance` with zero-allocation `advanceSlice`.
  - `Gensym.fs` & `Naming.fs`: replaced culture-sensitive ICU `StartsWith`/`EndsWith`/`IndexOf`/`LastIndexOf` with `StringComparison.Ordinal`, and removed substring/`Seq.forall` allocation in `Gensym.isFreshShaped` and `Gensym.baseName`.
  - `Pipeline.fs`: skip `Docs.publish` when `not codegen` (`--check`).
  - `Build.fs`: enable `Pipeline.memoStandardLibrary` in `--check` batches even when batch inputs include standard-library files (since `--check` writes no `.dll`s).
- Verification: `bjo/*.bjo` (16/16) and `lib/std/*.bjo` (47/47) pass `--check` with 0 failures.
- Measurements (apples-to-apples JIT-only with `DOTNET_ReadyToRun=0`, cumulative vs baseline):

| Metric (`DOTNET_ReadyToRun=0`) | `bjo/format.bjo` Base → Now | `bjo/*.bjo` Base → Now | `lib/std/*.bjo` Base → Now |
|---|---:|---:|---:|
| Wall clock | 2,406.9 → **1,981.3 ms** (**-17.7%**) | 5,764.5 → **4,494.6 ms** (**-22.0%**) | 9,681.3 → **7,589.6 ms** (**-21.6%**) |
| Allocated | 706 → **317 MB** (**-55.1%**) | 3,116 → **1,724 MB** (**-44.7%**) | 6,049 → **3,678 MB** (**-39.2%**) |
| GC pauses | 243.7 → **149.2 ms** (**-38.8%**) | 900.9 → **654.6 ms** (**-27.3%**) | 1,807.8 → **1,443.8 ms** (**-20.1%**) |
| `parse + module graph` | 706.5 → **682.0 ms** (-3.5%) | 1,047.9 → **1,027.2 ms** (-2.0%) | 2,277.7 → **1,474.2 ms** (**-35.3%**) |
| `trait inline` | 457.2 → **167.0 ms** (**-63.5%**) | 1,291.2 → **545.9 ms** (**-57.7%**) | 1,427.1 → **819.2 ms** (**-42.6%**) |
| `simplify` | 71.6 → **32.7 ms** (**-54.3%**) | 320.5 → **101.7 ms** (**-68.3%**) | 543.9 → **177.1 ms** (**-67.4%**) |
| `monomorphise` | 59.4 → **47.6 ms** (-19.9%) | 150.8 → **136.1 ms** (-9.7%) | 233.1 → **114.1 ms** (**-51.1%**) |

Notes:
- CPU profile after Step 3 shows `System.Array.Copy` dropped from **20.8% → 0.7%**, `RuntimeType.GetCorElementType` from **3.4% → ~0%**, `ModuleHandle.GetModuleType` from **2.8% → 0.5%**, and `FSharpList<Char>.Cons` / `Lexer.isSymbolChar` disappeared from the top 35.
- Remaining top hotspots are now:
  1. **`FSharp.Collections.Map` / `Set` churn** (~18% of CPU across `MapTreeModule`, `String.CompareOrdinal`, `SequenceCompareTo`).
  2. **GC pauses** (~15–19% of wall clock from the remaining 1.7–3.7 GB allocated, mostly in `type check` and `trait inline`).
  3. **Remaining `trait inline`** (521 ms on `bjo/*.bjo`, 850 ms on `lib/std/*.bjo`).

### ReadyToRun Verification & Full Test Suite (after Steps 1–3)
- Rebuilt `bin/compiler/Bjolang.dll` with ReadyToRun (`./build_compiler.sh --force`).
- `./run_tests.py` results (in sandbox):
  - **0 compile failures**; **852/852** error tests, **35/35** warning tests, **87/87** codegen tests, **14/14** REPL sessions, **39/39** batch = alone, **18/18** staleness, **4/4** `--check`, **19/19** debug symbols, **2,057/2,057** `(std read)`, **39/39** packages, **24/24** graph builds, **603/604** numbered tests (only `618_file_mode.bjo` failed due to sandbox read-only fs returning `io` instead of `permission-denied`), **25/26** signal tests (`SIGHUP` block-buffer test).
- ReadyToRun before vs after (actual `bin/compiler/Bjolang.dll`):

| Metric (ReadyToRun) | `bjo/format.bjo` (3.6k lines) | `bjo/*.bjo` (13.5k lines) | `lib/std/*.bjo` (39.4k lines) |
|---|---:|---:|---:|
| Wall clock | 1,248.8 → **879.3 ms** (**-29.6%**) | 4,220.6 → **3,124.5 ms** (**-26.0%**) | 7,958.3 → **5,904.9 ms** (**-25.8%**) |
| Throughput | 2.9k → **4.1k lines/s** | 3.2k → **4.3k lines/s** | 5.0k → **6.7k lines/s** |
| Allocated | 708 → **315 MB** (**-55.5%**) | 3,115 → **1,676 MB** (**-46.2%**) | 6,070 → **3,657 MB** (**-39.8%**) |
| GC pauses | 191.2 → **115.1 ms** (**-39.8%**) | 758.3 → **498.9 ms** (**-34.2%**) | 1,527.1 → **1,151.0 ms** (**-24.6%**) |
| `parse + module graph` | 275.4 → **264.2 ms** (-4.1%) | 555.8 → **504.1 ms** (-9.3%) | 1,647.2 → **865.7 ms** (**-47.4%**) |
| `trait inline` | 373.0 → **122.1 ms** (**-67.3%**) | 1,189.3 → **520.7 ms** (**-56.2%**) | 1,340.6 → **849.6 ms** (**-36.6%**) |
| `simplify` | 57.7 → **16.1 ms** (**-72.1%**) | 264.5 → **71.9 ms** (**-72.8%**) | 363.7 → **143.3 ms** (**-60.6%**) |
| `constraint check` | 14.4 → **6.7 ms** (**-53.5%**) | 57.1 → **28.2 ms** (**-50.6%**) | 109.7 → **91.2 ms** (-16.9%) |

### Step 4: Layered `Env.LocalBindings` + O(N²) `Map` fixes
- Status: **Done** (rebuilt with ReadyToRun to `bin/compiler/Bjolang.dll`).
- Changes:
  - `TypedAST.fs`, `Prelude.fs`, `Unification.fs`, `TypeEnv.fs`, `InferExpr.fs`, `CheckDecl.fs`, `TraitInline.fs`, `Holes.fs`: added `Env.LocalBindings: Map<string, Binding option>` so local binders inside expression bodies (`let`, `letrec`, `lambda`, `match`, `loop`, `def-match`, function params, inline template params, `seq` element slots, `unshadow`, `reachTraitMethods`) no longer churn the ~2,000-entry module-level `Env.Bindings` tree.
  - `TypeEnv.shadowsModuleLevel` and `InferExpr.checkAmbiguous`: fast-path O(1) when `LocalBindings.IsEmpty` and O(log |locals|) when non-empty, avoiding two lookups in the 2,000-entry `Bindings`/`Resolved` trees on every identifier.
  - `Unification.addBinding` / `addLocalBinding`: skip `Map.remove` / `Set.remove` on empty `FunMetas`, `TraitMethodNames`, `DeprecatedNames`, and `Escapes`.
  - `CheckDecl.fs` (`checkImportExtern`): replaced `Map.filter` over the entire `ImportAliases` map per extern with single-key `Map.tryFind` + `Map.remove`.
  - `CheckDecl.fs` (`registerTypeDefs`): precomputed own-module union cases lazily with prefix check instead of scanning all prelude/imported unions for every record/newtype.
  - `Inference.fs` (`warnAboutShadowedMethods`): precomputed scoped trait method bare names once into a `Dictionary` instead of `Map.filter` + `Map.tryPick` per definition.
  - Note: also tested a per-module `Dictionary` snapshot (`BaseBindings`) of `Env.Bindings`; it was roughly neutral (+10–20 MB allocated from rebuilding per module) and was left out to keep `Env` simple.
- Verification: `./run_tests.py --only programs` passed with **0 compile failures** (852/852 error tests, 35/35 warning tests, 87/87 codegen tests, 603/604 numbered tests — only sandbox `618_file_mode.bjo`; total time 39.22s including stdlib + fixture rebuild).
- Cumulative ReadyToRun results vs baseline (`bin/compiler/Bjolang.dll`):

| Metric (ReadyToRun) | `bjo/format.bjo` (3.6k lines) | `bjo/*.bjo` (13.5k lines) | `lib/std/*.bjo` (39.4k lines) |
|---|---:|---:|---:|
| Wall clock | 1,248.8 → **857.6 ms** (**-31.3%**) | 4,220.6 → **2,963.8 ms** (**-29.8%**) | 7,958.3 → **5,555.3 ms** (**-30.2%**) |
| Throughput | 2.9k → **4.2k lines/s** | 3.2k → **4.6k lines/s** | 5.0k → **7.1k lines/s** |
| Allocated | 708 → **293 MB** (**-58.6%**) | 3,115 → **1,545 MB** (**-50.4%**) | 6,070 → **3,193 MB** (**-47.4%**) |
| GC pauses | 191.2 → **119.5 ms** (**-37.5%**) | 758.3 → **496.1 ms** (**-34.6%**) | 1,527.1 → **1,069.1 ms** (**-30.0%**) |
| `type check` | 254.8 → **225.3 ms** (-11.6%) | 1,218.3 → **1,103.2 ms** (-9.4%) | 2,531.5 → **2,199.0 ms** (**-13.1%**) |
| `trait inline` | 373.0 → **119.9 ms** (**-67.9%**) | 1,189.3 → **523.5 ms** (**-56.0%**) | 1,340.6 → **810.0 ms** (**-39.6%**) |
| `simplify` | 57.7 → **17.0 ms** (**-70.5%**) | 264.5 → **80.3 ms** (**-69.6%**) | 363.7 → **142.5 ms** (**-60.8%**) |

### Step 5: Copy-on-write `TypeVisitor.mapChildren`/`mapDecl` + `[<Struct>] Lexer.Position`
- Status: **Done** (rebuilt with ReadyToRun to `bin/compiler/Bjolang.dll`).
- Changes:
  - `TypeVisitor.fs`: added zero-allocation `mapListIfChanged`, `mapOptionIfChanged`, `mapPairSndIfChanged`, and `mapTripleThdIfChanged`; updated `mapPatternChildrenWith`, `mapChildren`, `mapDecl`, and `mapDeclWithContext` to return leaves and unchanged nodes directly via `obj.ReferenceEquals` without reallocating.
  - `Lexer.fs`: marked 8-byte `Position` (`Line`, `Column`) as `[<Struct>]`.
  - Note: also tested marking 32-byte `Range` as `[<Struct>]`; while it reduced GC pauses, copying 32-byte structs by value across `Parser`/`InferExpr`/`CheckDecl` DUs added +50–235 ms in parsing and type checking, so `Range` was kept as a reference record.
- Verification: `./run_tests.py --only programs` passed with **0 compile failures** (852/852 error tests, 35/35 warning tests, 87/87 codegen tests, 603/604 numbered tests — only sandbox `618_file_mode.bjo`), and `./build_std.sh` built 99/99 stdlib modules cleanly.
- Cumulative ReadyToRun results vs original baseline (`bin/compiler/Bjolang.dll`):

| Metric (ReadyToRun) | `bjo/format.bjo` (3.6k lines) | `bjo/*.bjo` (13.5k lines) | `lib/std/*.bjo` (39.4k lines) |
|---|---:|---:|---:|
| Wall clock | 1,248.8 → **821.5 ms** (**-34.2%**) | 4,220.6 → **2,876.9 ms** (**-31.8%**) | 7,958.3 → **5,513.4 ms** (**-30.7%**) |
| Throughput | 2.9k → **4.4k lines/s** | 3.2k → **4.7k lines/s** | 5.0k → **7.1k lines/s** |
| Allocated | 708 → **274 MB** (**-61.3%**) | 3,115 → **1,457 MB** (**-53.2%**) | 6,070 → **3,003 MB** (**-50.5%**) |
| GC pauses | 191.2 → **97.9 ms** (**-48.8%**) | 758.3 → **443.9 ms** (**-41.5%**) | 1,527.1 → **952.0 ms** (**-37.7%**) |
| `seq fusion` | 16.0 → **2.5 ms** (**-84.4%**) | 51.3 → **13.7 ms** (**-73.3%**) | 66.4 → **31.8 ms** (**-52.1%**) |
| `simplify` | 57.7 → **11.4 ms** (**-80.2%**) | 264.5 → **56.1 ms** (**-78.8%**) | 363.7 → **119.2 ms** (**-67.2%**) |
| `trait inline` | 373.0 → **127.5 ms** (**-65.8%**) | 1,189.3 → **487.5 ms** (**-59.0%**) | 1,340.6 → **801.4 ms** (**-40.2%**) |

### Step 6: Keep checked splice copies; cache constructed interfaces
- Status: **Done**.
- Benchmark: `bench/compile/run.py` (median of 5 runs; `--save`/`--against` to compare).
- Where the time goes (thread-time profile of `lib/std/*.bjo`, 5.4 s):
  - Threads stopped for GC: ~20%. Allocation is 75–110 KB per line.
  - `Map` lookups and string comparison: ~7% self time between them.
  - Reflection: ~12%, of which `checkClrConstraint` → `tryConstructInterface` was ~5%.
  - Trait inlining: ~16%, of which re-inference of spliced bodies was ~57%.
  - Server GC cuts GC pauses from 1,000 to 160–300 ms on `lib/std`, but makes a single file 12% slower and uses 3x the memory. Not used.
- Changes:
  - `TraitInline.fs`: `copyAt` keeps the checked copy of a template per (template, environment, colour, ground types). A splice at the same types renames the kept copy (`AlphaRename.freshenTypedWith`) instead of inferring it again. A copy with an open metavariable is not kept. Of 10,800 splices in `lib/std`, 7,700 hit.
  - `DotNetInterop.fs`: `tryConstructInterface` and each assembly's framework are memoised.
- Results (A/B, alternating runs):

| Metric | `bjo/format.bjo` | `lib/std/*.bjo` |
|---|---:|---:|
| Wall clock | 833 → **811 ms** (-2.6%) | 5,481 → **5,391 ms** (-1.6%) |
| `trait inline` | 129 → **109 ms** (-16%) | 844 → **628 ms** (-26%) |

- Verification: `./run_tests.py` passes (604/604, 852/852 error tests, 39/39 batch = alone).
- Remaining distance to OCaml-like speed: fixed cost ~270 ms (prelude environment built per compile: `parse + module graph` 142 ms, `type check` 67 ms for an empty module); ~150 µs per line, dominated by type checking and GC.

## Step 7: a compile server (`--serve`)

A cold compile pays about 250 ms before it compiles anything: runtime start,
JIT of the frontend, and reading and checking the prelude. `Serve.fs` keeps a
compiler process resident and forwards each compile to it over a Unix socket.
The client is `main` itself, before any other module is touched, so it starts
in about 20 ms.

End to end, median of 7, from a shell:

| compile                        | in-process | served |
|--------------------------------|-----------:|-------:|
| empty `--check`                |     290 ms |  47 ms |
| `bjo/format.bjo --check`       |     826 ms | 309 ms |
| hello world, built             |     462 ms | 142 ms |
| glasnost `bjo build`, main.bjo touched | 1,210 ms | 405 ms |

`bench/compile/run.py` reads the compiler's own `wall clock` line. With the
server it reports the request alone (empty: 22 ms, format: 291 ms) and leaves
out the client's start.


## Step 8: interned names and CHAMP maps

Every name in the compiler is a `Name`, an interned `int<name>`
(69873b0, dd2cdad, 56993ae). The environments and the trait registry are
CHAMP maps keyed by it (58948ce). Cache hits allocate nothing (8d9aae9), and
an import checked before in another environment is applied rather than
checked (b7c0d1b).

Measured against the commit before the work (b834f88), both built by
`build_compiler.sh` and measured in the same session.

In process, `bench/compile/run.py`, median of 5:

| input            | wall before | wall after |      | allocated before | after |      |
|------------------|------------:|-----------:|-----:|-----------------:|------:|-----:|
| empty            |      261 ms |     334 ms | +28% |            42 MB | 36 MB | -14% |
| `bjo/format.bjo` |      747 ms |     765 ms |  +2% |           198 MB | 164 MB | -17% |
| `bjo/*.bjo`      |     2.54 s  |     2.33 s |  -8% |         1,046 MB | 772 MB | -26% |
| `lib/std`        |     4.73 s  |     4.56 s |  -4% |         2,150 MB | 1,750 MB | -19% |

The empty compile is slower because of the JIT, not the compiler's work.
ReadyToRun precompiles a generic method only inside the assembly's version
bubble, and the generic code from FSharp.Core, `vendor/Map` and the framework
is now instantiated over `int` rather than shared over strings. An empty
check JIT-compiles 1,268 methods; before, it compiled 520. With a composite
ReadyToRun image (`-p:PublishReadyToRunComposite=true`) for both builds:

| input            | before | after |      |
|------------------|-------:|------:|-----:|
| empty            | 240 ms | 254 ms |  +6% |
| `bjo/format.bjo` | 682 ms | 631 ms |  -7% |
| `bjo/*.bjo`      | 2.34 s | 1.96 s | -16% |
| `lib/std`        | 4.46 s | 3.85 s | -14% |

End to end through the server, median of 7, from a shell:

| compile                  | before | after |
|--------------------------|-------:|------:|
| empty `--check`          |  43 ms | 42 ms |
| `bjo/format.bjo --check` | 190 ms | 155 ms |
| hello world, built       | 134 ms | 134 ms |

CPU profile of a warm server, four rounds of `format`, `bjo/*.bjo` and
`lib/std` (dotnet-trace, the compile thread):

|                                         |   before |    after |
|-----------------------------------------|---------:|---------:|
| the four rounds, wall                   |   16.1 s |   15.0 s |
| sampled time on the compile thread      |   15.3 s |   14.2 s |
| map and set operations, inclusive       | 2,536 ms | 1,463 ms |
| - lookups                               | 1,135 ms |   486 ms |
| - adds, removes and builds              |   944 ms |   579 ms |
| - folds, maps, filters and iteration    |   457 ms |   398 ms |
| string comparison                       |   744 ms |    36 ms |
| the thread suspended (`PollGC`)         | 3,674 ms | 3,327 ms |

Samples whose leaf is `PollGC` count as suspended, not as the frame that
polled. In the profile after, 690 ms of them stop in CHAMP's `Remove` under
`Unification.addBinding`.

The name table holds 41,037 names after 1, 2 and 20 served checks of
`lib/std`: it does not grow between compiles.
