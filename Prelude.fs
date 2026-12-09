(* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at http://mozilla.org/MPL/2.0/.
 *
 * As a special exception to the Mozilla Public License, version 2.0, if you
 * compile your application source code and portions of this software are
 * embedded into the generated object code or executable form as a normal
 * consequence of the compilation process (such as inline functions,
 * templates, generics, or macros), you may redistribute such embedded portions
 * in such object code or executable form without complying with the source code
 * availability requirements or notice obligations of Section 3 of the MPL 2.0.
 *)

module Bjolang.Prelude

open Bjolang.TypedAST.TypeConstants
open Bjolang.TypedAST

// Helper for function types
let makeFunType args ret = tfun args ret

let makeVecType a = TCon(Name.ofString "Vec", [a])
let makeVecBuilderType a = TCon(Name.ofString "VecBuilder", [a])
let makeListBuilderType a = TCon(Name.ofString "ListBuilder", [a])
let makeVecCursorType a = TCon(Name.ofString "VecCursor", [a])

/// A position in a string, and the reason there is no `string-ref`.
///
/// Opaque, and takes no type argument: it is an offset into the string's own
/// storage, which today counts UTF-16 code units and after a move to UTF-8
/// would count bytes. Nothing in the language can read that number — there is
/// no cursor-to-int conversion, and the only way to make one is from a string —
/// so the change is invisible to every Bjolang program. That is the whole
/// point of the type, and why it is nominal rather than an alias for `int`.
let stringCursorType = TCon(Name.ofString "StringCursor", [])

/// The accumulator behind the `Stringing` collector. A `System.Text.StringBuilder`,
/// named here because `std/prelude` has to write the type in an impl's
/// `(type %acc ...)` clause.
let stringBuilderType = TCon(Name.ofString "StringBuilder", [])
let makeListType a = TCon(Name.ofString "List", [a])
let makeSeqType a = TCon(Name.ofString "Seq", [a])

/// A live position in a walk of a `Seq`, and the `Iterable` cursor for one.
///
/// Opaque, and used linearly: it holds the enumerator, so stepping it consumes
/// the sequence. That is what distinguishes it from a `Cursor`, which is a
/// value and may be held and compared — and why `Seq` implements `Iterable`
/// and not `Cursor`.
let makeSeqEnumeratorType a = TCon(Name.ofString "SeqEnumerator", [a])
let makeOptionType a = TCon(Name.ofString "Option", [a])
let makeResultType e a = TCon(Name.ofString "Result", [e; a])
let makeArrayType a = TCon(Name.ofString "Array", [a])

/// A dynamic parameter, holding an `a`. Opaque: the only things that may look
/// inside are `parameter-ref` and `parameterize`.
let makeParamType a = TCon(Name.ofString "Param", [a])

/// A promise: the handle `(bjo ...)` hands back, and Bjolang's future.
///
/// Opaque, and backed by `Bjoml.Promise<T>` rather than by `ValueTask<T>`. In
/// the runtime `FiberCore<T> : Promise<T>`, so the fiber's own core *is* the
/// promise: a spawn costs one object rather than a fiber plus a handle. The
/// fiber is a compiler artifact and never appears in a Bjolang type.
let makePromiseType a = TCon(Name.ofString "Promise", [a])

/// A first-class, withdrawable description of a synchronisation that has not
/// happened yet.
///
/// The central discipline of the CML surface is that *building* an event is
/// pure and *syncing* it is the yield point. That split is what makes `choose`
/// possible at all — a composite event can be offered and then withdrawn — and
/// it is why `promise-join` is an ordinary function while `sync` is the one
/// suspending builtin.
let makeEventType a = TCon(Name.ofString "Event", [a])

/// A synchronous, unbuffered channel. A send and a receive rendezvous, so
/// backpressure falls out rather than being arranged: a sender waits in the
/// rendezvous until a receiver takes the item.
let makeChanType a = TCon(Name.ofString "Chan", [a])

/// A .NET `IAsyncEnumerable<T>`, which is the one thing in the interop surface
/// that is a stream rather than a value or a task.
///
/// Opaque, and there is nothing to do with one but hand it to
/// `async-seq->chan`: it is not `choose`-able, not withdrawable and not a CML
/// event, which is exactly what turning it into a channel fixes.
let makeAsyncSeqType a = TCon(Name.ofString "AsyncSeq", [a])

/// A cancellation token: a persistent event that fires at most once.
///
/// A newtype over `(Promise CancelReason)` and nothing else — the runtime
/// representation *is* a `Bjoml.Promise<CancelReason>`, so cancelling is
/// `TrySetResult`, asking is `IsCompleted`, waiting is `Join`, and linking a
/// child to a parent is `Forward`. No new runtime machinery, which is the
/// point of §6.1.
///
/// Nominal rather than an alias, though, because the two are not
/// interchangeable *to a program*: `promise-join` on a token would hand back a
/// `(Result Exception CancelReason)` and invite a `match` on a failure that
/// cannot happen, and `detach` on one would arm an unhandled-exception report
/// for a promise nothing ever fails. A distinct `TCon` costs nothing at runtime
/// and keeps both out of reach.
let cancelTokenType = TCon(Name.ofString "CancelToken", [])

/// Why a scope was cancelled — the payload every token carries.
///
/// Builtin rather than declared in `prelude.bjo` because `Concurrency.cs` has to
/// *construct* reasons (the nack in `spawn-evt`, the deadline watcher) and the
/// runtime is compiled below the generated code, so it cannot reference a type
/// the code generator emits.
///
/// Deliberately **not** `CancelToken %r`. `current-cancel` is one ambient
/// parameter for the whole program, so its payload type is fixed program-wide; a
/// parameter would either infect every signature that touches cancellation or
/// collapse to a single instantiation anyway.
let cancelReasonType = TCon(Name.ofString "CancelReason", [])

/// A cancellation scope: a token, plus the fibers started under it.
///
/// Opaque, and there is nothing to do with one but hand it to the four calls
/// `with-cancel`, `with-deadline` and `with-shield` expand into. It is a type
/// rather than a hidden runtime detail because those macros have to name it in
/// a `def`, and a macro is ordinary Bjolang.
let scopeType = TCon(Name.ofString "Scope", [])

/// One resource a scope owns, as handed back by `own!`.
///
/// Opaque, and deliberately more so than `Scope`: no `Eq`, no `Ord`, no
/// `->str`, no field access. The only thing to do with one is `release!` it.
/// A handle returned out of the block that owns it is dangling, and there is no
/// static check for that — what stops it being useful is that there is nothing
/// to read off it.
let ownedType = TCon(Name.ofString "Owned", [])

/// A saved dynamic environment. Produced by `parameter-push!` and consumed by
/// `dyn-restore!`, both of which only ever appear in a `parameterize` desugar.
let dynEnvType = TCon(Name.ofString "DynEnv", [])

/// The port types, as `std/prelude` publishes them (`InputPort` and
/// `OutputPort`). Named here because the three standard ports are builtin
/// bindings and have to be typed before `prelude.bjo` exists to say it.
let inputPortType = TCon(Name.ofString "Bjolang.Runtime.BjoInputPort", [])
let textOutputPortType = TCon(Name.ofString "Bjolang.Runtime.BjoOutputPort", [])

/// A piece of syntax: what a macro transformer takes and returns.
///
/// Backed by `Bjolang.Runtime.Syntax`, a C# union shaped like a generated one,
/// for the same reason `Option` and `Result` are built in rather than declared:
/// the compiler has to construct and read values of it — here, on both sides of
/// a reflection call into a loaded macro module — and there is no source file it
/// could hang a `def/type` on that would already exist when that happens.
let syntaxType = TCon(Name.ofString "Syntax", [])


/// Computes dyn-safety verdict from trait definition itself, matching `DTrait`
/// calculation so bootstrap trait infos agree with source definitions.
let private withDynSafety (traitName: Name) (info: TraitInfo) : TraitInfo =
    { info with
        DynSafe = dynSafety traitName info.ImplementorVar info.Kind info.ClrConstraint info.Signatures info.MemberWheres }

/// `Num`, before any source has declared it.
///
/// Seeded rather than declared, because the operators it constrains are
/// builtins and there is nowhere in source to hang a declaration that is in
/// scope for them. `std/eq.bjo` is the case that forces it — the bottom of the
/// library, importing nothing, and it adds and divides.
///
/// Methodless on purpose. This is only enough for `+` to mean something at a
/// type variable; `std/maths.bjo` declares the same trait *with* its members
/// and overwrites this one for every module above it. Both name the same .NET
/// interface, so which of the two a module sees changes nothing about what its
/// arithmetic compiles to.
///
/// It requires `Ordered`, as `INumber` extends `IComparisonOperators`: a
/// number can be compared with `<`. Both declarations say so.
let private bootstrapNum : TraitInfo =
    withDynSafety
        (Name.ofString "Num")
        { ImplementorVar = Name.ofString "a"
          AssociatedTypes = []
          Signatures = Map.empty
          Kind = InterfaceTrait
          HoleArity = 0
          Templates = Map.empty
          Defaults = Map.empty
          ClrConstraint =
            Some
                { InterfaceName = "System.Numerics.INumber"
                  Args = [ TVar(Name.ofString "'a") ]
                  Members = Map.empty }
          MemberWheres = Map.empty
          Superclasses = [ { TraitName = (Name.ofString "Ordered"); TargetType = TVar(Name.ofString "'a"); Pins = [] } ]
          DynSafe = Ok() }

/// `Ordered`, which is what `<` asks of its operands.
///
/// Separate from `Num` because the two are separate questions: `StringCursor`
/// compares and does not add. Separate from `Ord` — declared in `std/eq.bjo`
/// over `System.IComparable` — because that one is `compare`, an ordinary
/// method every ordered type has including `string`, while this is the C#
/// *operator*, which `string` does not have and which orders `NaN` as IEEE
/// says rather than as a total order must.
///
/// Every numeric type has it: `INumber` extends `IComparisonOperators`.
let private bootstrapOrdered : TraitInfo =
    withDynSafety
        (Name.ofString "Ordered")
        { bootstrapNum with
            ClrConstraint =
                Some
                    { InterfaceName = "System.Numerics.IComparisonOperators"
                      // The result is `bool` and not the implementor, which is why
                      // the arguments are written out rather than assumed.
                      Args = [ TVar(Name.ofString "'a"); TVar(Name.ofString "'a"); TypeConstants.boolType ]
                      Members = Map.empty }
            Superclasses = [] }

/// `Integral`, which is what the bitwise and shift builtins ask for.
///
/// `IBinaryInteger` and not `INumber`: the bitwise operators are an integer's,
/// and a `double` has none. It covers the shifts too, `IBinaryInteger`
/// extending `IShiftOperators`. It requires `Num`, as `IBinaryInteger`
/// extends `INumber`: an integer is a number.
let private bootstrapIntegral : TraitInfo =
    withDynSafety
        (Name.ofString "Integral")
        { bootstrapNum with
            ClrConstraint =
                Some
                    { InterfaceName = "System.Numerics.IBinaryInteger"
                      Args = [ TVar(Name.ofString "'a") ]
                      Members = Map.empty }
            Superclasses = [ { TraitName = (Name.ofString "Num"); TargetType = TVar(Name.ofString "'a"); Pins = [] } ] }

/// What the arithmetic and comparison builtins ask of their operand type.
///
/// `TVar(Name.ofString "a")` and not `"'a"`: it has to align positionally with the scheme's
/// own variable list, which is how `Lowering` and `collectTraitConstraints`
/// both read a constraint back out.
let private numeric = [ { TraitName = (Name.ofString "Num"); TargetType = TVar(Name.ofString "a"); Pins = [] } ]

/// A unit variable of a builtin's scheme.
let private unitVar (name: string) : Units.UnitTerm = Units.ofAtom (Units.UVar name)

/// The carrier `%a` at a unit: what the arithmetic builtins take and give.
let private quantityOf (unit: Units.UnitTerm) : HMType = TNum(TVar(Name.ofString "a"), unit)
let private quantity (name: string) : HMType = quantityOf (unitVar name)
let private ordered = [ { TraitName = (Name.ofString "Ordered"); TargetType = TVar(Name.ofString "a"); Pins = [] } ]
let private integral = [ { TraitName = (Name.ofString "Integral"); TargetType = TVar(Name.ofString "a"); Pins = [] } ]

/// The builtins that park the thread they are called on.
///
/// `#:blocking` is how an *import* says this, and a builtin has no import
/// clause to say it on — so the claim lives here instead. A list in the
/// compiler is the thing to be suspicious of, and this one is the exception
/// that earns it: these are the compiler's own primitives, they change only
/// when someone edits the file below, and there is no third party whose method
/// could quietly start waiting. A guess about *user* code would rot; this
/// cannot.
///
/// What is deliberately absent:
///
/// - **`blocking`.** It is the cure rather than the disease: the work goes to a
///   pool thread the runtime can grow to replace, and the fiber suspends on the
///   *result*. A bjoroutine calling it does not hold its thread.
/// - **`writer-write-char!`** and the other writes. A write to a buffered
///   writer is a memory copy; the syscall is in the flush, and that is the
///   operation with a suspending twin.
/// - **`sync`.** It suspends, which is the opposite of this.
let blockingBuiltins : Set<Name> =
    Set.map Name.ofString
    <| Set.ofList
        [
          // Parks the calling thread on a monitor until the event commits.
          // The runtime's own docstring says not to call it from a bjoroutine;
          // this is what makes saying so mechanical.
          "sync/blocking"
          // The close of a scope in code that cannot suspend.
          "scope-close!/blocking"

          // The port reads. Each waits for input when there is none buffered.
          "reader-read-line!"
          "reader-read-char!"
          "reader->list"
          "reader->vec" ]

/// The builtins that wait for another thread or fiber: a subset of
/// `blockingBuiltins`. The port reads are not in it, because they wait for
/// input, not for a thread of this program.
let waitingBuiltins : Set<Name> = Set.ofList [ Name.ofString "sync/blocking"; Name.ofString "scope-close!/blocking" ]

/// Builtins that run the function they are given somewhere else.
///
/// The blocking lint walks into a lambda and attributes what it finds to the
/// definition the lambda was written in — which is right for `(for-each (fun
/// ...) xs)` and wrong for exactly these, where the body runs on a pool thread
/// or a fiber of its own rather than on the caller's.
///
/// Getting this wrong in the permissive direction loses a warning. Getting it
/// wrong in the other direction reports `(sync (blocking (fun () ...)))` —
/// which is the *recommended* way to call blocking code from a bjoroutine — and
/// a lint that fires on the fix it is recommending is one nobody leaves on.
let elsewhereBuiltins : Set<Name> = Set.ofList [ Name.ofString "blocking"; Name.ofString "spawn-thunk" ]

let emptyRegistry : TraitRegistry =
    { PinnedAssocs = []
      // The types with no declaring module, which is exactly what `typeKey`
      // leaves unkeyed. One list, in `Naming`, so the registry that holds them
      // and the rule that exempts them cannot drift apart.
      LocalTypes = Naming.builtinTypeNames |> Set.map Name.ofString
      Traits =
        Map.ofList
            [ (Name.ofString "Num"), bootstrapNum
              (Name.ofString "Ordered"), bootstrapOrdered
              (Name.ofString "Integral"), bootstrapIntegral ]
      TraitMethods = Map.empty
      Implementations = ChampMap.empty
      ImplTargets = ChampMap.empty
      ImplsByHead = ChampMap.empty
      BlanketImpls = Map.empty
      TraitOrigins = Map.empty
      LinkedTraits = Set.empty
      PendingImpls = Map.empty
      InlineMethods = ChampMap.empty
      ConstrainedBodies = Map.empty
      InlineCopies = Set.empty
      NotInlined = Set.empty
      Aliases = Map.empty
      Newtypes = Map.empty
      ImportAliases = Map.empty
      CaseSpellings = Map.empty
      TypeSpellings = Map.empty
      TraitSpellings = Map.empty
      Records = Map.empty
      RecordFields = Map.empty
      MutableRecordFields = Map.empty
      Unions = Map.empty
      Grammars = Map.empty
      ClrClasses = Map.empty
      ClrExterns = Map.empty
      ExternOrigins = Map.empty

      OpaqueTypes = Map.empty
      CarriedExceptions = Map.empty
      OpaqueCases = Map.empty
      BlockingNames = blockingBuiltins
      WaitingNames = waitingBuiltins
      RunTimeTypeParams = Map.empty
      NonBlockingNames = Set.empty
      RaisingNames = Map.empty
      ElsewhereParams = Map.empty
      DoubleDefs = Map.empty
      GeneratedCopies = Set.empty
      InferredCopies = Set.empty
      ColourDeclared = Set.empty
      ReturnOnlyGenerics = NameTest.Empty
      LambdaOnlyGenerics = NameTest.Empty
      KeywordOnlyGenerics = NameTest.Empty
      UnitTable = UnitTable.empty }

/// Builtins that stay for one release under their old names. A use of one
/// warns and says what to write in its place.
let deprecatedBuiltins: Map<string, string> =
    Map.ofList
        [ "seq-map", "use `map`, which takes any iterable"
          "seq-filter", "use `filter`, which takes any iterable"
          "seq-take", "use `take`, which takes any iterable. Its arguments are in the other order: `(take n xs)`"
          "seq-drop", "use `drop`, which takes any iterable. Its arguments are in the other order: `(drop n xs)`"
          "seq->list", "use `->list`, which takes any iterable"
          "seq->vec", "use `->vec`, which takes any iterable"
          "seq-length", "use `count`, which takes any iterable"
          "seq-head", "use `first`, which takes any iterable and answers an Option rather than failing on an empty one" ]

let prelude : Env =
    { Bindings = NameMap.ofList [
        /// The unit value, for the one body that has to produce one without
        /// doing anything: `Discard`'s blanket implementation.
        ///
        /// Every other way of getting a `Unit` is by calling something that
        /// also has an effect, which is fine everywhere except in the function
        /// whose entire meaning is "no effect, no value". `(Tuple)` is not it —
        /// that is the empty *tuple*, a different type with a different C#
        /// spelling. See §8.2.
        Name.ofString "unit", {Scheme = Scheme([], [], unitType); IsMutable = false }

        // Math Operators.
        //
        // Emitted as the C# operator, which is why they carry `Num`: a C#
        // operator does not exist at an unconstrained type parameter, so
        // without the constraint `(defun (twice x) (+ x x))` type-checked here
        // and then failed in Roslyn with a `T_a` in the message — a program
        // this compiler accepted and could not compile.
        //
        // The constraint is `System.Numerics.INumber`, so it is a C# `where`
        // clause and costs nothing: no dictionary is passed, and the runtime
        // specializes the function at each type it is used at.
        //
        // Units (Docs/Units.org): `Num` is asked of the carrier, `%a`, and the
        // unit rides beside it. `+ - %` keep one unit; `*` and `/` multiply and
        // divide them. With no unit anywhere, `%u` and `%v` are 1 and each of
        // these is `(-> %a %a %a)`.
        Name.ofString "+", {Scheme = Scheme([Name.ofString "a"; Name.ofString "u"], numeric, makeFunType [quantity "u"; quantity "u"] (quantity "u")); IsMutable = false }
        Name.ofString "-", {Scheme = Scheme([Name.ofString "a"; Name.ofString "u"], numeric, makeFunType [quantity "u"; quantity "u"] (quantity "u")); IsMutable = false }
        Name.ofString "*", {Scheme = Scheme([Name.ofString "a"; Name.ofString "u"; Name.ofString "v"], numeric, makeFunType [quantity "u"; quantity "v"] (quantityOf (Units.mul (unitVar "u") (unitVar "v")))); IsMutable = false }
        Name.ofString "/", {Scheme = Scheme([Name.ofString "a"; Name.ofString "u"; Name.ofString "v"], numeric, makeFunType [quantity "u"; quantity "v"] (quantityOf (Units.div (unitVar "u") (unitVar "v")))); IsMutable = false }
        Name.ofString "%", {Scheme = Scheme([Name.ofString "a"; Name.ofString "u"], numeric, makeFunType [quantity "u"; quantity "u"] (quantity "u")); IsMutable = false }

        // Unary arithmetic, which `(- x)` and `(/ x)` desugar to.
        //
        // These exist because the obvious expansions do not typecheck: `(- x)`
        // as `(- 0 x)` unifies the literal's `int` with `x`, so negating a
        // double is a type error. A primitive keeps the operand's own type,
        // and codegen emits C#'s unary minus rather than a subtraction.
        Name.ofString "negate", {Scheme = Scheme([Name.ofString "a"; Name.ofString "u"], numeric, makeFunType [quantity "u"] (quantity "u")); IsMutable = false }
        Name.ofString "recip",  {Scheme = Scheme([Name.ofString "a"; Name.ofString "u"], numeric, makeFunType [quantity "u"] (quantityOf (Units.inv (unitVar "u")))); IsMutable = false }

        // Bitwise operators, typed and emitted exactly as the arithmetic ones
        // are: C# resolves each from the operand type, so they work on every
        // `Integral` type, the unsigned ones included.
        Name.ofString "bitwise-and", {Scheme = Scheme([Name.ofString "a"], integral, makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "bitwise-ior", {Scheme = Scheme([Name.ofString "a"], integral, makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "bitwise-xor", {Scheme = Scheme([Name.ofString "a"], integral, makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "bitwise-not", {Scheme = Scheme([Name.ofString "a"], integral, makeFunType [TVar(Name.ofString "a")] (TVar(Name.ofString "a"))); IsMutable = false }

        // Shifts. The count is an `int` whatever is being shifted, and C# masks
        // it to the operand's width, so `(shift-left 1 32)` is 1 and not 0.
        //
        // `shift-right` is C#'s `>>`: arithmetic on a signed type, logical on an
        // unsigned one. `shift-right-logical` is `>>>`, which shifts zeroes in
        // whatever the operand's sign.
        Name.ofString "shift-left", {Scheme = Scheme([Name.ofString "a"], integral, makeFunType [TVar(Name.ofString "a"); intType] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "shift-right", {Scheme = Scheme([Name.ofString "a"], integral, makeFunType [TVar(Name.ofString "a"); intType] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "shift-right-logical", {Scheme = Scheme([Name.ofString "a"], integral, makeFunType [TVar(Name.ofString "a"); intType] (TVar(Name.ofString "a"))); IsMutable = false }

        // Comparison Operators. `=` is not here: it is a method of the `Eq`
        // trait declared in `std/prelude`, so that one equality serves the
        // primitives, the containers and a user's own types alike.
        // `Ordered` rather than `Num`: `StringCursor` compares and does not
        // add, and a constraint that demanded arithmetic of it would be asking
        // for something the operator never needed.
        //
        // Not `Ord` either, though that would type-check. `Ord` is
        // `IComparable`, whose `compare` reaches every ordered type including
        // `string`; these are the C# *operators*, which `string` does not have
        // and which order `NaN` as IEEE says rather than as a total order must.
        // `(< nan x)` is false and stays false.
        Name.ofString "<", {Scheme = Scheme([Name.ofString "a"], ordered, makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }
        Name.ofString ">", {Scheme = Scheme([Name.ofString "a"], ordered, makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }
        Name.ofString "<=", {Scheme = Scheme([Name.ofString "a"], ordered, makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }
        Name.ofString ">=", {Scheme = Scheme([Name.ofString "a"], ordered, makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }

        // --- The primitives `Eq` is built out of -----------------------------
        //
        // Prelude-private: `preludePrivateBindings` below refuses them to any
        // module but `std/prelude`. They have to be, because materialization
        // (§3.1) makes a record's `Equals` call its `Eq` impl — so an impl
        // written in terms of .NET equality would call itself forever.

        // C# `==`, which is what `=` used to be. Correct and free on the
        // primitive types the impls below use it for; meaningless at a type
        // variable, where it does not even compile.
        Name.ofString "clr-eq", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }
        // `EqualityComparer<T>.Default.Equals`, which does compile at a type
        // variable — and which differs from `==` on `NaN`, deliberately. See
        // the `double` impl in `std/prelude`.
        Name.ofString "clr-equals", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }
        Name.ofString "clr-hash", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] intType); IsMutable = false }

        // What a collection compares with, so that it agrees with `=` and
        // `compare`: the type's own .NET members where they answer the same,
        // the evidence itself where they do not. `Lowering` passes the
        // dictionary, as to any constrained callee.
        Name.ofString "eq-comparer",
        { Scheme =
            Scheme(
                [ (Name.ofString "a") ],
                [ { TraitName = (Name.ofString "Eq"); TargetType = TVar(Name.ofString "a"); Pins = [] } ],
                makeFunType [] (TCon(Name.ofString "System.Collections.Generic.IEqualityComparer", [ TVar(Name.ofString "a") ]))
            )
          IsMutable = false }
        Name.ofString "ord-comparer",
        { Scheme =
            Scheme(
                [ (Name.ofString "a") ],
                [ { TraitName = (Name.ofString "Ord"); TargetType = TVar(Name.ofString "a"); Pins = [] } ],
                makeFunType [] (TCon(Name.ofString "System.Collections.Generic.IComparer", [ TVar(Name.ofString "a") ]))
            )
          IsMutable = false }

        // The field-by-field comparison and hash, by name. Public, unlike the
        // three above: this is what an `Eq` impl writes when it wants "what C#
        // would have synthesized, plus one tweak". It never consults the
        // receiver type's own `Equals`, so it is safe inside the very impl
        // that materializes into it — while each *field* still compares
        // through its own type's equality, so nested impls are reached.
        Name.ofString "structural-equals", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }
        Name.ofString "structural-hash", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] intType); IsMutable = false }

        /// What an `eq-hash` over several fields folds with. Public, unlike the
        /// three above: every derived and hand-written impl needs it.
        Name.ofString "hash-combine", {Scheme = Scheme([], [], makeFunType [intType; intType] intType); IsMutable = false }

        /// The `eq-hash` of a type that has none: it throws, naming the type.
        ///
        /// A record with a `#:mutable` field has no lawful hash — see
        /// `unhashable` in the runtime — so `derive` writes this instead of a
        /// fold. Public because a derived implementation lands in the module
        /// that wrote the `type/derive`, and honest as a thing to write by
        /// hand: it is how a type says it is not a key.
        Name.ofString "unhashable", {Scheme = Scheme([], [], makeFunType [stringType] intType); IsMutable = false }

        // Object identity — for mutable cells, and for nothing else. On a value
        // type it is silently structural, there being no identity to ask about.
        //
        // `equal?` is gone: it *is* `=` now, and leaving the binding would let
        // a value use find the unconstrained primitive while an application
        // found the trait.
        Name.ofString "eq?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a"); TVar(Name.ofString "a")] boolType); IsMutable = false }


        // I/O
        Name.ofString "display", {Scheme = Scheme([], [], makeFunType [stringType] unitType); IsMutable = false }
        Name.ofString "displayln", {Scheme = Scheme([], [], makeFunType [stringType] unitType); IsMutable = false }

        Name.ofString "newline", {Scheme = Scheme([], [], makeFunType [] unitType); IsMutable = false }

        // --- The dynamic environment ---
        //
        // A parameter is a value, not a nullary function, and is read with
        // `parameter-ref`. R7RS makes a parameter object callable and reads it
        // by applying it, which is a convenience of dynamic typing: here one
        // uniform reader keeps `(Param %a)` an ordinary type that can be passed,
        // stored and returned.
        //
        // `(Param OutputPort)` is closed, so the three standard ports are
        // module-level values without tripping the open-type restriction — a
        // user's own `(def verbose? (make-parameter #f))` is closed too, and one
        // that is not gets the existing "give it a signature" error.
        Name.ofString "make-parameter", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] (makeParamType (TVar(Name.ofString "a")))); IsMutable = false }

        // The same parameter, declining the cheap read. A parameter is filed in
        // the environment under an id that decides how deep it sits, and only
        // the first 31 get a place of their own; this one gives that place up
        // for a parameter that is not read in a loop, so that the ones that are
        // keep theirs. Nothing else about it differs, which is why it shares
        // `Param` and every operation on one.
        Name.ofString "make-cold-parameter", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] (makeParamType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "parameter-ref", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeParamType (TVar(Name.ofString "a"))] (TVar(Name.ofString "a"))); IsMutable = false }

        // --- Concurrency -----------------------------------------------------
        //
        // `bjo` is not here: it is a special form, because it must *not*
        // evaluate its operand in the child. See `EBjo`.

        /// The yield point. Its arrow is suspending, which is the whole of what
        /// makes `(sync ev)` a yield point: nothing else about it is special,
        /// and the emitter wraps the call in an `await` because of the type
        /// rather than because of the name.
        Name.ofString "sync", {Scheme = Scheme([Name.ofString "a"], [], TFun([makeEventType (TVar(Name.ofString "a"))], TVar(Name.ofString "a"), EAsync)); IsMutable = false }
        // The same wait from an ordinary function, parking the calling thread
        // instead of suspending a fiber. An ESync arrow deliberately: this is
        // what a `defun` reaches for, and a bjoroutine wants `sync` above.
        Name.ofString "sync/blocking", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeEventType (TVar(Name.ofString "a"))] (TVar(Name.ofString "a"))); IsMutable = false }

        /// Pure — it builds an event and does not suspend. Failure is a value:
        /// "the fiber died" is a fact a supervisor needs, and an exception
        /// thrown inside an event continuation lands in a channel's matching
        /// loop rather than on the joining fiber's stack.
        Name.ofString "promise-join", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makePromiseType (TVar(Name.ofString "a"))] (makeEventType (makeResultType (TCon(Name.ofString "System.Exception", [])) (TVar(Name.ofString "a"))))); IsMutable = false }

        /// `bjo` for the higher-order case, since a special form is not a
        /// value. A `(-> %a)` cannot suspend, so this spawns work that runs to
        /// completion — concurrent, but never suspending.
        Name.ofString "spawn-thunk", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeFunType [] (TVar(Name.ofString "a"))] (makePromiseType (TVar(Name.ofString "a")))); IsMutable = false }

        Name.ofString "promise-done?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makePromiseType (TVar(Name.ofString "a"))] boolType); IsMutable = false }

        // The CML surface. Every one of these is an ordinary arrow, and that is
        // the discipline rather than an oversight: building an event never
        // suspends, so it may be done anywhere — only `sync` is a yield point.
        Name.ofString "make-chan", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeChanType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "chan-send", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeChanType (TVar(Name.ofString "a")); TVar(Name.ofString "a")] (makeEventType unitType)); IsMutable = false }
        Name.ofString "chan-recv", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeChanType (TVar(Name.ofString "a"))] (makeEventType (TVar(Name.ofString "a")))); IsMutable = false }

        // The send and the receive performed, as Guile's put-message and
        // get-message beside its put-operation and get-operation: what
        // `(sync (chan-send ch v))` and `(sync (chan-recv ch))` do, without an
        // event value in between. Yield points, so their arrows suspend.
        Name.ofString "chan-put", {Scheme = Scheme([Name.ofString "a"], [], TFun([makeChanType (TVar(Name.ofString "a")); TVar(Name.ofString "a")], unitType, EAsync)); IsMutable = false }
        Name.ofString "chan-get", {Scheme = Scheme([Name.ofString "a"], [], TFun([makeChanType (TVar(Name.ofString "a"))], TVar(Name.ofString "a"), EAsync)); IsMutable = false }

        // Variadic, so its flat type takes the rest array and a `FunMeta` below
        // says how to fill it.
        Name.ofString "choose", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (makeEventType (TVar(Name.ofString "a")))] (makeEventType (TVar(Name.ofString "a")))); IsMutable = false }

        Name.ofString "wrap", {Scheme = Scheme([Name.ofString "a"; Name.ofString "b"], [], makeFunType [makeEventType (TVar(Name.ofString "a")); makeFunType [TVar(Name.ofString "a")] (TVar(Name.ofString "b"))] (makeEventType (TVar(Name.ofString "b")))); IsMutable = false }
        Name.ofString "guard", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeFunType [] (makeEventType (TVar(Name.ofString "a")))] (makeEventType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "with-nack", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeFunType [makeEventType unitType] (makeEventType (TVar(Name.ofString "a")))] (makeEventType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "always", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] (makeEventType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "never", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeEventType (TVar(Name.ofString "a")))); IsMutable = false }


        // "I know this can fail, and I still do not want the result." Dropping
        // a promise instead loses the exception inside it silently. `(ignore p)`
        // is this, via `Discard`'s implementation for `Promise`.
        Name.ofString "detach", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makePromiseType (TVar(Name.ofString "a"))] unitType); IsMutable = false }

        /// The last resort for synchronous .NET, and the only honest way to
        /// call it: the work is moved to a thread the pool can grow to replace,
        /// and the fiber suspends on the *result* rather than on the work.
        /// Failure is a value; cancellation is impossible. See §7.5.
        Name.ofString "blocking", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeFunType [] (TVar(Name.ofString "a"))] (makeEventType (makeResultType (TCon(Name.ofString "System.Exception", [])) (TVar(Name.ofString "a"))))); IsMutable = false }

        /// Long CPU work, on a thread of its own rather than on the pool.
        ///
        /// The same signature as `blocking`, and the same shape at a call site,
        /// because they are the two halves of one question: `blocking` moves
        /// work that *parks* a thread, this moves work that *uses a core*. The
        /// pool cannot tell them apart, and only the first is helped by moving
        /// it to another pool thread.
        ///
        /// A function taking a thunk, not one of the `spawn` special forms
        /// despite the name: `(sync (spawn/thread #(crunch data)))`. Those forms
        /// decide who owns a fiber; this decides where work runs, which is a
        /// different axis and composes with all four.
        Name.ofString "spawn/thread", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeFunType [] (TVar(Name.ofString "a"))] (makeEventType (makeResultType (TCon(Name.ofString "System.Exception", [])) (TVar(Name.ofString "a"))))); IsMutable = false }

        /// A .NET async stream, as a channel and a promise that it is over.
        ///
        /// Two values because `Bjoml.Channel` has no close, and because a close
        /// could not carry the *failure* of a stream anyway. The rendezvous
        /// makes the pair exact rather than racy: the pump cannot finish until
        /// its last send was taken, so when the promise fires the channel is
        /// genuinely empty. See §7.6.
        Name.ofString "async-seq->chan", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeAsyncSeqType (TVar(Name.ofString "a"))] (TTuple [makeChanType (TVar(Name.ofString "a")); makePromiseType unitType])); IsMutable = false }

        // The other half of `(spawn-evt (f x))`, which the parser desugars to a
        // call of this over a nullary lambda holding the spawn. Not surface
        // API: called by hand it spawns under a token nothing will ever fire
        // unless the event it is part of actually loses.
        //
        // The starter takes nothing because the token does not travel as an
        // argument — it is pushed onto the dynamic environment around the call,
        // so the `bjo` inside captures it the way it captures everything else.
        Name.ofString "spawn-evt/start", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeFunType [] (makePromiseType (TVar(Name.ofString "a")))] (makeEventType (makeResultType (TCon(Name.ofString "System.Exception", [])) (TVar(Name.ofString "a"))))); IsMutable = false }

        // --- Cancellation (§6.1) ---------------------------------------------
        //
        // All ordinary arrows, including `cancelled`: it *builds* the event of
        // having been cancelled, and only the `sync` that offers it waits. That
        // is what lets a token be raced against real work in a `choose` rather
        // than polled, and it is why cancellation needs no machinery of its own
        // — a token is a promise, and a promise is already an event.

        /// The capability and the fact, handed back separately: whoever holds
        /// the thunk can cancel, whoever holds the token can only *observe*
        /// cancellation. A single value carrying both would make "here is my
        /// token, watch it" also mean "here is my token, fire it".
        ///
        /// The thunk takes the reason to raise. Cancelling twice is still a
        /// no-op, so the *first* reason is the one the token carries.
        Name.ofString "make-cancel", {Scheme = Scheme([], [], makeFunType [] (TTuple [makeFunType [cancelReasonType] unitType; cancelTokenType])); IsMutable = false }

        /// Cancellation states are permanent. We do this so that if a task is
        /// cancelled, any new listener that attaches to it immediately knows it
        /// was cancelled, rather than waiting forever for an event that has
        /// already ended. The cost is §9's limitation 10 — a cancelled scope
        /// is finished, and resuming needs a fresh token rather than a reset.
        Name.ofString "cancelled", {Scheme = Scheme([], [], makeFunType [cancelTokenType] (makeEventType cancelReasonType)); IsMutable = false }

        /// The poll, for the compute loop that has no `sync` to hang a `choose`
        /// on. Answering without suspending is the whole point, so this is the
        /// one place a token is read rather than raced.
        ///
        /// `?`, so `bool`: a loop's exit test wants one bit and paying for an
        /// `Option` to get it would be a tax on the hot path this exists for.
        Name.ofString "cancelled?", {Scheme = Scheme([], [], makeFunType [cancelTokenType] boolType); IsMutable = false }

        /// `ev`, or `None` if `token` fires first.
        ///
        /// The token is written down, and that is the change: `sync` watches
        /// the *ambient* token by itself now, and two mechanisms watching the
        /// same token — one raising, one returning `None` — would disagree
        /// about what a cancellation looks like.
        ///
        /// So this keeps the half nothing else does. Any other token — a
        /// per-request deadline, a sub-scope's, one received from elsewhere —
        /// is an ordinary event and still composes under `choose`.
        ///
        /// Handing it the *ambient* token is a race rather than a redundancy:
        /// the block then has two waiters on one promise, they are woken as two
        /// pool work items, and whichever commits first decides between `None`
        /// and a raise. See the runtime docstring.
        ///
        /// `None` rather than a raise, because a fired token is persistent: a
        /// loop that races one directly wins on it every iteration and spins.
        /// `None` makes leaving the natural spelling.
        Name.ofString "until-cancelled", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [cancelTokenType; makeEventType (TVar(Name.ofString "a"))] (makeEventType (makeOptionType (TVar(Name.ofString "a"))))); IsMutable = false }

        /// The same poll, answering *why*. `None` is "not cancelled", which is
        /// the one case `cancelled?` collapses — so a loop tests with
        /// `cancelled?` and, having left, asks this what cleanup it owes.
        Name.ofString "cancel-reason", {Scheme = Scheme([], [], makeFunType [cancelTokenType] (makeOptionType cancelReasonType)); IsMutable = false }

        // The reasons themselves. A closed set: a library cannot add a case,
        // and `(Requested "...")` is the escape hatch for everything the four
        // do not name.
        Name.ofString "Requested", {Scheme = Scheme([], [], makeFunType [stringType] cancelReasonType); IsMutable = false }
        Name.ofString "Deadline", {Scheme = Scheme([], [], cancelReasonType); IsMutable = false }
        Name.ofString "Scope-Ended", {Scheme = Scheme([], [], cancelReasonType); IsMutable = false }
        Name.ofString "Failed", {Scheme = Scheme([], [], makeFunType [TCon(Name.ofString "System.Exception", [])] cancelReasonType); IsMutable = false }

        /// `Promise.Forward`: cancelling the parent cancels the child, and not
        /// the other way round. Safe as a bare callback in a way user code
        /// never is — it stores a pointer and returns, so the borrowed thread
        /// it runs on stays borrowed.
        Name.ofString "link-cancel", {Scheme = Scheme([], [], makeFunType [cancelTokenType; cancelTokenType] unitType); IsMutable = false }

        /// The ambient token. `bjo` inherits the dynamic environment, so a
        /// `parameterize` around a spawn hands the token to every descendant —
        /// Go's `context.Context` without threading a parameter through every
        /// signature. Snapshot-at-spawn is the right semantics here precisely
        /// because a token is an immutable handle: the child sees the same
        /// promise, not a copy of a value that has since moved on.
        Name.ofString "current-cancel", {Scheme = Scheme([], [], makeParamType cancelTokenType); IsMutable = false }

        Name.ofString "current-output-port", {Scheme = Scheme([], [], makeParamType textOutputPortType); IsMutable = false }
        Name.ofString "current-input-port", {Scheme = Scheme([], [], makeParamType inputPortType); IsMutable = false }
        Name.ofString "current-error-port", {Scheme = Scheme([], [], makeParamType textOutputPortType); IsMutable = false }

        /// True while a REPL is running the code, and false in a built program.
        /// Used in the repl.
        Name.ofString "currently-in-repl", {Scheme = Scheme([], [], makeParamType boolType); IsMutable = false }

        // --- Scopes ----------------------------------------------------------
        //
        // The five calls `with-cancel`, `with-deadline` and `with-shield` expand
        // into. Not surface API: written by hand they pair an install with a
        // close that no `finally` is guarding, which is the one thing a scope
        // must never be missing.
        //
        // `deadline-watch!` used to be here, and is gone. It spawned a fiber to
        // race a timer against the scope's own token, and a scope now waits for
        // its children before it fires that token — so the scope would wait for
        // the watcher and the watcher would wait for the scope. A deadline is a
        // timer the scope owns instead.

        /// A scope linked to the ambient one, with a deadline in milliseconds,
        /// or no deadline when that is zero.
        ///
        /// Linked one way only: cancelling the parent cancels this, and this
        /// cancelling itself says nothing about the parent.
        Name.ofString "scope-open!", {Scheme = Scheme([], [], makeFunType [longType] scopeType); IsMutable = false }

        /// The same scope with a deadline that is always there: what
        /// `with-deadline` opens. Zero or less has passed already, so the
        /// token fires at once.
        Name.ofString "deadline-open!", {Scheme = Scheme([], [], makeFunType [longType] scopeType); IsMutable = false }

        /// The same scope with no link to the parent, which is the whole of
        /// what `with-shield` is: inside it the ambient token has not fired, so
        /// a `sync` in the cleanup after a cancellation still works.
        ///
        /// The deadline is not optional. A shield nothing can reach into and
        /// which never times out is a program that cannot be killed.
        Name.ofString "shield-open!", {Scheme = Scheme([], [], makeFunType [longType] scopeType); IsMutable = false }

        /// Install the scope, and hand back the environment it displaced.
        /// Binds the scope and `current-cancel` together, so a `spawn` and a
        /// `sync` inside it always mean the same cancellation.
        Name.ofString "scope-push!", {Scheme = Scheme([], [], makeFunType [scopeType] dynEnvType); IsMutable = false }

        /// The thunk that fires the scope's token. Separate from the scope for
        /// the reason `make-cancel` hands back two values: the thunk is the
        /// capability to cancel, the token is only the ability to notice.
        Name.ofString "scope-canceller", {Scheme = Scheme([], [], makeFunType [scopeType] (makeFunType [cancelReasonType] unitType)); IsMutable = false }

        /// The scope's token, for a child that would rather watch it explicitly
        /// — under `until-cancelled`, say — than let `sync` do it.
        Name.ofString "scope-token", {Scheme = Scheme([], [], makeFunType [scopeType] cancelTokenType); IsMutable = false }

        /// End the scope: cancel the children if something went wrong, wait for
        /// every one of them to finish, and only then report. Suspending,
        /// because waiting is the whole of it — which is also why `with-cancel`
        /// is now a form only a bjoroutine may write.
        ///
        /// The argument is the failure the body was leaving with, or `None`.
        /// The scope needs it to decide whether to cancel before waiting, and
        /// to report it together with any the children raised.
        Name.ofString "scope-close!", {Scheme = Scheme([], [], TFun([scopeType; makeOptionType (TCon(Name.ofString "System.Exception", []))], unitType, EAsync)); IsMutable = false }

        /// The same close for code that cannot suspend: it parks the thread
        /// until the children have finished, as a `defun` `main` does at its
        /// end. What `scope-form`'s `#:sync` body calls, so that `with-scope`
        /// can be written in a `defun`.
        Name.ofString "scope-close!/blocking", {Scheme = Scheme([], [], makeFunType [scopeType; makeOptionType (TCon(Name.ofString "System.Exception", []))] unitType); IsMutable = false }

        // --- Owned resources --------------------------------------------------
        //
        // The other half of what a scope owns. A scope waits for its fibers and
        // releases its resources, in that order, and both are over when it
        // returns.

        /// The ambient scope as a value, for `in-scope` and for a callback that
        /// has to capture one. Raises when there is none, which after the scope
        /// around `main` means module load time and a callback from .NET.
        Name.ofString "current-scope", {Scheme = Scheme([], [], makeFunType [] scopeType); IsMutable = false }

        /// `(own! thunk)` — register a release on the ambient scope, newest
        /// first, and hand back the handle that runs it early.
        ///
        /// The owner is always the ambient scope. Overriding it is `in-scope`
        /// and never a keyword argument: Bjolang has no rest-keywords, so a
        /// `#:scope` could not be forwarded through a wrapper.
        ///
        /// A plain thunk, so no deadline and no outcome. It cannot suspend,
        /// which means it cannot be abandoned, which means a release that
        /// blocks blocks the close.
        ///
        /// Raises with no ambient scope, and raises on a scope that has begun
        /// closing. The second is the asymmetry with `spawn`, which is silent
        /// in the same position: an unstarted fiber leaks nothing, an
        /// unregistered handle is a leak with nobody to release it.
        Name.ofString "own!", {Scheme = Scheme([], [], makeFunType [makeFunType [] unitType] ownedType); IsMutable = false }

        /// `(release! owned)` — run the release now and unlink. A second call
        /// is a no-op, and so is one that lost the race with the scope's
        /// closing pass, so the thunk runs exactly once either way.
        Name.ofString "release!", {Scheme = Scheme([], [], makeFunType [ownedType] unitType); IsMutable = false }

        /// The exit of a `with-open`, and what `close-input-port` and
        /// `close-output-port` are written in terms of. Not surface API: the
        /// parser emits it, and the prelude's two closers name it.
        ///
        /// Generic in the thing closed, because `with-open` binds anything an
        /// `import/class` can produce. A port its scope owns is released
        /// through the owner handle; anything else is disposed; a standard port
        /// is flushed and left alone.
        Name.ofString "close-owned-or-dispose", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] unitType); IsMutable = false }

        /// `(scope-cancel! s reason)` — what the cancel thunk does, on a scope
        /// held as a value.
        Name.ofString "scope-cancel!", {Scheme = Scheme([], [], makeFunType [scopeType; cancelReasonType] unitType); IsMutable = false }

        /// How many handles a scope is still holding. For `std/simpletest`,
        /// which fails a test that left one behind. Not exported by the
        /// prelude: counts, list length, token state and drain order are not
        /// part of the scope surface.
        Name.ofString "scope-owned-count", {Scheme = Scheme([], [], makeFunType [scopeType] intType); IsMutable = false }
        Name.ofString "fiber-trace", {Scheme = Scheme([], [], makeFunType [] stringType); IsMutable = false }

        /// `(raise e)` — the counterpart of `try`, which turns the failures it
        /// names into values. This is how one gets back out, and it keeps the
        /// stack trace the exception already has rather than starting a new one.
        ///
        /// Generic in its return type because it never returns: typing it
        /// `void` would keep it out of the one position that needs it, a `match`
        /// arm whose siblings produce a value.
        Name.ofString "raise", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TCon(Name.ofString "System.Exception", [])] (TVar(Name.ofString "a"))); IsMutable = false }
        // The `:panic` failure part of a `def`: the parser writes these calls
        // (see `Ast.defPanicName`). A bare `%name` reads as a quoted symbol,
        // so a program reaches them only by the call form `(%def-panic ...)`,
        // which is how a published body spells them.
        Name.ofString "%def-panic", {Scheme = Scheme([Name.ofString "v"; Name.ofString "a"], [], makeFunType [stringType; TVar(Name.ofString "v")] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "%def-panic-with", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [stringType] (TVar(Name.ofString "a"))); IsMutable = false }
        // `(include-bytes ...)`, as `Pipeline` rewrites it: the data in
        // base64 (see `Ast.includeBytesNames`). `Codegen` emits the data.
        Name.ofString "%include-bytes-byte", {Scheme = Scheme([], [], makeFunType [stringType] (TCon(Name.ofString "System.ReadOnlySpan", [byteType]))); IsMutable = false }
        Name.ofString "%include-bytes-int", {Scheme = Scheme([], [], makeFunType [stringType] (TCon(Name.ofString "System.ReadOnlySpan", [intType]))); IsMutable = false }
        Name.ofString "%include-bytes-long", {Scheme = Scheme([], [], makeFunType [stringType] (TCon(Name.ofString "System.ReadOnlySpan", [longType]))); IsMutable = false }

        // The two halves of `parameterize`, which the parser desugars to. Not
        // surface API: called by hand they pair a push with a restore that no
        // `finally` is guarding.
        Name.ofString "parameter-push!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeParamType (TVar(Name.ofString "a")); TVar(Name.ofString "a")] dynEnvType); IsMutable = false }
        Name.ofString "dyn-restore!", {Scheme = Scheme([], [], makeFunType [dynEnvType] unitType); IsMutable = false }

        // `Path.GetDirectoryName` answers null for a root and for a bare
        // filename. Bjolang has no null to test against, so that sentinel
        // becomes `None` at the boundary — which is why this one is not in
        // `std/prelude` with the other path operations.
        Name.ofString "path-directory", {Scheme = Scheme([], [], makeFunType [stringType] (makeOptionType stringType)); IsMutable = false }

        // Raw port primitives. `std/prelude` is the documented surface — with
        // the reader-parameterised drains in `std/ports` — and these are the
        // pieces of it that cannot be written in Bjolang: a read that fails at
        // end of input, and the two drains, which want the collection builders
        // directly.
        Name.ofString "reader-read-line!", {Scheme = Scheme([], [], makeFunType [inputPortType] stringType); IsMutable = false }
        // Char IO is a builtin pair rather than a `.Read` and a `.Write` at the
        // call site because a Bjolang `char` is a Unicode scalar and .NET's is a
        // UTF-16 code unit: both directions have to handle a surrogate pair, and
        // neither is something a caller should be reassembling by hand.
        Name.ofString "reader-read-char!", {Scheme = Scheme([], [], makeFunType [inputPortType] charType); IsMutable = false }
        Name.ofString "writer-write-char!", {Scheme = Scheme([], [], makeFunType [textOutputPortType; charType] unitType); IsMutable = false }
        // What `get-output-string` is built on. A builtin because the failure it
        // has to report — a port that is not a string port — is a value rather
        // than an exception on the .NET side.
        Name.ofString "writer->string", {Scheme = Scheme([], [], makeFunType [textOutputPortType] stringType); IsMutable = false }
        Name.ofString "reader->list", {Scheme = Scheme([], [], makeFunType [inputPortType] (makeListType stringType)); IsMutable = false }
        Name.ofString "reader->vec", {Scheme = Scheme([], [], makeFunType [inputPortType] (makeVecType stringType)); IsMutable = false }

        // Strings. `string-append` and `string-length` are `std/prelude`'s,
        // being ordinary .NET calls; this one is here to sit with the other
        // emptiness predicates rather than alone in the library.
        Name.ofString "string-empty?", {Scheme = Scheme([], [], makeFunType [stringType] boolType); IsMutable = false }
        // A string from and to .NET's own, `System.String`. A .NET member
        // that takes or returns one directly is converted at the call; these
        // are for one nested in another type, such as a `(Seq System.String)`.
        Name.ofString "string->clr-string", {Scheme = Scheme([], [], makeFunType [stringType] clrStringType); IsMutable = false }
        Name.ofString "clr-string->string", {Scheme = Scheme([], [], makeFunType [clrStringType] stringType); IsMutable = false }

        // Keyword & Symbol conversions / predicates
        Name.ofString "keyword->string", {Scheme = Scheme([], [], makeFunType [keywordType] stringType); IsMutable = false }
        Name.ofString "string->keyword", {Scheme = Scheme([], [], makeFunType [stringType] keywordType); IsMutable = false }
        Name.ofString "symbol->string", {Scheme = Scheme([], [], makeFunType [symbolType] stringType); IsMutable = false }
        Name.ofString "string->symbol", {Scheme = Scheme([], [], makeFunType [stringType] symbolType); IsMutable = false }
        // Characters. A `char` is a Unicode scalar value, so `char->int` is a
        // codepoint rather than a UTF-16 code unit.
        //
        // No `string-ref`, and no other index-based accessor: indexing a
        // UTF-8 string by codepoint is O(n), so an innocent-looking loop over
        // indices is quadratic. String traversal belongs to a cursor.
        Name.ofString "char->int", {Scheme = Scheme([], [], makeFunType [charType] intType); IsMutable = false }
        Name.ofString "int->char", {Scheme = Scheme([], [], makeFunType [intType] charType); IsMutable = false }
        Name.ofString "char->string", {Scheme = Scheme([], [], makeFunType [charType] stringType); IsMutable = false }

        // Classification and case are (std unicode chars), which (std prelude)
        // re-exports: tables generated from the UCD, of the same Unicode version
        // as the rest of (std unicode ...).

        // --- String cursors ---
        //
        // A position in a string, and what replaces the `string-ref` that is
        // deliberately missing. Every operation takes the string as well as the
        // cursor, because the cursor is a bare offset and decoding needs the
        // text — which is also the shape `Iterable` wants, its methods all
        // taking the sequence and the cursor both.
        //
        // There is no cursor-to-int and no int-to-cursor, and that is the
        // design rather than an omission: a cursor is only ever made from a
        // string and only ever moved one character at a time, so every value
        // that exists sits on a character boundary, and the offset inside can
        // change meaning when the storage does. Cursor *comparison* comes from
        // the C# operators, exactly as for `char`.
        Name.ofString "string-cursor-start", {Scheme = Scheme([], [], makeFunType [stringType] stringCursorType); IsMutable = false }
        Name.ofString "string-cursor-end", {Scheme = Scheme([], [], makeFunType [stringType] stringCursorType); IsMutable = false }
        Name.ofString "string-cursor-end?", {Scheme = Scheme([], [], makeFunType [stringType; stringCursorType] boolType); IsMutable = false }
        Name.ofString "string-cursor-ref", {Scheme = Scheme([], [], makeFunType [stringType; stringCursorType] charType); IsMutable = false }
        Name.ofString "string-cursor-next", {Scheme = Scheme([], [], makeFunType [stringType; stringCursorType] stringCursorType); IsMutable = false }
        Name.ofString "string-cursor-prev", {Scheme = Scheme([], [], makeFunType [stringType; stringCursorType] stringCursorType); IsMutable = false }
        // The character and the cursor after it, in one call. The unit at the
        // cursor answers both questions, so a traversal that asks separately
        // reads and bounds-checks it twice. The tuple is a `ValueTuple` and
        // does not allocate, so this costs a destructuring and no more.
        Name.ofString "string-cursor-ref+next", {Scheme = Scheme([], [], makeFunType [stringType; stringCursorType] (TTuple [charType; stringCursorType])); IsMutable = false }
        Name.ofString "substring", {Scheme = Scheme([], [], makeFunType [stringType; stringCursorType; stringCursorType] stringType); IsMutable = false }
        // Where `needle` first, or last, starts. Positions are cursors, as
        // everywhere else; there is no byte index to get wrong.
        Name.ofString "string-search", {Scheme = Scheme([], [], makeFunType [stringType; stringType] (makeOptionType stringCursorType)); IsMutable = false }
        Name.ofString "string-search-backward", {Scheme = Scheme([], [], makeFunType [stringType; stringType] (makeOptionType stringCursorType)); IsMutable = false }
        // The first character at or after a cursor that is one of a set,
        // given as a string. A set of ASCII characters is a vectorized byte
        // search.
        Name.ofString "string-search-any", {Scheme = Scheme([], [], makeFunType [stringType; stringType; stringCursorType] (makeOptionType stringCursorType)); IsMutable = false }
        // The character count, as against `string-length`'s storage count. Two
        // names because they are two questions with two answers and two costs:
        // this one walks.
        Name.ofString "string-count", {Scheme = Scheme([], [], makeFunType [stringType] intType); IsMutable = false }

        // StringBuilder, the accumulator behind the `Stringing` collector. Same
        // shape as the other builders: `add!` mutates and answers `Unit`, and
        // the identity it hands back never changes (§8.1).
        Name.ofString "stringbuilder-empty", {Scheme = Scheme([], [], makeFunType [] stringBuilderType); IsMutable = false }
        Name.ofString "stringbuilder-add!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; charType] unitType); IsMutable = false }
        Name.ofString "stringbuilder-add-string!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; stringType] unitType); IsMutable = false }
        // The text between two cursors, and a number, appended without the
        // string `substring` or `long->string` would make first.
        Name.ofString "stringbuilder-add-substring!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; stringType; stringCursorType; stringCursorType] unitType); IsMutable = false }
        Name.ofString "stringbuilder-add-long!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; longType] unitType); IsMutable = false }
        Name.ofString "stringbuilder-add-double!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; doubleType] unitType); IsMutable = false }
        // Empties one for reuse. The identity is unchanged, as `add!` leaves it.
        Name.ofString "stringbuilder-clear!", {Scheme = Scheme([], [], makeFunType [stringBuilderType] unitType); IsMutable = false }
        // One UTF-8 byte rather than a scalar, for a reader that holds codes.
        // The bytes are checked when the builder becomes a string, which
        // fails if they do not form whole scalars.
        Name.ofString "stringbuilder-add-byte!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; intType] unitType); IsMutable = false }
        // Bytes `start` to `end` of an array, the second exclusive, checked
        // as `add-byte!`'s are: for a reader that copies a run of its input
        // in one piece.
        Name.ofString "stringbuilder-add-bytes!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; makeArrayType byteType; intType; intType] unitType); IsMutable = false }
        // One UTF-16 code unit, for a reader taking units from a text port. A
        // surrogate pair given in two calls becomes its scalar, and one left
        // unpaired fails when the builder becomes a string.
        Name.ofString "stringbuilder-add-unit!", {Scheme = Scheme([], [], makeFunType [stringBuilderType; intType] unitType); IsMutable = false }
        Name.ofString "stringbuilder-length", {Scheme = Scheme([], [], makeFunType [stringBuilderType] intType); IsMutable = false }
        // One UTF-8 byte back out, the counterpart of `add-byte!`, for a reader
        // that holds codes. Indices are bytes, not characters.
        Name.ofString "stringbuilder-byte-ref", {Scheme = Scheme([], [], makeFunType [stringBuilderType; intType] intType); IsMutable = false }
        // Does the builder hold exactly this text? What lets a name be compared
        // against one already interned without building the string to compare
        // with — the allocation is the cost of interning a name a document
        // repeats.
        Name.ofString "stringbuilder=?", {Scheme = Scheme([], [], makeFunType [stringBuilderType; stringType] boolType); IsMutable = false }
        Name.ofString "stringbuilder->string", {Scheme = Scheme([], [], makeFunType [stringBuilderType] stringType); IsMutable = false }

        Name.ofString "keyword?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] boolType); IsMutable = false }
        Name.ofString "symbol?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] boolType); IsMutable = false }

        // List constructors (builtins backed by SchemeList)
        //
        // `list` is variadic through its `FunMeta` below, so `(list 1 2 3)`
        // spreads like any other `#:rest` function. Its *type* is the unary
        // `(-> (Array %a) (List %a))` that `#:rest` always resolves to, which is
        // what it means as a value: `(def f list)` binds the array form.
        Name.ofString "list", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (TVar(Name.ofString "a"))] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "Cons", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a"); makeListType (TVar(Name.ofString "a"))] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "Nil", {Scheme = Scheme([Name.ofString "a"], [], makeListType (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "cons", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a"); makeListType (TVar(Name.ofString "a"))] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }

        // List operations
        Name.ofString "list-empty", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "list-head", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "list-tail", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "list-empty?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] boolType); IsMutable = false }
        Name.ofString "list-length", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] intType); IsMutable = false }
        Name.ofString "list-reverse", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }

        // `list-map`, `list-filter`, `list-foldl`, `list-foldr` and
        // `list-for-each` are *not* here. They take a procedure, and a
        // parameter declared `-?->` is what gets a suspending copy generated —
        // which the compiler can only do from a body it can see. So they are in
        // `prelude.bjo`, written in Bjolang.
        //
        // They cannot be in both places. A builtin is emitted as a static on
        // `BjolangRuntime` and a prelude function as a static on
        // `prelude_Module`, both in scope at a call site, and C# reports the
        // pair as an ambiguous call — so the two modules that sit *below* the
        // prelude walk their lists by hand instead.
        //
        // Everything left in this section takes no procedure, so there is
        // nothing about it a colour could describe.
        Name.ofString "list-ref", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a")); intType] (TVar(Name.ofString "a"))); IsMutable = false }
        // No `list-count`. It was the same O(n) walk as `list-length` under a
        // second name, inherited from `SchemeList.Count` being a C# alias for
        // `Length` — one operation should have one name, and `length` is the
        // one every collection here answers to.

        // Vec operations
        Name.ofString "vec-empty", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vec-ref", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a")); intType] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "vec-set", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a")); intType; TVar(Name.ofString "a")] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vec-add", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a")); TVar(Name.ofString "a")] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vec-pop", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vec-pop-first", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }
        // Variadic past the first two, through its `FunMeta` below, so its flat
        // type takes the rest array.
        Name.ofString "vec-append", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a")); makeVecType (TVar(Name.ofString "a")); makeArrayType (makeVecType (TVar(Name.ofString "a")))] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }
        // The seven `vec-` operations that take a procedure are not here, for
        // the reason the `list-` ones are not: their callbacks are declared
        // `-?->` and a suspending copy is only generated from a Bjolang body.
        //
        // Unlike the list ones they did *not* give up their C# implementation.
        // An RRB tree is copied by an algorithm worth keeping, so each is a
        // `defbjouble` in `prelude.bjo` whose ordinary half is still the call
        // below — renamed `Rrb*` so that the two are never both in scope — and
        // whose suspending half is a walk written by hand.
        // `vec-length` rather than `vec-count`, even though the RRB member is
        // `Count`: the name a Bjolang program writes is the language's, not the
        // one the backing type happens to use, and `list-length`, `string-length`
        // and `array-length` had already settled which word that is.
        Name.ofString "vec-length", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] intType); IsMutable = false }
        // Note the shape of the pair: `vec-empty` is the *constructor* and
        // `vec-empty?` the predicate, which reads badly but is the name the
        // `?` convention demands. The predicate is O(1), off the same stored
        // count `vec-length` reads.
        Name.ofString "vec-empty?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] boolType); IsMutable = false }
        Name.ofString "vec-compact", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }

        // Array
        // Array operations
        // `(make-array n)`, or `(make-array n #:fill x)` with every element `x`.
        // The flat type has the keyword after the length, as a `defun`'s has;
        // `FunMetas` below says it is one. Without `#:fill` the call is the
        // runtime's one-argument overload, `new T[n]`, and costs what it did.
        Name.ofString "make-array",   { Scheme = Scheme([Name.ofString "a"], [], makeFunType [intType; TVar(Name.ofString "a")] (makeArrayType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "array-ref",    { Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (TVar(Name.ofString "a")); intType] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "array-set!",   { Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (TVar(Name.ofString "a")); intType; TVar(Name.ofString "a")] unitType); IsMutable = false }
        Name.ofString "array-length", { Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (TVar(Name.ofString "a"))] intType); IsMutable = false }
        // What a growable array is written over: `make-array`, and this when it
        // fills up. Shrinks too.
        Name.ofString "array-resize", { Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (TVar(Name.ofString "a")); intType] (makeArrayType (TVar(Name.ofString "a")))); IsMutable = false }
        // An array is the cheapest thing to build a `Vec` out of. `vecbuilder`
        // is sized for a vec of a million; these are for a great many small
        // ones. The slice is `start` and `count`, as `vec-slice` takes them.
        Name.ofString "array->vec",   { Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (TVar(Name.ofString "a"))] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "subarray->vec", { Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeArrayType (TVar(Name.ofString "a")); intType; intType] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }


        // Option
        Name.ofString "Some", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] (makeOptionType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "None", {Scheme = Scheme([Name.ofString "a"], [], makeOptionType (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "some?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeOptionType (TVar(Name.ofString "a"))] boolType); IsMutable = false }
        Name.ofString "none?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeOptionType (TVar(Name.ofString "a"))] boolType); IsMutable = false }
        Name.ofString "option-ref", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeOptionType (TVar(Name.ofString "a"))] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "option-ref-or", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeOptionType (TVar(Name.ofString "a")); TVar(Name.ofString "a")] (TVar(Name.ofString "a"))); IsMutable = false }

        // Result. Built in for the same reason Option is: a `#:exceptions`
        // interop call returns one on every invocation, so it cannot be
        // something each file has to declare for itself.
        //
        // Every one of these is shadowed by a `Result` a module declares of its
        // own — the type definition rebinds `Ok` and `Err`, and both inference
        // and code generation look at what the module declared before they look
        // here. Modules that predate this and carry their own Result keep
        // compiling to their own union, unchanged.
        Name.ofString "Ok", {Scheme = Scheme([Name.ofString "e"; Name.ofString "a"], [], makeFunType [TVar(Name.ofString "a")] (makeResultType (TVar(Name.ofString "e")) (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "Err", {Scheme = Scheme([Name.ofString "e"; Name.ofString "a"], [], makeFunType [TVar(Name.ofString "e")] (makeResultType (TVar(Name.ofString "e")) (TVar(Name.ofString "a")))); IsMutable = false }

        // Syntax. The cases of `Bjolang.Runtime.Syntax`, monomorphic because
        // the type takes no argument: a form holds forms.
        //
        // `SSym` is an identifier and `SDatum` is a quoted symbol written as
        // data. They carry the same payload and mean opposite things to
        // hygiene: the first is renamed when a macro constructs it, the second
        // never is, because it is a value rather than a reference to a binding.
        Name.ofString "SSym", {Scheme = Scheme([], [], makeFunType [symbolType] syntaxType); IsMutable = false }
        Name.ofString "SDatum", {Scheme = Scheme([], [], makeFunType [symbolType] syntaxType); IsMutable = false }
        Name.ofString "SInt", {Scheme = Scheme([], [], makeFunType [stringType] syntaxType); IsMutable = false }
        Name.ofString "SStr", {Scheme = Scheme([], [], makeFunType [stringType] syntaxType); IsMutable = false }
        Name.ofString "SChar", {Scheme = Scheme([], [], makeFunType [charType] syntaxType); IsMutable = false }
        Name.ofString "SKey", {Scheme = Scheme([], [], makeFunType [keywordType] syntaxType); IsMutable = false }
        Name.ofString "SList", {Scheme = Scheme([], [], makeFunType [makeListType syntaxType] syntaxType); IsMutable = false }
        Name.ofString "SPunct", {Scheme = Scheme([], [], makeFunType [stringType] syntaxType); IsMutable = false }

        // What the `str` and `->str` of a `#"..."` desugar to inside a `#'`
        // template: an `SSym` with the `Resolved` origin.
        Name.ofString "syntax-resolved", {Scheme = Scheme([], [], makeFunType [symbolType] syntaxType); IsMutable = false }

        // What `,@` desugars to. Deliberately not a general `list-append`:
        // `std/prelude` publishes one of those, and a builtin sharing its name
        // is ambiguous to C# wherever both are in scope.
        Name.ofString "syntax-splice", {Scheme = Scheme([], [], makeFunType [makeListType syntaxType; makeListType syntaxType] (makeListType syntaxType)); IsMutable = false }

        // How a transformer rejects its input. Types as a `Syntax` so it can
        // stand beside the arms that return one; it never returns.
        Name.ofString "syntax-error", {Scheme = Scheme([], [], makeFunType [syntaxType; stringType] syntaxType); IsMutable = false }

        // The value-level `compare`: base-name equality on identifiers, which a
        // transformer gets as its third parameter and everything else has to
        // ask for. A `syntax-match` pattern's `'name` compiles to a call here.
        Name.ofString "syntax-ident=?", {Scheme = Scheme([], [], makeFunType [syntaxType; syntaxType] boolType); IsMutable = false }

        Name.ofString "syntax->string", {Scheme = Scheme([], [], makeFunType [syntaxType] stringType); IsMutable = false }
        Name.ofString "syntax-file", {Scheme = Scheme([], [], makeFunType [syntaxType] stringType); IsMutable = false }
        Name.ofString "syntax-line", {Scheme = Scheme([], [], makeFunType [syntaxType] intType); IsMutable = false }
        // `(syntax-at form source)`: `form` carrying `source`'s range, so a
        // diagnostic about the built form points at the input it came from.
        Name.ofString "syntax-at", {Scheme = Scheme([], [], makeFunType [syntaxType; syntaxType] syntaxType); IsMutable = false }

        // Seq operations. A Seq is lazy: nothing below that returns one does any
        // work until the result is consumed.
        Name.ofString "seq-empty", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "seq-empty?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a"))] boolType); IsMutable = false }
        // No `seq-tail`. `IEnumerable` has no cheap tail: the rest of a
        // sequence can only be described as the source minus a prefix, so
        // walking with one re-enumerates from the start per element and re-runs
        // whatever the generator does. `(seq-drop s 1)` says the same thing
        // without inviting the walk, and a walk is what `loop` is for.
        Name.ofString "seq-head", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a"))] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "seq-map", {Scheme = Scheme([Name.ofString "a"; Name.ofString "b"], [], makeFunType [makeFunType [TVar(Name.ofString "a")] (TVar(Name.ofString "b")); makeSeqType (TVar(Name.ofString "a"))] (makeSeqType (TVar(Name.ofString "b")))); IsMutable = false }
        Name.ofString "seq-filter", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeFunType [TVar(Name.ofString "a")] boolType; makeSeqType (TVar(Name.ofString "a"))] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        // The generator maps a state to the next element and the state after
        // it, or to None to stop.
        Name.ofString "seq-unfold", {Scheme = Scheme([Name.ofString "a"; Name.ofString "s"], [], makeFunType [makeFunType [TVar(Name.ofString "s")] (makeOptionType (TTuple [TVar(Name.ofString "a"); TVar(Name.ofString "s")])); TVar(Name.ofString "s")] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "seq-take", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a")); intType] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "seq-drop", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a")); intType] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "seq-append", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a")); makeSeqType (TVar(Name.ofString "a"))] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        // `seq-length` walks the sequence, and a walk of a `Seq` over an
        // effectful source is a *consumption*: asking a `port->seq` its length
        // reads the port to the end. The name matches the rest of the library
        // rather than warning about that, because the hazard belongs to the
        // source — the same walk over a `list->seq` is merely O(n).
        Name.ofString "seq-length", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a"))] intType); IsMutable = false }
        Name.ofString "seq-range", {Scheme = Scheme([], [], makeFunType [intType; intType] (makeSeqType intType)); IsMutable = false }

        // Seq conversions
        Name.ofString "list->seq", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "seq->list", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a"))] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vec->seq", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] (makeSeqType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "seq->vec", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a"))] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }

        // The builders' mutators all answer `Unit` rather than the builder —
        // §8.1, and the precondition it asks for holds: all three are classes
        // that mutate in place and whose identity can never change, so nothing
        // is lost by not handing the reference back.
        //
        // The reason to bother is §8.2. Under a universal must-use rule a
        // mutator that returns something makes every call site ceremony, and
        // there are far more of those than there are places that wanted to
        // thread a builder through a loop slot. The ones that did are written
        // with the builder named, which reads better anyway.

        // VecBuilder operations
        Name.ofString "vecbuilder-empty", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeVecBuilderType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vecbuilder-empty/small", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeVecBuilderType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vec->vecbuilder", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] (makeVecBuilderType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vecbuilder-add!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecBuilderType (TVar(Name.ofString "a")); TVar(Name.ofString "a")] unitType); IsMutable = false }
        Name.ofString "vecbuilder-set!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecBuilderType (TVar(Name.ofString "a")); intType; TVar(Name.ofString "a")] unitType); IsMutable = false }
        Name.ofString "vecbuilder-ref", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecBuilderType (TVar(Name.ofString "a")); intType] (TVar(Name.ofString "a"))); IsMutable = false }
        Name.ofString "vecbuilder-length", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecBuilderType (TVar(Name.ofString "a"))] intType); IsMutable = false }
        Name.ofString "vecbuilder->vec", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecBuilderType (TVar(Name.ofString "a"))] (makeVecType (TVar(Name.ofString "a")))); IsMutable = false }

        // SchemeListBuilder operations
        Name.ofString "listbuilder-empty", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [] (makeListBuilderType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "list->builder", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] (makeListBuilderType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "list->listbuilder", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListType (TVar(Name.ofString "a"))] (makeListBuilderType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "listbuilder-add!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListBuilderType (TVar(Name.ofString "a")); TVar(Name.ofString "a")] unitType); IsMutable = false }
        Name.ofString "listbuilder-add-range!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListBuilderType (TVar(Name.ofString "a")); makeSeqType (TVar(Name.ofString "a"))] unitType); IsMutable = false }
        Name.ofString "listbuilder-length", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListBuilderType (TVar(Name.ofString "a"))] intType); IsMutable = false }
        Name.ofString "listbuilder->list", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeListBuilderType (TVar(Name.ofString "a"))] (makeListType (TVar(Name.ofString "a")))); IsMutable = false }

        // A cursor over a Vec: a struct that walks the leaf arrays, so a walk
        // allocates nothing. `done?` and `current` only read it, and
        // `vec-cursor-next` answers the cursor one element on.
        Name.ofString "vec-cursor", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a"))] (makeVecCursorType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "vec-cursor-done?", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecCursorType (TVar(Name.ofString "a"))] boolType); IsMutable = false }

        // A walk of a `Seq`: its .NET enumerator, with .NET's protocol.
        // `next!` is `MoveNext` and answers whether the walk is on an element;
        // `current` is `Current`. A `Seq` has no tail to step to, so a walk has
        // to hold the enumerator to pull each element once.
        //
        // Not a cursor: stepping it moves it for everyone who holds it, where a
        // cursor (`vec-cursor`) is a position that does not change. `(start s)`
        // makes a fresh one per walk, which is what keeps a `Seq` re-enumerable.
        Name.ofString "seq-enumerator", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqType (TVar(Name.ofString "a"))] (makeSeqEnumeratorType (TVar(Name.ofString "a")))); IsMutable = false }
        Name.ofString "seq-enumerator-next!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqEnumeratorType (TVar(Name.ofString "a"))] boolType); IsMutable = false }
        Name.ofString "seq-enumerator-current", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqEnumeratorType (TVar(Name.ofString "a"))] (TVar(Name.ofString "a"))); IsMutable = false }
        // Ends a walk that stops before the end: disposes the enumerator, so
        // that a file the sequence opened for the walk is closed now.
        Name.ofString "seq-enumerator-end!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqEnumeratorType (TVar(Name.ofString "a"))] unitType); IsMutable = false }
        // The same, for a walk that an exception leaves: the sequence's own
        // loops end their cursors with `iterable-cleanup` then.
        Name.ofString "seq-enumerator-abort!", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeSeqEnumeratorType (TVar(Name.ofString "a"))] unitType); IsMutable = false }
        // A loop guard's test in a sequence: its yield flag is set, and no
        // abort disposes the sequence. See `LoopDesugar.guardLoop`.
        Name.ofString "seq-stopped-at-yield?", {Scheme = Scheme([], [], makeFunType [boolType] boolType); IsMutable = false }
        Name.ofString "vec-cursor-current", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecCursorType (TVar(Name.ofString "a"))] (TVar(Name.ofString "a"))); IsMutable = false }
        // A vec cursor is a value: `next` answers the cursor one element on,
        // and the cursor it was given still stands where it stood.
        Name.ofString "vec-cursor-next", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecCursorType (TVar(Name.ofString "a"))] (makeVecCursorType (TVar(Name.ofString "a")))); IsMutable = false }
        // The walk of `count` elements from `from`: what `in-vec` walks with.
        Name.ofString "vec-cursor-slice", {Scheme = Scheme([Name.ofString "a"], [], makeFunType [makeVecType (TVar(Name.ofString "a")); intType; intType] (makeVecCursorType (TVar(Name.ofString "a")))); IsMutable = false }
      ]
      LocalBindings = Map.empty
      // Filled in by `checkDecl`, from `Bindings`, once per top-level
      // declaration. Empty here because nothing is being checked yet.
      Resolved = NameMap.empty
      ResolvedFunMetas = NameMap.empty
      Unshadowed = Set.empty
      TraitMethodNames = Set.empty
      DeprecatedNames = deprecatedBuiltins |> Map.toSeq |> Seq.map (fun (n, advice) -> Name.ofString n, advice) |> Map.ofSeq
      ImplMethod = None
      ImplSites = Map.empty
      Registry = emptyRegistry
      FunMetas = NameMap.ofList [
          // The recorded element type is the declaration's own rigid variable.
          // That is fine: the call site unifies each rest slot against a *fresh*
          // meta and lets the flat unification against the instantiated function
          // type supply the real one, so `FunMeta` is consulted only for the
          // call's shape. See the comment in `infer`'s structured-call branch.
          (Name.ofString "list", { MandatoryCount = 0; KeywordParams = []; RestParam = Some (TVar(Name.ofString "a")) })
          // `(choose e1 e2 e3)`. Without this the call site would have to pass
          // the array itself: the flat type takes one `(Array (Event %a))` and
          // would refuse the shorter argument list.
          (Name.ofString "choose", { MandatoryCount = 0; KeywordParams = []; RestParam = Some (TCon(Name.ofString "Event", [ TVar(Name.ofString "a") ])) })
          // `(make-array n #:fill x)`. The runtime has an overload for each:
          // C# picks the filling one only when `__kw_fill:` is passed.
          (Name.ofString "make-array", { MandatoryCount = 1; KeywordParams = [ (Name.ofString "fill", TVar(Name.ofString "a")) ]; RestParam = None })
          // `(vec-append a b c ...)`: two vecs at least, and any more after.
          (Name.ofString "vec-append", { MandatoryCount = 2; KeywordParams = []; RestParam = Some (TCon(Name.ofString "Vec", [ TVar(Name.ofString "a") ])) })
      ]
      CurrentModule = ""
      // A `with-return` is the only thing that puts one of these in scope, and
      // there is none around the prelude.
      Escapes = Map.empty }

/// The names already bound by `using static BjolangRuntime`.
let builtinNames: Set<Name> =
    prelude.Bindings |> NameMap.toSeq |> Seq.map fst |> Set.ofSeq

/// The builtins as Bjolang spells them, for comparing with C# member names.
let private builtinTexts: Set<string> = builtinNames |> Set.map Name.text

/// The builtins as C# spells them. `stringsubsearch` is a different Bjolang
/// name from `string-search`, and the same C# one.
let private spelledBuiltins: Set<string> = builtinTexts |> Set.map Naming.sanitizeIdent

/// The C# name under which a module-level binding is emitted.
///
/// A binding named the same as a builtin gets a derived name, and so does one
/// spelled the same in C# as a builtin, or as `Main`, which C# would take for a
/// second entry point.
/// Otherwise `using static BjolangRuntime` and `using static <module>_Module`
/// provide two members with the same name, and C# resolves a bare call to neither of
/// them — even in a module that only wanted the builtin and never imported
/// the shadow. The shadowing module could just be reached transitively.
///
/// The prefix is prepended before sanitization, for the same reason as `keywordParamName`:
/// a binding named like a C# keyword is sanitized to `@base`, and
/// `shadow__@base` is not an identifier at all.
///
/// Derived, not published: the metadata carries the bjolang name, and each reader
/// calculates the same string again — like `Naming.suspendingCopy`.
let moduleMemberName (name: string) : string =
    let spelled = Naming.sanitizeIdent name

    if Set.contains name builtinTexts || Set.contains spelled spelledBuiltins || spelled = "Main" then
        Naming.sanitizeIdent ("shadowed__" + name)
    else
        spelled

/// The same name, as reflection asks for it.
///
/// `@` is how C# source code spells an identifier that collides with a keyword,
/// and is not part of the name: `public static Syntax @do(...)` is a method
/// named `do`. Anything reaching into a built assembly by name — the macro table,
/// the REPL reading back a value — asks for that spelling.
let moduleClrMemberName (name: string) : string =
    (moduleMemberName name).TrimStart '@'
