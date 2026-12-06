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

module Bjolang.Ast

open Lexer

// --- S-Expression Types ---
type SExpr =
    | SAtom of LexedToken
    | SList of SExpr list * Range

let getRange =
    function
    | SAtom t -> t.Range
    | SList(_, r) -> r

/// The form with every range in it marked as the code of `moduleKey`.
///
/// Applied to a module's forms once its includes are spliced and before they
/// are parsed, so an included file's code is the including module's.
let rec stampModule (moduleKey: string) (s: SExpr) : SExpr =
    match s with
    | SAtom t -> SAtom { t with Range = { t.Range with Module = moduleKey } }
    | SList(items, r) -> SList(items |> List.map (stampModule moduleKey), { r with Module = moduleKey })

/// The marker `Codegen.serializeExprFrom` writes around a published body's
/// node whose code belongs to another module than its surroundings.
///
/// `%origin` reads as the quoted symbol `origin`, as a type variable does. No
/// body that type-checked applies a quoted symbol, so no published body has
/// this shape of its own.
let originMarker = "%origin"

/// A body read back from metadata, with each range marked as the code of the
/// module that wrote it: `home`, except inside a `(%origin "key" form)`
/// marker, which says `form` is the code of `key`.
///
/// Only for metadata. Source never has its markers honoured, so no module can
/// claim that its own code was written by another.
let rec readOrigins (home: string) (s: SExpr) : SExpr =
    match s with
    | SList([ SAtom { Token = Lexer.QuotedSymbol marker }; SAtom { Token = Lexer.StringLit key }; inner ], _) when
        "%" + marker = originMarker
        ->
        readOrigins key inner
    | SAtom t -> SAtom { t with Range = { t.Range with Module = home } }
    | SList(items, r) -> SList(items |> List.map (readOrigins home), { r with Module = home })

// --- AST Types ---
// Every node carries a Range to enable #line emission.

/// Whether a definition or lambda was *written* as one that may suspend.
///
/// This is the syntactic half of what `TypedAST.Effect` is the type-level half
/// of, and the two alphabets differ on purpose: `Effect` has a third case for a
/// variable, and no source form spells one. Keeping them apart means the parser
/// never has to name something a program cannot write.
///
/// The colour is on the *definition*, not on the signature. `(: fetch (-> string
/// string))` is what you write for a bjoroutine too — an arrow says what a
/// function takes and returns, and `defbjo` says whether calling it is a yield
/// point. The two are only joined up in `checkDecl`, which recolours the
/// declared type before unifying with it.
type Colour =
    /// `defun` / `fun`. Cannot suspend.
    | Ordinary
    /// `defbjo` / `bjoroutine`. May suspend; calling it is a yield point.
    | Suspending

/// What the enclosing cancellation scope does about a fiber that was started
/// inside it.
///
/// A scope waits for its children before it returns, so the first question about
/// any spawn is whether it is one of those children. These four answers are the
/// four surface forms, and the code generator emits a different runtime entry
/// point for each; nothing else about them differs.
type SpawnKind =
    /// `(bjo (f x))`. A child, and the caller gets the promise. It is a value
    /// like any other, so `MustUse` applies: join it, race it, or say `ignore`.
    ///
    /// The scope waits for it but does not report its failure, because the
    /// failure is on the promise the caller is holding and reading it is what
    /// `bjo` is for.
    | SpawnScoped
    /// `(spawn (f x))`. The same child, returning `Unit` because the scope is
    /// the only thing that needs the handle — and therefore the only thing that
    /// can report a failure, so this one's failure is the scope's.
    ///
    /// It exists so that the common case does not have to write
    /// `(ignore (bjo ...))`. Exempting `bjo` from `MustUse` instead was the
    /// alternative, and a second form is cheaper than a hole in a rule that has
    /// no other exceptions.
    | SpawnUnit
    /// `(spawn/daemon (f x))`. Cancelled by the scope, but not waited for: a
    /// heartbeat, a logger, a metrics pump.
    | SpawnDaemon
    /// `(spawn/detached (f x))`. Outside the scope entirely — nothing waits for
    /// it and nothing cancels it. The name is meant to look uncomfortable.
    | SpawnDetached

type FType =
    | TName of string * Range
    | TApp of string * FType list * Range
    // (-> MandatoryTypes... (#:key KeyType)... #:rest RestElemType ReturnType)
    //
    // The colour is `Ordinary` for everything a program writes by hand: a
    // signature says what a function takes and returns, and `defbjo` says
    // whether calling it suspends. `Suspending` reaches here only from module
    // metadata, where the arrow is spelled `-bjo->` because the importing side
    // has no definition to read the colour off.
    | TArrow of FType list * (string * FType) list * FType option * FType * Colour * Range

type UnionCase =
    | SimpleCase of string * Range
    /// A case with payload types.
    | DataCase of string * FType list * Range

type RecordField =
    { Name: string
      Type: FType
      /// `#:mutable` on the field: it may be written in place by
      /// `record-set!`, and only by the module that declared the record.
      ///
      /// A property of the *field* rather than of the type, because it decides
      /// two unrelated things about it: which half of the emitted C# record it
      /// lands in — a positional parameter is init-only, so a mutable field
      /// has to be declared in the body — and whether constructing the record
      /// is a syntactic value. The second is why it has to survive into a
      /// module's published metadata: an importer that did not know would
      /// generalize a construction over a cell that exists once.
      Mutable: bool
      Range: Range }

/// How many times an element of a grammar sequence occurs.
type GRep =
    /// Once.
    | GOne
    /// `item ...`: zero or more times.
    | GStar
    /// `item ...+`: one or more times.
    | GPlus

/// One item of a `def/grammar`. See `Docs/Grammar-design.org`.
///
/// The types here are as written. `CheckDecl` resolves them into the
/// `TypedAST.GrammarItem` that a literal is matched against.
type GItem =
    /// A type: a terminal such as `string`, a production of a grammar, a
    /// grammar parameter, or any other type. A literal atom or a spliced value
    /// of the type matches it.
    | GType of FType * Range
    /// `,T`: only a spliced value of the type matches it.
    | GSpliceOnly of FType * Range
    /// `'kw`: the symbol `kw` alone. It holds no value.
    | GKeyword of string * Range
    /// `(kw elem ...)` or `(elem ...)`: a nested list, with the keyword at its
    /// head if there is one.
    | GList of string option * GElem list * Range
    /// `[elem ...]`: a nested vec.
    | GVec of GElem list * Range
    /// `(:? item)`: the item, or nothing.
    | GOpt of GItem * Range
    /// `(:or (: Case item) ...)`: one of the alternatives.
    | GOr of (string * GItem * Range) list * Range
    /// `(:each (: field item) ...)`: each item at most once, in any order.
    | GEach of (string * GItem * Range) list * Range
    /// `(T #:check f)`: an atom of type `T`, which the function `f` turns into
    /// the production's type or refuses. Only the whole body of a production.
    /// The module is the one that declares `f`, when module metadata names
    /// it: `#:module`.
    | GChecked of FType * string * string option * Range

/// One element of a sequence: an item, its label if it has one, and how many
/// times it occurs.
and GElem =
    { Label: string option
      Item: GItem
      Rep: GRep
      Range: Range }

/// One production: its name, and the sequence it is made of.
type GProduction =
    { Name: string
      Body: GElem list
      Range: Range }

/// A `def/grammar`. `TypeArgs` are the grammar's parameters, without the `'`.
/// Each production is a type that takes all of them.
type Grammar =
    { Name: string
      TypeArgs: string list
      Productions: GProduction list
      /// Read back from module metadata: the types are declared already, and
      /// every name is a key.
      RulesOnly: bool
      Range: Range }

type TypeDefKind =
    | Alias of FType
    /// `(Newtype T)`: a type of its own for the checker, with `T`'s
    /// representation at run time. Built `(Name x)`, taken apart by pattern.
    | Newtype of FType
    | Union of UnionCase list
    /// A record, and whether it is a *value* type (struct).
    | Record of RecordField list * bool

type TypeDef =
    { Name: string
      TypeArgs: string list
      Kind: TypeDefKind
      /// `#:opaque` on the declaration: only the declaring module's code may
      /// use the representation.
      ///
      /// The representation itself is published and registered like any
      /// other, so that a body the module published can be checked where it is
      /// spliced; `Registry.OpaqueTypes` is where the access is decided. No
      /// secret is spent on publishing it: the emitted C# members are public
      /// either way.
      IsOpaque: bool
      /// `#:carries (T ...)`: the .NET exception types a value of the type can
      /// hold, as written. `raise-err` of an `Err` of the type raises them; see
      /// `RaiseGraph`. Empty when not declared.
      Carries: string list
      Range: Range }


type Pattern =
    | PWildcard of Range
    | PIdent of string * Range
    | PInt of string * Range
    | PString of string * Range
    /// A Unicode scalar value. See `Lexer.CharLit`.
    | PChar of int * Range
    | PBool of bool * Range
    | PKeyword of string * Range
    | PQuotedSymbol of string * Range
    | PList of Pattern list * Pattern option * Range // (items, optional tail, range)
    | PVec of Pattern list * Pattern option * Range // (items, optional tail, range)
    | PArray of Pattern list * Pattern option * Range // (items, optional tail, range)
    | PTuple of Pattern list * Range
    | PConstruct of string * Pattern list * Range
    /// `(:is System.IO.IOException e)` — matches when the value is of that .NET type, binding it there at the narrowed type.
    /// The binder is optional. Used in `Err` arms.
    | PTypeTest of string * string option * Range
    /// `(:view step p)` — hand the value to `step` and match what comes back
    /// against `p`. The only pattern that runs code.
    ///
    /// The step is a function-valued expression of the scope the `match` sits
    /// in, not of the clause: nothing the pattern binds is visible to it. A
    /// step written with `&` is read as a lambda over the value, so that the
    /// emitter has a body to inline rather than a closure to call.
    | PView of Expr * Pattern * Range
    /// Alternatives, none of which may bind: what `case` builds from a clause's
    /// datum list, and what makes one `switch` section carry several labels.
    | POr of Pattern list * Range
    /// Every one of these has to match the same value. Each may bind, and no
    /// two may bind the same name.
    ///
    /// `(and name p)` is how a value is bound and taken apart at once, and a
    /// conjunction of `(:view ...)`s is how several views are tried against one
    /// value — the tests become one `&&` chain, so a later one is not run when
    /// an earlier one fails.
    | PAnd of Pattern list * Range
    /// `(label p)` as an argument of a constructor pattern, where `label` also
    /// names a pattern form: `or`, `and` or a pattern macro. The parser cannot
    /// know if the constructor is a record type, so it keeps both readings.
    /// The first pattern is `p`, the pattern of the field `label`. The second
    /// is the whole form read as a pattern, or the error that reading gave.
    /// `checkPattern` takes the field for a record type and the second
    /// reading for anything else.
    | PFieldOr of string * Pattern * Result<Pattern, string> * Range
    /// `(:at-least lo)`, `(:at-most hi)`, `(:between lo hi)`,
    /// `(:greater-than lo)` and `(:less-than hi)`: the value compared with
    /// bounds that are number or char literals. Each pair is a C# relational
    /// operator (`>=`, `<=`, `>` or `<`) and its bound, and all of them must
    /// hold. `:between` is `>=` and `<=`, so both of its ends are inclusive.
    | PCompare of (string * Pattern) list * Range

and Expr =
    | EInt of string * Range
    | EString of string * Range
    /// A Unicode scalar value. See `Lexer.CharLit`.
    | EChar of int * Range
    /// `#t` and `#f`, which are literals rather than names.
    ///
    /// They used to be the prelude bindings `true` and `false`, which put a
    /// boolean in the environment where a local could reach it: binding `true`
    /// redefined the literal, `and`, `or`, `not` and a loop's termination test,
    /// all of which are written in terms of it.
    | EBool of bool * Range
    /// A name the *compiler* wrote, which resolves where it was written rather
    /// than where it lands.
    ///
    /// A desugaring calls things by name — a loop calls `iterable-next`, string
    /// interpolation calls `displayed`, a record's synthesised equality calls `=` —
    /// and those names went into the user's scope to be looked up like any
    /// other. Nothing a program binds can reach one of these.
    ///
    /// Only the compiler and the macro expander construct it. It is a leaf in
    /// every structural pass: not renamed, and not a free variable, because it
    /// does not refer to anything the surrounding code can bind.
    | EResolved of string * Range
    | EQuotedSymbol of string * Range
    | EKeyword of string * Range
    | EIdent of string * Range
    | ETuple of Expr list * Range
    | EApp of Expr * Expr list * Range
    | ECast of FType * Expr * Range
    /// `(dyn ->str 42)` — packs a value into a trait box, erasing its concrete
    /// type. Trait name is required and packing is always explicit: no implicit
    /// boxing occurs.
    ///
    /// Associated types are NOT specified here; they are inferred from the
    /// implementation selected by the value. If the receiving annotation pins
    /// them differently, a standard type error occurs.
    | EDynPack of string * Expr * Range
    // ELet (name, isFun, args, typeAnn, value, restOfScope, range)
    //
    // `args` is empty unless `isFun`, in which case the binding is a local
    // `defun` and takes the same argument grammar a top-level one does.
    // `typeAnn` is whatever the source wrote after a colon: the value's own
    // type for a `def`, and the *return* type for a `defun`.
    | ELet of string * bool * DefunArg list * FType option * Expr * Expr * Range
    /// A binding that is deliberately *not* generalized (used for associated-type projections).
    | ELetMono of string * Expr * Expr * Range
    // ELetRec (bindings, restOfScope, range)
    // binding tuple: (name, isFun, args, typeAnn, value), read as for `ELet`
    | ELetRec of (string * bool * DefunArg list * FType option * Expr) list * Expr * Range
    | ELetTuple of string list * Expr * Expr * Range
    | ELetMutable of string * FType option * Expr * Expr * Range
    | ESet of string * Expr * Range
    | EIf of Expr * Expr * Expr * Range
    /// `(when cond body...)`, and with the flag set, `(unless cond body...)`:
    /// a conditional with only one arm, evaluated for effect.
    | EWhen of Expr * Expr * bool * Range
    /// `(fun (a b) ...)`, and with `Suspending`, `(bjoroutine (a b) ...)`.
    | EFun of string list * Expr * Colour * Range
    /// Record and struct construction, treated as application.
    /// Handled by type inference rather than a dedicated AST node.
    | ERecordUpdate of string * (string * Expr) list * Range
    /// `(record-set! r (field value) ...)` — a write in place, to one or more
    /// `#:mutable` fields of the record `r` names.
    ///
    /// The target is a name rather than an expression for the same reason
    /// `ERecordUpdate`'s is: it is the shape that has been needed, and widening
    /// it later is a local change. Void, as every other write in the language
    /// is.
    | ERecordSet of string * (string * Expr) list * Range
    | EGetField of Expr * string * Range
    | EList of Expr list * Range
    | EVec of Expr list * Range
    /// `#[1 2 3]` — a .NET array, mutable and of a fixed length. The literal
    /// spelling of what `make-array` allocates.
    | EArray of Expr list * Range
    /// `,@xs` written as an element of a quoted list or vec: the *elements* of
    /// `xs` go where it stands, in order.
    ///
    /// Not a general expression. `desugarQuotedList` is the only producer, and
    /// the literal branches of `InferExpr` the only consumer: a splice has a
    /// meaning only relative to the literal that encloses it, so one reaching
    /// inference anywhere else is a program that wrote `,@` where no literal
    /// could take it. That is a diagnostic, not a crash — but it is also why
    /// this node never survives type checking and has no typed counterpart.
    | ESplice of Expr * Range
    | EMatch of Expr * (Pattern * Expr option * Expr) list * Range
    | ETryFinally of Expr * Expr * Range
    /// `(try body... #:catch (E1 E2 ...))`: run the body, and catch specific .NET exception types.
    | ETryCatch of Expr * string list * Range
    /// `(please-hoist-i-promise-i-am-not-naughty expr)`: `expr` is evaluated
    /// the first time the form is reached, and that value is the form's value
    /// from then on. The writer promises that `expr` has no effects worth
    /// repeating and does not depend on dynamic context; everything else that
    /// makes this sound is checked by `HoistCheck`.
    | EHoist of Expr * Range
    /// `(seq body...)`: a lazy sequence evaluated one `yield` at a time.
    | ESeq of Expr * Range
    /// `(bjo (f x y))` and the three `spawn` forms: start a fiber. Operands are
    /// evaluated in the parent. `SpawnKind` says what the enclosing scope does
    /// about the fiber afterwards, and it is the only difference between them.
    | EBjo of Expr * SpawnKind * Range
    /// `(task->event (fetch url))` — the *event* of making an async .NET call.
    /// The task is started when the event is synced and cancelled if its branch loses.
    | ETaskEvent of Expr * Range
    /// `(yield v)`: hand `v` to the enclosing `seq`'s consumer.
    | EYield of Expr * Range
    /// `(yield-from s)`: hand over every element of `s` in turn.
    | EYieldFrom of Expr * Range
    /// `(with-return ret body ...)` — a named early-exit block.
    ///
    /// The name is required and there is no implicit `return`: `:return`
    /// already means `pure` in `(do ...)` notation, and a second meaning for
    /// that word would be a trap. `ret` is bound in the *ordinary value
    /// namespace*, so shadowing, unbound-name errors and nested blocks all
    /// follow the scope rules that already exist rather than new ones.
    | EWithReturn of string * Expr * Range
    /// One clause of a `(def pattern scrutinee ...)` or `(def* clause ...)`:
    /// the binding pattern, its scrutinee, what the form produces when the
    /// pattern does not match, and **the rest of the body it was written in**.
    ///
    /// The sequel is what makes this a binding form: what the binder binds
    /// scopes over what follows it exactly as a plain `def`'s name does, and
    /// `parseBody` is what hands it that sequel. On a match the sequel is the
    /// value of the form; on a failure the failure part is, and nothing jumps
    /// anywhere — a body that means to leave an enclosing block writes the
    /// `(ret ...)` that leaves it.
    ///
    /// A `def*` is parsed as one of these per clause, nested in source order,
    /// which is what gives it short-circuiting and sequential scope.
    ///
    /// What the binder binds is in scope in the sequel and nowhere else; what
    /// an arm binds is in scope in that arm's body and nowhere else.
    | EDefMatch of Pattern * Expr * DefFailure * Expr * Range

/// What a `def` clause produces when its pattern does not match.
and DefFailure =
    /// Nothing was written, so there is no failure path: the pattern has to
    /// match every value, and `Exhaustiveness` refuses it where it does not.
    | FailNone
    /// `(def pattern scrutinee :propagate)` — every case the pattern leaves out
    /// is rebuilt at the body's type. Which cases those are, and whether the
    /// body can hold them, `InferExpr` decides once the scrutinee has a type.
    | FailPropagate
    /// `(def pattern scrutinee :leave-with value)`. What the binder would have
    /// bound is not in scope in it, so carrying a payload out of the failure
    /// takes `:leave`.
    | FailLeaveWith of Expr
    /// `(def pattern scrutinee :leave arm ...)`. The arms match the clause's
    /// own scrutinee, so between them they have to cover the scrutinee's type
    /// minus the clause pattern.
    | FailLeave of (Pattern * Expr) list
    /// `(def pattern scrutinee :default value)`, which the parser writes as
    /// `(def x (begin (def pattern scrutinee <this>) x))`, x being the
    /// pattern's one binder. So it leaves like `FailLeaveWith`, and the form it
    /// leaves is the one that gives x its value. Kept apart for the reports.
    | FailDefault of Expr

and DefunArg =
    /// A positional parameter, with the type `(: name type)` gave it if it was
    /// written with one.
    | MandatoryArg of string * FType option
    | KeywordArg of string * Expr              // (#:keyword defaultValue)
    | RestArg of string                        // #:rest name

/// The positional parameters of an argument list, in order.
///
/// Keyword and rest parameters are a calling convention rather than a name the
/// body binds positionally, so callers that want "the parameters" in the plain
/// sense want exactly these. Several of them also compare the count back
/// against the whole list to find out whether anything was left out.
let mandatoryNames (args: DefunArg list) : string list =
    args
    |> List.choose (function
        | MandatoryArg(n, _) -> Some n
        | _ -> None)

/// Every parameter name, in the order a call's arguments are laid out:
/// mandatory, then keyword, then rest.
let allArgNames (args: DefunArg list) : string list =
    let pick f = args |> List.choose f

    pick (function MandatoryArg(n, _) -> Some n | _ -> None)
    @ pick (function KeywordArg(n, _) -> Some n | _ -> None)
    @ pick (function RestArg n -> Some n | _ -> None)

/// Where an import resolves from. A quoted string is relative to the importing
/// file; a list of symbols anchors to the installation.
type ImportPath =
    | RelativePath of string
    | ModulePath of string list

/// What an import does to the names it brings in.
///
/// Modifiers compose by nesting, and are read inside-out:
/// `(prefix (except (std strings) trim) "s/")` drops `trim` and then prefixes
/// what is left.
type ImportModifier =
    /// Defs, macros and types; a type brings its constructors. Traits and
    /// impls always arrive. A type left out loses its bare name only: an
    /// imported signature and a published body name a type by key.
    | Only of string list
    | Except of string list
    /// Everything but impls: defs, macros, types, constructors, traits and
    /// trait methods.
    | Prefix of string
    | Postfix of string
    /// Defs and macros.
    | PrefixDefs of string
    | PostfixDefs of string
    /// Types, constructors and traits, including their methods.
    | PrefixTypes of string
    | PostfixTypes of string
    /// Defs and macros. Renaming a type or an individual trait method is an
    /// error: see `prefix-types`.
    | Rename of (string * string) list

type ImportSpec = { Path: ImportPath; Modifiers: ImportModifier list }

/// What kind of thing a visible name is a second spelling of.
///
/// Types, traits and values are three namespaces, and each has a table of
/// spellings (`TypeSpellings`, `TraitSpellings`, `ImportAliases`): an
/// imported union case may have the name of an imported type or trait. The
/// values' consumers consult different registries once they get there — and
/// only a def keeps its visible spelling, because only a def is *bound* under
/// it.
type AliasKind =
    | AliasDef
    | AliasMacro
    | AliasType
    | AliasConstructor
    | AliasTrait
    /// A method of a trait. A value, so it is in the table of values.
    | AliasMethod

/// Where a visible name really comes from.
///
/// `OriginModule` is `""` for "wherever this declaration is" — the enclosing
/// module for an import, the compiling module for an alias, and no module at
/// all for a compiler builtin. Whoever resolves it fills that in, because only
/// they know which of the three it is.
type ImportAlias =
    { OriginModule: string
      OriginalName: string
      Kind: AliasKind
      /// The origin is a `defun`, so its member is a method rather than a field
      /// holding a function. False when not known, which is always safe.
      IsMethod: bool
      /// The origin is a `def/mutable`, so its member is a field `set!` can
      /// write. Only a REPL entry may write it from another module (see
      /// `TypeEnv.compilingReplEntry`). False when not known.
      IsMutable: bool }

/// An import with nothing done to it, which is what most of them are.
let plainImport (path: ImportPath) = { Path = path; Modifiers = [] }

/// One clause of `(import/extern ...)`: a .NET member bound as an ordinary
/// Bjolang function.
///
/// The member may be static or an instance one, and which it is comes from
/// reflection rather than from the clause: an instance member's receiver is
/// simply the alias's first argument. So `(: System.IO.StreamReader.ReadLineAsync
/// (-> StreamReader string) #:async)` is called as `(read-line r)`, and every
/// keyword below applies to it exactly as it does to a static import.
///
/// `ExplicitType` is optional. Given, it is enforced — the resolved overload
/// has to unify with it, which is how a call site says *which* `WriteLine` it
/// means. Omitted, the overload is chosen from the argument types at each call.
/// What an import says its call can raise, for the check of which functions
/// can raise a condition (`Defects`).
///
/// - `Undeclared`: nothing is said. The call adds nothing to a set, and a
///   function that reaches it cannot promise to raise nothing.
/// - `NoRaise` (`#:no-raise`): the call raises no condition.
/// - `Raises` (`#:raises (T ...)`): the call can raise these types, by their
///   .NET names. Each counts as a condition at the call, whatever its kind.
///
/// A promise of the programmer: the compiler does not check it against the
/// member.
type RaisesDecl =
    | Undeclared
    | NoRaise
    | Raises of string list

type ExternImportSpec =
    { Alias: string
      /// The fully qualified target, e.g. `System.Console.WriteLine`.
      ClrTarget: string
      ExplicitType: FType option
      /// Exception types named by `#:exceptions`. Non-empty makes the call
      /// return a `(Result System.Exception ...)`; anything not listed here
      /// keeps propagating.
      Exceptions: string list
      /// What the member says it can raise.
      Raises: RaisesDecl
      /// `#:async`: the target returns a task, calling it is a yield point, and
      /// the Bjolang type of the call is the task's *result*. §7.2.
      IsAsync: bool
      /// `#:uncancellable`: do not thread the ambient token. Required when the
      /// method has no `CancellationToken` overload to thread it into.
      Uncancellable: bool
      /// `#:cancellable`: thread the ambient token into a non-`#:async` import,
      /// whose `CancellationToken` parameter is not optional. §7.6.
      Cancellable: bool
      /// `#:blocking`: calling this parks the thread it runs on.
      ///
      /// Nothing is emitted differently. It is a claim the blocking lint reads:
      /// a bjoroutine that reaches one of these does not suspend when it waits,
      /// it holds a pool thread for the duration, and the scheduler has one
      /// fewer. Declared rather than guessed because only the importer knows —
      /// a .NET method's signature says nothing about whether it waits.
      IsBlocking: bool
      /// `#:uses-type`: the target acts on its type arguments, as one that
      /// tests `typeof(T)` does. A call that leaves one undecided is an error.
      UsesType: bool
      /// `#:copy`: the target answers a span, and the alias answers a new
      /// array with a copy of its elements.
      IsCopy: bool
      /// `#:get`: the target is a property or field, and the alias reads it.
      IsGet: bool
      /// `#:set`: the target is a property or field, and the alias writes it.
      IsSet: bool
      /// `#:event`: the target is an event, and the alias adds a handler to
      /// it, and answers the handler.
      IsEvent: bool
      /// `#:event-remove`: the target is an event, and the alias removes a
      /// handler that a `#:event` alias answered.
      IsEventRemove: bool
      Range: Range }

/// One clause of `(import/class ...)`: a .NET class, its name, and its
/// constructor.
type ClassImportSpec =
    { Alias: string
      /// The alias's own type parameters, written applied — `(Set %a)`.
      ///
      /// A .NET generic type is a type *constructor*, so the alias for one has
      /// to be applied before it is a type, and the names are needed to say in
      /// which order. Empty for an ordinary class, which is the common case and
      /// is written bare.
      TypeParams: string list
      ClrClass: string
      ConstructorType: FType option
      Exceptions: string list
      /// `#:defect`: the class is an exception type that is a mistake in the
      /// program. See `Defects`.
      IsDefect: bool
      /// What the constructor says it can raise.
      Raises: RaisesDecl
      Range: Range }

/// A trait constraint written in a `(where ...)`: of a trait *member* inside a
/// `def/trait`, of a function's signature, or of an implementation. The
/// trait, the constrained variable, and the associated types of that trait
/// pinned by keyword —
/// `(: into! (-> %c %s void) (where (Iterable %s #:elem %added #:cursor %k)))`.
/// A member pins every associated type; a function and an implementation pin
/// those they name. An implementation's pin is written over its own type
/// variables, and an associated type it pins is no type parameter of its
/// class: `(Iterable %b #:elem (assoc Iterable elem %a))` makes the two
/// element types one.
type MemberConstraint =
    { MCTrait: string
      MCVar: string
      MCPins: (string * FType) list
      MCRange: Range }

/// An entry of the unit table, as written. Each carries its own source, which
/// is what a module's metadata publishes.
type UnitDecl =
    /// Name, base unit, carrier.
    | UDimension of string * string * string option
    /// Name, definition as a unit expression.
    | UUnit of string * string
    /// Name, value as a unit expression with no units.
    | UPrefix of string * string

type Decl =
    | DSignature of string * FType * MemberConstraint list * Range
    | DImport of ImportSpec list * Range
    /// `(:alias new-name existing-name)`. A second spelling of a binding or
    /// macro already in scope, sharing its scheme, its keyword and rest
    /// metadata, and its mutability.
    | DAlias of string * string * Range
    | DExport of string list * Range
    // Re-exports bindings this module imported from elsewhere. Unlike `export`,
    // the names are not required to have a signature in this module — they
    // already have one where they were defined.
    | DReExport of string list * Range
    | DModule of string * Decl list * Range
    | DDef of string * Expr * Range
    | DDefTuple of string list * Expr * Range
    /// `(def pattern scrutinee)` at the top level, and each clause of a
    /// top-level `def*`.
    ///
    /// The pattern has to match every value of the scrutinee's type, which
    /// `Exhaustiveness` says: a failure part produces the value of the body the
    /// form stands in, and the top level is a declaration list rather than a
    /// body. Every binder becomes a definition of its own, so the scrutinee is
    /// evaluated once and destructured once.
    | DDefPattern of Pattern * Expr * Range
    | DDefMutable of string * Expr * Range
    /// `(defun (name args...) body)`, and with `Suspending`, `defbjo`.
    | DDefun of string * DefunArg list * Expr * Colour * Range
    /// `(defbjouble (name args...) (#:sync body) (#:bjo body))`.
    ///
    /// One name, one signature, two hand-written bodies — the `#:sync` one and
    /// the `#:bjo` one, in that order however they were written. The *only*
    /// place two bodies are written by hand, and the reason is specific: the
    /// two halves call different .NET methods, and no inference derives that.
    ///
    /// Not desugared into two `DDefun`s by the parser, because the second one
    /// would need a signature and the signature is a separate form the parser
    /// has not seen yet. `checkDecl` does the split, where `sigs` is in scope.
    | DDefDouble of string * DefunArg list * Expr * Expr * Range
    | DType of TypeDef list * Range
    | DTypeRec of TypeDef list * Range
    /// A `def/grammar`: the rules a quoted literal of its types is read by.
    /// The types themselves arrive as a `DTypeRec` before it. See `Grammar`.
    | DGrammar of Grammar * Range
    // DTrait (Name, ImplementorVar, HoleArity, AssociatedTypes, Signatures, Defaults, ClrConstraint, Superclasses, Range)
    //
    // `HoleArity` is how many arguments the implementor was written applied to.
    // `(def/trait (Show %c) ...)` gives 0 and means an interface trait;
    // `(def/trait (Monad (%m %a)) ...)` gives 1 and means an inline-only one.
    //
    // `Defaults` are `DDefun`s written in the trait itself, standing in for the
    // method of that name in any impl that does not write one. They are kept
    // untyped and *unchecked* here: a default is checked once per impl, against
    // that impl's instantiation of the signature, which is what lets one body
    // mean something different at each implementor.
    //
    // `ClrConstraint` is the .NET interface the trait stands for, if it was
    // written with `(#:clr-constraint (Iface %a))`: the interface name, the
    // arguments it was applied to, and each method's `#:clr-member` binding.
    // Unresolved here — neither the interface nor its members are looked up
    // until inference, where the diagnostic can say where they were written.
    //
    // The member bindings ride here rather than in `Signatures` so that the
    // signature list keeps its shape, and with it every site that reads a
    // trait's method names.
    //
    // Each signature carries the member's own `(where ...)` constraints —
    // empty for the ordinary member — see `MemberConstraint`.
    //
    // `Superclasses` is the trait's own `(where ...)`: the traits every
    // implementor of this one also implements, `(where (Eq %a))` for `Ord`.
    | DTrait of string * string * int * string list * (string * FType * MemberConstraint list) list * Decl list * (string * FType list * (string * string) list) option * MemberConstraint list * Range
    /// A binding an imported module publishes: the name it is visible under
    /// here, where it actually lives, its type and its constraints.
    ///
    /// The visible name differs from the origin's when the import carried a
    /// modifier; the origin's *module* differs from the declaring one when the
    /// module publishing it was only a facade for it. Everything keyed
    /// internally — the `Module::name` qualified binding, the reference codegen
    /// emits — uses the origin; the visible name is only a spelling.
    /// DExtern (VisibleName, Origin, Type, Constraints, Range)
    | DExtern of string * ImportAlias * FType * MemberConstraint list * Range

    /// A spelling an import modifier produced for something that is not a
    /// binding: a type, a constructor, a trait or one of its methods.
    ///
    /// A def carries its own second name on its `DExtern`, because it is bound
    /// under it. These are not bound under anything — the declaration that
    /// introduces them keeps the name every registry is keyed on — so the
    /// spelling has to travel as a declaration of its own and is resolved away
    /// before any of those registries is consulted.
    /// DImportAlias (VisibleName, OriginalName, Kind, Range)
    | DImportAlias of string * string * AliasKind * Range
    /// `(import/extern (alias (: Clr.Target type #:exceptions (E ...))) ...)`
    | DImportExtern of ExternImportSpec list * Range
    /// `(import/class (Alias (: Clr.Class type #:exceptions (E ...))) ...)`
    | DImportClass of ClassImportSpec list * Range

    // One inline-trait method body, read back out of a compiled module's
    // metadata. It is the *untyped* expression: re-inferring it at the splice is
    // what gives it a type its trait signature cannot express.
    // DInlineImpl (TraitName, MethodName, ImplKey, OriginModule, Params, Body, Qualification, Range)
    //
    // The body is read when something first splices it: a module imports
    // hundreds of templates and uses a few (see `Pipeline.inlineImplDecl`).
    | DInlineImpl of string * string * string * string * string list * Lazy<Expr> * (string * string) list * Range

    /// Records that a name defined in this module is a macro.
    ///
    /// `def/macro` also produces a `DSignature` and a `DDefun` — a transformer
    /// is an ordinary function, and this says only that the compiler should run
    /// it at parse time rather than let anyone call it. It carries no body for
    /// the same reason: the body is the `DDefun`'s.
    ///
    /// It does not survive type checking. What survives is the macro list in
    /// the assembly's metadata, which is what an importing compilation reads.
    | DMacro of string * Range

    /// The same, for a name that heads a *pattern* rather than a form.
    ///
    /// A second declaration rather than a flag on `DMacro` because the two
    /// tables are separate: a name may be an ordinary function in expression
    /// position and a pattern macro in pattern position.
    | DPatternMacro of string * Range

    // `(def/loop-clause (name form inject compare) body...)`: a macro for the
    // sequence of a loop's `:for`. Called with the whole `(:for pat (name ...))`
    // clause, it answers loop clauses. A table of its own, as for patterns.
    | DClauseMacro of string * Range

    // `(def/acc-clause (name form inject compare) body...)`: a macro for the
    // collector of a loop's `:acc`. Called with the whole `(:acc [acc] (name
    // ...) [#:when cond])` clause, it returns loop clauses, which go where the
    // `:acc` was. A table of its own: a name may be a clause macro and an
    // collector macro, and neither is asked in the other's position.
    | DAccMacro of string * Range

    /// `(def/dimension ...)`, `(def/unit ...)`, `(def/prefix ...)`: an entry
    /// of the unit table. See Docs/Units.org.
    | DUnitDecl of UnitDecl * Range

    // `(def/hash-extend (name form inject compare) body...)`, registered as
    // `#name(...)`. The name is the bare one; the transformer `defun` beside it
    // is spelled `#name`, which no source identifier can be.
    | DHashMacro of string * Range

    /// Records that a name is to be given no suspending copy: `(: name (-> ...) #:sync)`.
    ///
    /// `#:sync` prevents the generation of an async counterpart for a function.
    /// This is used when an async copy would be forced to park (e.g., when 
    /// synchronous callbacks are stored in data structures).
    ///
    /// Like `DMacro`, it is carried as its own declaration since it provides
    /// metadata about a name. It does not survive type checking.
    | DSyncOnly of string * Range

    /// Records that a function's body is not published for inlining:
    /// `(: name type #:no-inline)`. For a function whose call
    /// is cheaper than its inlined body, such as `vec-map`, whose .NET version
    /// copies the vec's arrays at their exact size, or a rare path that would
    /// make the frame of a hot caller larger. Its C# method is marked
    /// `NoInlining` too (see `TraitRegistry.NotInlined`).
    ///
    /// Carried as its own declaration, as `DSyncOnly` is. It does not survive
    /// type checking.
    | DNoInline of string * Range
    /// `(: name type #:inline)`, on a `defun`, `defbjo` or `defbjouble`.
    /// The function is copied at its plain calls, which nothing else is: an
    /// ordinary function is copied by itself only where it is given a known
    /// function, and a bjoroutine not at all. See `TraitInline`.
    ///
    /// Carried as `DNoInline` is.
    | DInline of string * Range
    /// `(: name type #:non-blocking)`. A call of the function does not park
    /// the thread that it runs on.
    ///
    /// - A promise of the programmer. The compiler does not check it.
    /// - The lint of a call that parks does not go into the function, here
    ///   or in a module that imports it.
    ///
    /// Carried as `DNoInline` is.
    | DNonBlocking of string * Range
    /// `(: name type #:elsewhere param)`: name, parameter, range. The
    /// function runs the function that it is given as `param` on a thread
    /// that runs no fibers.
    ///
    /// - A promise of the programmer. The compiler does not check it.
    /// - The lint of a call that parks does not go into a lambda given as
    ///   that parameter, here or in a module that imports the function.
    ///
    /// Carried as `DNoInline` is.
    | DElsewhere of string * string * Range
    /// `(:deprecated name "what to use instead")`. A use of the binding warns,
    /// here and in a module that imports it, and the warning says what to
    /// write in its place. Published with the binding.
    | DDeprecated of string * string * Range

    // DImpl (TraitName, TargetType, AssociatedTypeBindings, Constraints, Methods, Range)
    //
    // The constraints are the impl's `(where (Trait %v) ...)`, spelled exactly
    // as a signature's are: this impl holds only where those do.
    // DImpl (TraitName, TargetType, AssocBindings, WhereClause, MethodWheres, Methods, Range)
    //
    // `MethodWheres` is the impl-side spelling of a member-level `(where ...)`:
    // an impl that writes a constrained member by hand repeats the clause as
    // `(: name (where ...))` beside its `defun`, and is refused if it does not.
    // The trait's own clause stays the authority for what is checked; the
    // repetition is for the reader and for the diagnostic.
    | DImpl of string * FType * (string * FType) list * MemberConstraint list * (string * MemberConstraint list) list * Decl list * Range

    // A declaration-only implementation: it records that the target type
    // implements the trait, and what its associated types are, without carrying
    // any method bodies. This is what a compiled module's metadata exports —
    // the methods themselves already live in that assembly.
    // DImplExtern (TraitName, TargetType, AssociatedTypeBindings, Constraints, Range)
    | DImplExtern of string * FType * (string * FType) list * MemberConstraint list * Range

    // `(impl (Eq Banana) #:via int)`: the implementation for a newtype is the
    // one for the type it wraps, or for another type with its representation.
    // `IsExtern` for one read back from metadata, which is checked the same
    // and belongs to the module that wrote it.
    // DImplVia (TraitName, TargetType, ViaType, IsExtern, Range)
    | DImplVia of string * FType * FType * bool * Range

    // An implementation read back from a module the compilation links and
    // does not import: a `DImplExtern` or an extern `DImplVia`. Checked as that
    // declaration is, and dropped when it names a trait or a type the
    // compilation does not know, as nothing in it can then call it.
    | DLinked of Decl

    // An implementation the compiler writes for a type of the module: the
    // `Written` one of `TypeSyntax.withWrittenImpls`. Its traits are named by
    // key, and it is left out when the module writes an implementation of the
    // trait at the type's head itself (`CheckDecl.checkDeclGroup`).
    | DDerived of Decl

/// Gets the source code location (Range) of a declaration.
///
/// This provides a fallback location for error reporting, ensuring that any
/// error during declaration processing can point to the declaration itself.
let rec declRange (decl: Decl) : Range =
    match decl with
    | DLinked inner
    | DDerived inner -> declRange inner
    | DDef(_, _, r) | DDefun(_, _, _, _, r) | DDefDouble(_, _, _, _, r) | DDefTuple(_, _, r) | DDefPattern(_, _, r)
    | DDefMutable(_, _, r)
    | DSignature(_, _, _, r) | DType(_, r) | DTypeRec(_, r) | DGrammar(_, r) | DTrait(_, _, _, _, _, _, _, _, r) | DImpl(_, _, _, _, _, _, r)
    | DImplExtern(_, _, _, _, r) | DImplVia(_, _, _, _, r) | DInlineImpl(_, _, _, _, _, _, _, r)
    | DModule(_, _, r) | DImport(_, r) | DAlias(_, _, r) | DExport(_, r) | DReExport(_, r)
    | DExtern(_, _, _, _, r) | DImportAlias(_, _, _, r)
    | DImportExtern(_, r) | DImportClass(_, r) | DMacro(_, r) | DPatternMacro(_, r) | DClauseMacro(_, r) | DAccMacro(_, r) | DHashMacro(_, r)
    | DUnitDecl(_, r)
    | DSyncOnly(_, r) -> r
    | DNoInline(_, r) -> r
    | DInline(_, r) -> r
    | DNonBlocking(_, r) -> r
    | DElsewhere(_, _, r) -> r
    | DDeprecated(_, _, r) -> r

// ---------------------------------------------------------------------------
// Macro expansion
// ---------------------------------------------------------------------------

/// What a macro expansion hands back.
///
/// `Resolve` runs on the *parsed* result rather than on the form, because the
/// first of the three renaming rules is "if the name is bound in the current
/// scope, use that binding" — and which names an expansion binds is not known
/// until it has been parsed. `AlphaRename.freeNames` answers it exactly, so
/// resolution is a post-pass and the parser needs no scope of its own.
///
/// The `Set<string>` is what to count as already bound. It is empty in
/// expression and body position, where the binders an expansion introduced are
/// inside the expression `freeNames` walks. In declaration position there is no
/// enclosing expression to be inside, so the group's own binders are passed in:
/// see `boundNames`.
type Expansion =
    { Form: SExpr
      Resolve: Set<string> -> Expr -> Expr }

/// The parser's entry points, handed to a desugarer that lives below it.
///
/// F# compiles files in order, so `LoopDesugar` cannot call `Parser.parseExpr`
/// by name. `Parser` builds this record inside the `parseExpr` group and passes
/// it down, which is the same knot-breaking `desugarSyntaxQuote` already does
/// with its `parseExprFn` parameter.
type ParseFns =
    { Expr: SExpr -> Expr
      Pattern: SExpr -> Pattern
      /// A sequence of forms where a definition scopes over the forms after
      /// it, as in a `let` body. The range is for a body with no forms.
      Body: SExpr list -> Range -> Expr }

/// The range of a type as the source writes it.
let ftypeRange (t: FType) : Range =
    match t with
    | TName(_, r)
    | TApp(_, _, r)
    | TArrow(_, _, _, _, _, r) -> r

/// A pattern's own range.
let patternRange (p: Pattern) : Range =
    match p with
    | PWildcard r
    | PIdent(_, r)
    | PInt(_, r)
    | PString(_, r)
    | PChar(_, r)
    | PBool(_, r)
    | PKeyword(_, r)
    | PQuotedSymbol(_, r)
    | PList(_, _, r)
    | PVec(_, _, r)
    | PArray(_, _, r)
    | PTuple(_, r)
    | PConstruct(_, _, r)
    | PTypeTest(_, _, r)
    | PView(_, _, r)
    | POr(_, r)
    | PAnd(_, r)
    | PFieldOr(_, _, _, r)
    | PCompare(_, r) -> r

/// The readings of a `PFieldOr`: the field's pattern, and the other one if
/// it could be read.
let fieldOrReadings (field: Pattern) (other: Result<Pattern, string>) : Pattern list =
    match other with
    | Ok p -> [ field; p ]
    | Error _ -> [ field ]

/// An expression's own range.
let exprRange (e: Expr) : Range =
    match e with
    | EInt(_, r)
    | EString(_, r)
    | EChar(_, r)
    | EBool(_, r)
    | EResolved(_, r)
    | EQuotedSymbol(_, r)
    | EKeyword(_, r)
    | EIdent(_, r)
    | ETuple(_, r)
    | EApp(_, _, r)
    | ECast(_, _, r)
    | EDynPack(_, _, r)
    | ELet(_, _, _, _, _, _, r)
    | ELetMono(_, _, _, r)
    | ELetRec(_, _, r)
    | ELetTuple(_, _, _, r)
    | ELetMutable(_, _, _, _, r)
    | ESet(_, _, r)
    | EIf(_, _, _, r)
    | EWhen(_, _, _, r)
    | EFun(_, _, _, r)
    | ERecordUpdate(_, _, r)
    | ERecordSet(_, _, r)
    | EGetField(_, _, r)
    | EList(_, r)
    | EVec(_, r)
    | EArray(_, r)
    | ESplice(_, r)
    | EMatch(_, _, r)
    | ETryFinally(_, _, r)
    | ETryCatch(_, _, r)
    | EHoist(_, r)
    | ESeq(_, r)
    | EBjo(_, _, r)
    | ETaskEvent(_, r)
    | EYield(_, r)
    | EYieldFrom(_, r)
    | EWithReturn(_, _, r)
    | EDefMatch(_, _, _, _, r) -> r

/// The expression that gives a body its value: the last form of the body.
///
/// A body is a chain of bindings, each with the rest of the body as its scope.
/// The range of the chain is the range of the whole body.
let rec resultExpr (body: Expr) : Expr =
    match body with
    | ELet(_, _, _, _, _, rest, _)
    | ELetMono(_, _, rest, _)
    | ELetRec(_, rest, _)
    | ELetTuple(_, _, rest, _)
    | ELetMutable(_, _, _, rest, _) -> resultExpr rest
    | other -> other

/// Every name a pattern binds.
let rec patternBinders (pat: Pattern) : string list =
    match pat with
    | PWildcard _
    | PInt _
    | PString _
    | PChar _
    | PBool _
    | PKeyword _
    | PQuotedSymbol _
    | PCompare _ -> []
    | PIdent(n, _) -> [ n ]
    | PTypeTest(_, binder, _) -> Option.toList binder
    | PList(items, tailOpt, _)
    | PVec(items, tailOpt, _)
    | PArray(items, tailOpt, _) ->
        (items |> List.collect patternBinders)
        @ (tailOpt |> Option.map patternBinders |> Option.defaultValue [])
    | PTuple(items, _) -> items |> List.collect patternBinders
    | PConstruct(_, args, _) -> args |> List.collect patternBinders
    | POr(alts, _) -> alts |> List.collect patternBinders
    | PAnd(alts, _) -> alts |> List.collect patternBinders
    // A view binds what its inner pattern binds. The step is an expression and
    // binds nothing.
    | PView(_, inner, _) -> patternBinders inner
    // Only one reading is used, so a name either one binds is bound once.
    | PFieldOr(_, field, other, _) ->
        fieldOrReadings field other |> List.collect patternBinders |> List.distinct

/// The names a pattern binds, once for each place that binds it. An `or`
/// pattern counts a name once, because only one of its alternatives matches.
let rec patternBinderSites (p: Pattern) : string list =
    match p with
    | POr(alts, _) -> alts |> List.collect patternBinderSites |> List.distinct
    | PList(items, tailOpt, _)
    | PVec(items, tailOpt, _)
    | PArray(items, tailOpt, _) ->
        (items |> List.collect patternBinderSites)
        @ (tailOpt |> Option.map patternBinderSites |> Option.defaultValue [])
    | PTuple(items, _)
    | PConstruct(_, items, _)
    | PAnd(items, _) -> items |> List.collect patternBinderSites
    | PView(_, inner, _) -> patternBinderSites inner
    // Each reading was checked on its own when it was read, and only one is
    // used, as for `or`.
    | PFieldOr(_, field, other, _) ->
        fieldOrReadings field other |> List.collect patternBinderSites |> List.distinct
    | other -> patternBinders other

/// Refuses a parameter list or a pattern that binds one name twice. The second
/// binding would silently take the first one's place, or reach C# as two
/// locals of the same name.
let refuseRepeatedNames (what: string) (names: string list) (at: Range) =
    match names |> List.filter ((<>) "_") |> List.countBy id |> List.filter (fun (_, n) -> n > 1) with
    | [] -> ()
    | (name, _) :: _ ->
        failwithf
            $"Syntax error at %s{Lexer.formatPos at}: '%s{name}' is bound twice in this %s{what}. Each name may be bound once; give the second another name."

/// Every view step a pattern holds, outermost first.
///
/// The one place a pattern holds an expression, and the reason every traversal
/// over a `match` clause has two scopes to keep apart: these are evaluated
/// where the `match` is written, and everything else in the pattern is about
/// what the clause binds.
let rec patternSteps (pat: Pattern) : Expr list =
    match pat with
    | PWildcard _
    | PInt _
    | PString _
    | PChar _
    | PBool _
    | PKeyword _
    | PQuotedSymbol _
    | PIdent _
    | PTypeTest _
    | PCompare _ -> []
    | PList(items, tailOpt, _)
    | PVec(items, tailOpt, _)
    | PArray(items, tailOpt, _) ->
        (items |> List.collect patternSteps)
        @ (tailOpt |> Option.map patternSteps |> Option.defaultValue [])
    | PTuple(items, _) -> items |> List.collect patternSteps
    | PConstruct(_, args, _) -> args |> List.collect patternSteps
    | POr(alts, _) -> alts |> List.collect patternSteps
    | PAnd(alts, _) -> alts |> List.collect patternSteps
    | PView(step, inner, _) -> step :: patternSteps inner
    | PFieldOr(_, field, other, _) -> fieldOrReadings field other |> List.collect patternSteps

/// `f` applied to every view step in a pattern.
let rec mapPatternSteps (f: Expr -> Expr) (pat: Pattern) : Pattern =
    let go = mapPatternSteps f

    match pat with
    | PList(items, tailOpt, r) -> PList(List.map go items, Option.map go tailOpt, r)
    | PVec(items, tailOpt, r) -> PVec(List.map go items, Option.map go tailOpt, r)
    | PArray(items, tailOpt, r) -> PArray(List.map go items, Option.map go tailOpt, r)
    | PTuple(items, r) -> PTuple(List.map go items, r)
    | PConstruct(n, args, r) -> PConstruct(n, List.map go args, r)
    | POr(alts, r) -> POr(List.map go alts, r)
    | PAnd(alts, r) -> PAnd(List.map go alts, r)
    | PView(step, inner, r) -> PView(f step, go inner, r)
    | PFieldOr(label, field, other, r) -> PFieldOr(label, go field, Result.map go other, r)
    | leaf -> leaf

/// A `def` failure part rebuilt with `onExpr` over its expressions and
/// `onPattern` over its arm patterns.
let mapDefFailure (onExpr: Expr -> Expr) (onPattern: Pattern -> Pattern) (failure: DefFailure) : DefFailure =
    match failure with
    | FailNone -> FailNone
    | FailPropagate -> FailPropagate
    | FailLeaveWith value -> FailLeaveWith(onExpr value)
    | FailDefault value -> FailDefault(onExpr value)
    | FailLeave arms -> FailLeave(arms |> List.map (fun (pat, body) -> onPattern pat, onExpr body))

/// Every expression held directly inside `e`.
///
/// Exhaustive on purpose: this is used to refuse a loop name outside tail
/// position, and a case missed here would let one through to a much worse
/// diagnostic later.
let exprChildren (e: Expr) : Expr list =
    match e with
    | EInt _
    | EString _
    | EChar _
    | EBool _
    | EResolved _
    | EQuotedSymbol _
    | EKeyword _
    | EIdent _ -> []
    | ECast(_, x, _)
    | EDynPack(_, x, _)
    | EGetField(x, _, _)
    | ESeq(x, _)
    | EBjo(x, _, _)
    | ETaskEvent(x, _)
    | EYield(x, _)
    | EYieldFrom(x, _) -> [ x ]
    | ESet(_, x, _) -> [ x ]
    | ETuple(xs, _)
    | EList(xs, _)
    | EVec(xs, _)
    | EArray(xs, _) -> xs
    // The spliced expression is an ordinary expression in an ordinary
    // position: it is evaluated where the literal is written, and everything a
    // traversal wants to say about the literal's other elements it wants to say
    // about this one too.
    | ESplice(x, _) -> [ x ]
    | EApp(f, args, _) -> f :: args
    | ELet(_, _, _, _, v, b, _) -> [ v; b ]
    | ELetMono(_, v, b, _) -> [ v; b ]
    | ELetTuple(_, v, b, _) -> [ v; b ]
    | ELetMutable(_, _, v, b, _) -> [ v; b ]
    | ELetRec(bindings, b, _) -> (bindings |> List.map (fun (_, _, _, _, v) -> v)) @ [ b ]
    | EIf(c, t, f, _) -> [ c; t; f ]
    | EWhen(c, b, _, _) -> [ c; b ]
    | EFun(_, b, _, _) -> [ b ]
    | ERecordUpdate(_, fields, _)
    | ERecordSet(_, fields, _) -> fields |> List.map snd
    | ETryFinally(b, c, _) -> [ b; c ]
    | ETryCatch(b, _, _) -> [ b ]
    | EHoist(b, _) -> [ b ]
    | EMatch(target, clauses, _) ->
        target
        :: (clauses
            |> List.collect (fun (pat, guard, body) ->
                patternSteps pat @ (Option.toList guard) @ [ body ]))
    | EWithReturn(_, b, _) -> [ b ]
    | EDefMatch(binder, scrutinee, failure, sequel, _) ->
        patternSteps binder
        @ [ scrutinee; sequel ]
        @ (match failure with
           | FailNone
           | FailPropagate -> []
           | FailLeaveWith value
           | FailDefault value -> [ value ]
           | FailLeave arms -> arms |> List.collect (fun (pat, body) -> patternSteps pat @ [ body ]))

/// `e` with `f` applied to every expression held directly inside it: the
/// children `exprChildren` lists, and a local `defun`'s keyword defaults.
///
/// Wildcard-free for `exprChildren`'s reason: an `Expr` case added later and
/// missed here would keep whatever this pass is for out of it, silently.
let mapExprChildren (f: Expr -> Expr) (e: Expr) : Expr =
    let mapArg (a: DefunArg) =
        match a with
        | MandatoryArg _
        | RestArg _ -> a
        | KeywordArg(name, defaultExpr) -> KeywordArg(name, f defaultExpr)

    let pat = mapPatternSteps f

    match e with
    | EInt _
    | EString _
    | EChar _
    | EBool _
    | EResolved _
    | EQuotedSymbol _
    | EKeyword _
    | EIdent _ -> e
    | ECast(t, x, r) -> ECast(t, f x, r)
    | EDynPack(n, x, r) -> EDynPack(n, f x, r)
    | EGetField(x, n, r) -> EGetField(f x, n, r)
    | ESeq(x, r) -> ESeq(f x, r)
    | EBjo(x, k, r) -> EBjo(f x, k, r)
    | ETaskEvent(x, r) -> ETaskEvent(f x, r)
    | EYield(x, r) -> EYield(f x, r)
    | EYieldFrom(x, r) -> EYieldFrom(f x, r)
    | ESet(n, x, r) -> ESet(n, f x, r)
    | ETuple(xs, r) -> ETuple(List.map f xs, r)
    | EList(xs, r) -> EList(List.map f xs, r)
    | EVec(xs, r) -> EVec(List.map f xs, r)
    | EArray(xs, r) -> EArray(List.map f xs, r)
    | ESplice(x, r) -> ESplice(f x, r)
    | EApp(target, args, r) -> EApp(f target, List.map f args, r)
    | ELet(n, isFun, args, t, v, b, r) -> ELet(n, isFun, List.map mapArg args, t, f v, f b, r)
    | ELetMono(n, v, b, r) -> ELetMono(n, f v, f b, r)
    | ELetTuple(ns, v, b, r) -> ELetTuple(ns, f v, f b, r)
    | ELetMutable(n, t, v, b, r) -> ELetMutable(n, t, f v, f b, r)
    | ELetRec(bindings, b, r) ->
        ELetRec(bindings |> List.map (fun (n, isFun, args, t, v) -> n, isFun, List.map mapArg args, t, f v), f b, r)
    | EIf(c, t, e', r) -> EIf(f c, f t, f e', r)
    | EWhen(c, b, negated, r) -> EWhen(f c, f b, negated, r)
    | EFun(args, b, colour, r) -> EFun(args, f b, colour, r)
    | ERecordUpdate(n, fields, r) -> ERecordUpdate(n, fields |> List.map (fun (k, v) -> k, f v), r)
    | ERecordSet(n, fields, r) -> ERecordSet(n, fields |> List.map (fun (k, v) -> k, f v), r)
    | ETryFinally(b, c, r) -> ETryFinally(f b, f c, r)
    | ETryCatch(b, types, r) -> ETryCatch(f b, types, r)
    | EHoist(b, r) -> EHoist(f b, r)
    | EMatch(target, clauses, r) ->
        EMatch(f target, clauses |> List.map (fun (p, g, b) -> pat p, Option.map f g, f b), r)
    | EWithReturn(n, b, r) -> EWithReturn(n, f b, r)
    | EDefMatch(binder, scrutinee, failure, sequel, r) ->
        EDefMatch(pat binder, f scrutinee, mapDefFailure f pat failure, f sequel, r)

/// The name `(by-colour (#:sync ...) (#:bjo ...))` is parsed to, applied to
/// its two bodies. `ColourTwins.resolveByColour` replaces each such call with
/// one of the two before anything is checked.
///
/// An `EResolved` so that every structural pass before that one treats it as
/// an ordinary call: its bodies are walked, renamed and normalized like any
/// other operands, and no pass needs a case for it.
let byColourMarker = "%by-colour"

/// `(label value)` as an argument of a call whose head is capitalized, where
/// `label` is a macro or a special form. The parser cannot know if the head is
/// a record type, so it keeps both readings, applied to this name:
/// `(%field-or-call 'label value call)`. `value` is the field's value and
/// `call` is the whole form read as a call. Inference takes the field for a
/// record type and the call for anything else.
///
/// An `EResolved` for the reason `byColourMarker` is: every structural pass
/// walks both readings as ordinary operands. The label is an `EQuotedSymbol`,
/// which no pass renames, because a label is a spelling and not a name.
let fieldOrCallMarker = "%field-or-call"

/// The test of the `if` that a loop's `(:finish test value)` is expanded to,
/// applied to nothing: `(if (%finish-value) finish-block value)`.
///
/// - The test is false. The `if` exists so that the value is checked against
///   the type of the loop's result at the clause.
/// - Inference reads the name to report a mismatch as one of a `:finish`
///   value, and not as two branches of an `if`.
///
/// An `EResolved` for the reason `byColourMarker` is.
let finishValueMarker = "%finish-value"

/// The call reading of a `fieldOrCallMarker` form that could not be read:
/// `(%call-error "message")`. It is an error only if inference takes it.
let callErrorMarker = "%call-error"

/// The builtins that the `:panic` failure part of a `def` calls (see
/// `Parser.parseDefTail`). `%def-panic` takes the def's position and the value
/// that did not match; `%def-panic-with` takes the message the def gives.
/// Neither returns.
let defPanicName = "%def-panic"
let defPanicWithName = "%def-panic-with"

/// The builtins an `(include-bytes "path" #:of t)` becomes (see
/// `Pipeline.expandIncludeBytes`): `(%include-bytes-t "<base64>")`, of type
/// `(RoSpan t)`. `Codegen` emits the data as a property of the literal class,
/// which .NET maps from the assembly. A module-level `def` of one is a
/// property too, the only module-level span `SpanCheck` takes.
let includeBytesNames = [ "%include-bytes-byte"; "%include-bytes-int"; "%include-bytes-long" ]

/// Whether `name` is one of `includeBytesNames`.
let isIncludeBytesName (name: string) = List.contains name includeBytesNames

/// How `Codegen` writes a `PFieldOr` into a published body:
/// `(%field-or (label p) other)`, and `(%pattern-error "message")` in the
/// place of an `other` that could not be read.
let fieldOrPatternMarker = "%field-or"

let patternErrorMarker = "%pattern-error"

/// The names in scope during one `freeNamesWith` walk.
///
/// - `outer` is the caller's set, which the walk never changes.
/// - A binder inside the walk calls `Enter` for each name it binds and
///   `Leave` once its scope ends. Each name is counted, so a name bound twice
///   on the way down stays bound until both binders end.
/// - The count table is made at the first binder, so a walk that meets none
///   allocates nothing more than this object.
type private WalkScope(outer: Set<string>) =
    let mutable inner: System.Collections.Generic.Dictionary<string, int> = null

    member _.Contains(name: string) : bool =
        (not (isNull inner)
         && (match inner.TryGetValue name with
             | true, count -> count > 0
             | _ -> false))
        || Set.contains name outer

    member _.Enter(name: string) : unit =
        if isNull inner then
            inner <- System.Collections.Generic.Dictionary<string, int>()

        match inner.TryGetValue name with
        | true, count -> inner[name] <- count + 1
        | _ -> inner[name] <- 1

    member _.Leave(name: string) : unit = inner[name] <- inner[name] - 1

    member this.EnterAll(names: string list) : unit =
        for n in names do
            this.Enter n

    member this.LeaveAll(names: string list) : unit =
        for n in names do
            this.Leave n

/// One walk over an untyped expression, calling `reference name range guarded`
/// at every name it mentions but does not bind.
///
/// `guarded` is true where the reference sits inside something deferred — a
/// lambda or `seq` body, a `bjo` or task-event operand, the value of a local
/// `defun`. Nothing in there runs until the enclosing form is applied or
/// consumed, so such a reference may legally point at a binding that is not
/// established yet. That is what tells a mutually recursive group apart from a
/// use-before-definition; callers that only want the names ignore it.
///
/// The range is the occurrence's own, which is what lets a caller that refuses
/// a name point at the one it means rather than at the enclosing form.
///
/// Each call of `go` is a full application, and lists are iterated in loops:
/// a closure per node was 3% of what a compile allocated. The names in scope
/// are counted in one `WalkScope` rather than held in a new set at each
/// binder.
let freeNamesWith (reference: string -> Range -> bool -> unit) (guarded: bool) (bound: Set<string>) (expr: Expr) : unit =
    let scope = WalkScope bound

    let rec go (guarded: bool) (e: Expr) =
        match e with
        | EInt _
        | EString _
        | EChar _
        | EBool _
        | EResolved _
        | EQuotedSymbol _
        | EKeyword _ -> ()
        | EIdent(n, r) -> if not (scope.Contains n) then reference n r guarded
        | ETuple(items, _)
        | EList(items, _)
        | EVec(items, _)
        | EArray(items, _) ->
            for item in items do
                go guarded item
        // Unguarded, and in the enclosing scope: `,@xs` reads `xs` right where
        // the literal is built, binding nothing.
        | ESplice(item, _) -> go guarded item
        | EApp(target, args, _) ->
            go guarded target
            for arg in args do
                go guarded arg
        | ECast(_, v, _)
        | EDynPack(_, v, _) -> go guarded v

        | ELet(n, isFun, args, _, value, body, _) ->
            if isFun then
                let parameters = allArgNames args
                scope.EnterAll parameters
                go true value
                scope.LeaveAll parameters
            else
                go guarded value

            scope.Enter n
            go guarded body
            scope.Leave n

        | ELetMono(n, value, body, _) ->
            go guarded value
            scope.Enter n
            go guarded body
            scope.Leave n

        | ELetRec(bindings, body, _) ->
            for (n, _, _, _, _) in bindings do
                scope.Enter n

            for (_, isFun, args, _, value) in bindings do
                if isFun then
                    let parameters = allArgNames args
                    scope.EnterAll parameters
                    go true value
                    scope.LeaveAll parameters
                else
                    go guarded value

            go guarded body

            for (n, _, _, _, _) in bindings do
                scope.Leave n

        | ELetTuple(names, value, body, _) ->
            go guarded value
            scope.EnterAll names
            go guarded body
            scope.LeaveAll names

        | ELetMutable(n, _, value, body, _) ->
            go guarded value
            scope.Enter n
            go guarded body
            scope.Leave n

        | ESet(n, value, r) ->
            if not (scope.Contains n) then reference n r guarded
            go guarded value

        | EIf(c, t, f, _) ->
            go guarded c
            go guarded t
            go guarded f
        | EWhen(c, b, _, _) ->
            go guarded c
            go guarded b
        | EFun(args, body, _, _) ->
            scope.EnterAll args
            go true body
            scope.LeaveAll args
        | ERecordUpdate(n, fields, r)
        | ERecordSet(n, fields, r) ->
            if not (scope.Contains n) then reference n r guarded
            for (_, value) in fields do
                go guarded value
        | EGetField(target, _, _) -> go guarded target

        | EMatch(target, clauses, _) ->
            go guarded target

            for (pat, guard, body) in clauses do
                // A view's step is read in the enclosing scope: what the clause
                // binds is not in scope in the expression that decides whether
                // the clause matches at all.
                for step in patternSteps pat do
                    go guarded step

                let binders = patternBinders pat
                scope.EnterAll binders

                match guard with
                | Some g -> go guarded g
                | None -> ()

                go guarded body
                scope.LeaveAll binders

        | ETryFinally(body, cleanup, _) ->
            go guarded body
            go guarded cleanup
        | ETryCatch(body, _, _) -> go guarded body
        | EHoist(body, _) -> go guarded body
        // A `seq` body is deferred exactly as a lambda body is: nothing in it
        // runs until the sequence is consumed.
        | ESeq(body, _) -> go true body
        // The operands are evaluated where the form is written; only the call
        // is deferred. Guarded all the same, because the call is.
        | EBjo(body, _, _) -> go true body
        | ETaskEvent(body, _) -> go true body
        | EYield(v, _)
        | EYieldFrom(v, _) -> go guarded v

        // `ret` is an ordinary binding over the body, which is what makes
        // shadowing, unbound-name reporting and nested blocks follow the rules
        // that already exist.
        | EWithReturn(name, body, _) ->
            scope.Enter name
            go guarded body
            scope.Leave name

        | EDefMatch(binder, scrutinee, failure, sequel, _) ->
            // The scrutinee and a pattern's view steps are read in the scope the
            // form began in, as they are in `EMatch` above.
            for step in patternSteps binder do
                go guarded step

            go guarded scrutinee

            // What the binder binds is in scope in the sequel and nowhere else.
            let binders = patternBinders binder
            scope.EnterAll binders
            go guarded sequel
            scope.LeaveAll binders

            // The failure part runs because the binder did not match, so
            // nothing the binder would have bound is in scope in it — only what
            // an arm's own pattern binds, and only in that arm.
            match failure with
            | FailNone
            | FailPropagate -> ()
            | FailLeaveWith value
            | FailDefault value -> go guarded value
            | FailLeave arms ->
                for (armPattern, armBody) in arms do
                    for step in patternSteps armPattern do
                        go guarded step

                    let armBinders = patternBinders armPattern
                    scope.EnterAll armBinders
                    go guarded armBody
                    scope.LeaveAll armBinders

    go guarded expr

/// Every name `expr` references without binding, given `bound` already in scope.
let freeNames (bound: Set<string>) (expr: Expr) : Set<string> =
    let mutable acc = Set.empty
    freeNamesWith (fun n _ _ -> acc <- Set.add n acc) false bound expr
    acc

/// Whether `expr` references `name` without binding it.
///
/// Builds no result set: the walker tests each reference against `name`.
let readsName (name: string) (expr: Expr) : bool =
    let mutable found = false
    freeNamesWith (fun n _ _ -> if n = name then found <- true) false Set.empty expr
    found

/// Every name a group of declarations introduces.
///
/// This is what makes rule 1 apply to a top-level splice.
/// `Macro.resolveIntroduced` asks `AlphaRename.freeNames` which of a template's
/// introduced names came back *free*, and resolves those by rule 2 or rule 3.
/// Inside a body that is the right question, because a spliced `def` is a
/// binder the expression tree physically contains. At the top level there is no
/// enclosing expression, so every one of them looks free:
///
///   #'(begin (def counter 0) (defun (bump) (set! counter (+ counter 1))))
///
/// `counter__9` is free in `bump`, and would be rewritten either to a qualified
/// reference into the macro's module — which has no such binding — or, by rule
/// 3, to a bare `counter` that whatever the call site named `counter` then
/// captures. Handing the group's own binders to `Resolve` as already-bound
/// keeps it spelled `counter__9` on both sides, which is uncapturable.
///
/// Total, with no wildcard: a `Decl` case added later should stop the build
/// here rather than turn into an unbound variable inside somebody's macro.
let rec boundNames (decls: Decl list) : Set<string> =
    let ofDecl (d: Decl) : string list =
        match d with
        | DDef(name, _, _) -> [ name ]
        | DDefMutable(name, _, _) -> [ name ]
        // The parameters as well as the name. `mapDeclExprs` hands `Resolve`
        // the body on its own, so a parameter is not visible to `freeNames` as
        // the binder it is — and a template that writes `(defun (f x) x)` would
        // have the `x` in the body treated as free and stripped to `x` by rule
        // 3, while the parameter kept its fresh `x__12`. The body would then
        // reference something nothing binds.
        //
        // Names are memoised per invocation, so a template that both binds `x`
        // and refers to an outer `x` spells them the same and no rule could
        // tell them apart anyway. Rule 1 is the safer of the two readings.
        | DDefun(name, args, _, _, _) ->
            name
            :: (args
                |> List.map (function
                    | MandatoryArg(n, _) -> n
                    | KeywordArg(n, _) -> n
                    | RestArg n -> n))
        // The same, and for the same reason. Both bodies see one parameter
        // list, so it is bound once here rather than once per colour.
        | DDefDouble(name, args, _, _, _) ->
            name
            :: (args
                |> List.map (function
                    | MandatoryArg(n, _) -> n
                    | KeywordArg(n, _) -> n
                    | RestArg n -> n))
        | DDefTuple(names, _, _) -> names
        | DDefPattern(pattern, _, _) -> patternBinders pattern
        // Not a binder. It is renamed from the same memo as the `defun` it
        // belongs to, so leaving it out would take the pair apart: the body
        // would keep its fresh spelling and the signature would lose it.
        | DSignature(name, _, _, _) -> [ name ]
        | DType(defs, _)
        | DTypeRec(defs, _) ->
            defs
            |> List.collect (fun td ->
                // The type's own name, which is also its record or struct
                // constructor, plus every union case. Field names are
                // deliberately *not* here: a field is a string inside
                // `EGetField` and `ERecordUpdate` rather than an expression, so
                // nothing ever renames one and there is nothing to keep bound.
                td.Name
                :: (match td.Kind with
                    | Union cases ->
                        cases
                        |> List.map (function
                            | SimpleCase(n, _) -> n
                            | DataCase(n, _, _) -> n)
                    | Alias _
                    | Newtype _
                    | Record _ -> []))
        | DTrait(name, _, _, _, signatures, defaults, _, _, _) ->
            (name :: (signatures |> List.map (fun (n, _, _) -> n))) @ Set.toList (boundNames defaults)
        | DImpl(_, _, _, _, _, methods, _) -> Set.toList (boundNames methods)
        | DDerived inner -> Set.toList (boundNames [ inner ])
        | DExtern(visible, _, _, _, _) -> [ visible ]
        | DAlias(visible, _, _) -> [ visible ]
        | DImportAlias(visible, _, _, _) -> [ visible ]
        | DImportExtern(specs, _) -> specs |> List.map (fun spec -> spec.Alias)
        | DImportClass(specs, _) -> specs |> List.map (fun spec -> spec.Alias)
        | DModule(_, inner, _) -> Set.toList (boundNames inner)
        // Nothing bound. An import brings names in without this declaration
        // naming them, and the other four introduce no binding at all.
        | DImport _
        | DExport _
        | DReExport _
        | DGrammar _
        | DMacro _
        | DClauseMacro _
        | DAccMacro _
        | DUnitDecl _
        | DPatternMacro _
        | DHashMacro _
        | DSyncOnly _
        | DNoInline _
        | DInline _
        | DNonBlocking _
        | DElsewhere _
        | DDeprecated _
        | DImplExtern _
        | DImplVia _
        | DLinked _
        | DInlineImpl _ -> []

    decls |> List.collect ofDecl |> Set.ofList

/// `f` applied to every expression a declaration carries.
///
/// Total and wildcard-free for `boundNames`' reason: a new `Decl` holding an
/// expression that this quietly skipped would leave a macro's introduced names
/// unresolved inside it, and the failure would name generated code.
let rec mapDeclExprs (f: Expr -> Expr) (d: Decl) : Decl =
    let mapArg (a: DefunArg) =
        match a with
        | MandatoryArg _
        | RestArg _ -> a
        // A keyword default is an ordinary expression that may mention an
        // introduced name, and it is nowhere near the body — easy to miss, and
        // invisible to every test whose macro does not write one.
        | KeywordArg(name, defaultExpr) -> KeywordArg(name, f defaultExpr)

    match d with
    | DDef(name, e, r) -> DDef(name, f e, r)
    | DDefMutable(name, e, r) -> DDefMutable(name, f e, r)
    | DDefTuple(names, e, r) -> DDefTuple(names, f e, r)
    // The pattern holds expressions too: a view's step, read in the scope the
    // form stands in.
    | DDefPattern(pattern, e, r) -> DDefPattern(mapPatternSteps f pattern, f e, r)
    | DDefun(name, args, body, colour, r) -> DDefun(name, List.map mapArg args, f body, colour, r)
    | DDefDouble(name, args, syncBody, bjoBody, r) ->
        DDefDouble(name, List.map mapArg args, f syncBody, f bjoBody, r)
    | DTrait(name, v, arity, assoc, signatures, defaults, clr, supers, r) ->
        DTrait(name, v, arity, assoc, signatures, defaults |> List.map (mapDeclExprs f), clr, supers, r)
    | DImpl(name, target, assoc, constraints, methodWheres, methods, r) ->
        DImpl(name, target, assoc, constraints, methodWheres, methods |> List.map (mapDeclExprs f), r)
    | DModule(name, inner, r) -> DModule(name, inner |> List.map (mapDeclExprs f), r)
    | DDerived inner -> DDerived(mapDeclExprs f inner)
    // Mapped when it is read, so that mapping does not read it. A body read
    // already is mapped now, which is what an `f` that collects wants.
    | DInlineImpl(traitName, method_, ctor, origin, ps, body, qual, r) ->
        let mapped = if body.IsValueCreated then Lazy<_>.CreateFromValue(f body.Value) else lazy (f body.Value)
        DInlineImpl(traitName, method_, ctor, origin, ps, mapped, qual, r)
    // No expression to map. A signature and a type carry `FType`s, which hold
    // no names a macro introduces, and the rest are declarations about names.
    | DSignature _
    | DImport _
    | DAlias _
    | DExport _
    | DReExport _
    | DType _
    | DTypeRec _
    | DGrammar _
    | DExtern _
    | DImportAlias _
    | DImportExtern _
    | DImportClass _
    | DMacro _
    | DClauseMacro _
    | DAccMacro _
    | DUnitDecl _
    | DPatternMacro _
    | DHashMacro _
    | DSyncOnly _
    | DNoInline _
    | DInline _
    | DNonBlocking _
    | DElsewhere _
    | DDeprecated _
    | DImplExtern _
    | DImplVia _
    | DLinked _ -> d


/// Whether `keptPass` keeps each pass's output per declaration object. On for
/// a REPL only.
///
/// - Every REPL entry carries the prelude's declarations, as the same objects
///   each time (see `Pipeline.cacheLoadedModules`). A pass that keeps its
///   output for them returns the same objects too, which is what lets
///   `Inference.checkModulesKept` compare a module by reference.
/// - Off for a build, for the reason `Pipeline.cacheLoadedModules` is: a pass
///   may make names with `Gensym`, and a build's output must not depend on
///   what an earlier compilation in the process made.
let keepPassOutput = Compilation.Per((fun () -> false), true)

/// `pass decl`, kept in `table` by the declaration object while
/// `keepPassOutput` is on.
///
/// - `pass` must return the same declaration for the same one in every
///   compilation: a function of the declaration and of nothing that changes
///   between compilations.
/// - A `DModule` is made again for each compilation, so a pass that recurses
///   into one should keep its output per inner declaration too.
let keptPass
    (table: System.Runtime.CompilerServices.ConditionalWeakTable<Decl, Decl>)
    (pass: Decl -> Decl)
    (decl: Decl)
    : Decl =
    if keepPassOutput.Value then table.GetValue(decl, (fun d -> pass d)) else pass decl
