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

module Bjolang.TypedAST

open Bjolang.Lexer
open Bjolang.Ast


// --- MUTABLE HM TYPES (For Inference) ---
/// A metavariable with its `let`-level — Rémy's rank technique.
///
/// `Level` is how deeply nested in `let`-bindings the cell was created. A
/// binding generalized at level L gets to quantify exactly those cells whose
/// level is strictly greater than L: they cannot be reached from the environment, since everything in
/// the environment was created at level L or lower. Unification keeps this true
/// by lowering the level of everything that is bound into a cell with a lower level.
///
/// `Level` is not part of equality or ordering: it is mutable and says
/// nothing about which cell it is.
[<CustomEquality; CustomComparison>]
type MetaVar = 
    { Id: int; mutable Value: HMType option; mutable Level: int }
    
    override this.Equals(obj) =
        match obj with
        | :? MetaVar as other -> this.Id = other.Id
        | _ -> false
        
    override this.GetHashCode() = this.Id
    
    interface System.IComparable with
        member this.CompareTo(obj) =
            match obj with
            | :? MetaVar as other -> compare this.Id other.Id
            | _ -> invalidArg "obj" "not a MetaVar"

and HMType =
    | TCon of Name * HMType list
    /// Parameters, return type, and whether calling it is a yield point.
    | TFun of HMType list * HMType * Effect
    | TTuple of HMType list
    | TVar of Name
    | TMeta of MetaVar
    // TraitName * AssociatedTypeName * Implementor
    | TAssoc of Name * Name * HMType
    /// A number type with a unit other than 1. Built only by `tnum`.
    | TNum of HMType * Units.UnitTerm

/// Whether calling a function can suspend the fiber it runs on.
///
/// It is a property of the *arrow* rather than of the function, and the reason
/// is `map`. `(-> (-> %a %b) (List %a) (List %b))` says nothing about whether
/// the callback suspends, so `map` is emitted as an ordinary C# method whose
/// `Func<A, B>` cannot contain an `await`. Effect polymorphism lifts that by
/// letting the callback's effect be a variable the arrow quantifies over, and
/// the variable has to live where the callback's type lives.
and Effect =
    /// An ordinary function. Calling it is not a yield point.
    | ESync
    /// A bjoroutine: calling it may suspend. Compiles to a C# async method
    /// returning `ValueTask<T>` rather than `T`.
    | EAsync
    /// `-?->`: the signature's one anonymous effect variable.
    ///
    /// One per signature, shared by every occurrence in it, and freshened into
    /// an `EMeta` at each use exactly the way `instantiate` freshens a `TVar`
    /// into a `TMeta`. One rather than one-per-arrow on purpose: it gives a
    /// signature exactly two instantiations however many function parameters it
    /// has, so there is no 2^k of emitted copies and no mixed instantiation to
    /// have a rule about.
    ///
    /// What it costs is expressiveness nobody has wanted yet:
    /// `(-?-> (-?-> A B) (-?-> B C) A C)` makes all three agree, and "the first
    /// may suspend, the second may not" needs named variables — which is what
    /// `EEffVar` is reserved for.
    | EPoly
    /// A named effect variable, `-e0->`. Reserved, still never constructed:
    /// it is what `EPoly` becomes when one variable per signature stops being
    /// enough.
    | EEffVar of int
    /// Inference-internal, and never serialized: what an `EPoly` becomes when a
    /// signature is instantiated, and what gets solved.
    | EMeta of EffectCell

/// A solved-or-not effect, with the same shape `MetaVar` has and for the same
/// reason: unification needs somewhere to write the answer.
///
/// Equality is by id rather than structural, because the field is mutable —
/// and because `Effect` is compared with `=` in a dozen places that mean "is
/// this the same variable", not "do these two hold equal contents".
and [<CustomEquality; NoComparison>] EffectCell =
    { EId: int
      mutable EValue: Effect option }

    override this.Equals(o) =
        match o with
        | :? EffectCell as other -> this.EId = other.EId
        | _ -> false

    override this.GetHashCode() = this.EId

/// `(-> ...)` as written in every signature that exists today.
let tfun (args: HMType list) (ret: HMType) : HMType = TFun(args, ret, ESync)

/// A number type with a unit: the carrier itself when the unit is 1, so
/// that `double` is `(double 1)` and has one representation.
let tnum (carrier: HMType) (unit: Units.UnitTerm) : HMType =
    let unit = Units.prune unit

    if Units.isOne unit then
        carrier
    else
        match carrier with
        | TNum(inner, u) -> TNum(inner, Units.mul u unit)
        | _ -> TNum(carrier, unit)

/// The unit variables a type mentions.
let rec unitVarsOf (t: HMType) : Name list =
    match t with
    | TNum(carrier, unit) -> (Units.vars (Units.prune unit) |> List.map Name.ofString) @ unitVarsOf carrier
    | TCon(_, args)
    | TTuple args -> List.collect unitVarsOf args
    | TFun(args, ret, _) -> List.collect unitVarsOf (ret :: args)
    | TAssoc(_, _, implementor) -> unitVarsOf implementor
    | TMeta { Value = Some inner } -> unitVarsOf inner
    | TVar _
    | TMeta _ -> []

/// What a value of the type is at run time: the carrier without its unit,
/// recursively.
let rec eraseUnits (t: HMType) : HMType =
    match t with
    | TNum(carrier, _) -> eraseUnits carrier
    | TCon(name, args) -> TCon(name, List.map eraseUnits args)
    | TFun(args, ret, eff) -> TFun(List.map eraseUnits args, eraseUnits ret, eff)
    | TTuple args -> TTuple(List.map eraseUnits args)
    | TAssoc(traitName, assocName, implementor) -> TAssoc(traitName, assocName, eraseUnits implementor)
    | TMeta { Value = Some inner } -> eraseUnits inner
    | TVar _
    | TMeta _ -> t

/// How an arrow of this effect is spelled, in diagnostics and in published
/// module metadata alike.
///
/// `ESync` is `->`, which is what makes this step invisible on disk: every
/// signature written today serializes byte-for-byte as it did before, and every
/// already-compiled `.dll` still reads back. An arrow with no effect marker is
/// an `ESync` arrow, so the format is forward compatible in the direction that
/// matters — old metadata into a new compiler.
///
/// The other spellings are reserved rather than in use. When `defbjo` lands,
/// `resolveTypeAnnotation` needs a `TApp("-bjo->", ...)` case to read one back;
/// until then nothing constructs a non-`ESync` arrow, so nothing writes one.
/// The type-level effect a written colour stands for.
let colourEffect (c: Ast.Colour) : Effect =
    match c with
    | Ast.Ordinary -> ESync
    | Ast.Suspending -> EAsync

/// Repaint the outermost arrow of `t`.
///
/// A signature is written `(-> ...)` whatever the definition's colour, so the
/// declared type arrives `ESync` and has to be repainted before it can be
/// unified with the function actually being defined. Only the outermost arrow:
/// a parameter that is itself a function keeps whatever colour *it* was written
/// with, which today is always `ESync`.
///
/// A non-arrow is returned unchanged rather than rejected. A `defbjo` whose
/// signature is not an arrow is already an error, and it is a better one when
/// it comes from the arity check further down than from here.
let recolour (eff: Effect) (t: HMType) : HMType =
    match t with
    | TFun(args, ret, _) -> TFun(args, ret, eff)
    | other -> other

/// Follow a solved effect cell to whatever it stands for.
///
/// Path-compressing, like `prune`: a chain of cells is collapsed as it is
/// walked, so the same question asked twice is answered from one hop the second
/// time.
let rec pruneEffect (eff: Effect) : Effect =
    match eff with
    | EMeta cell ->
        match cell.EValue with
        | Some inner ->
            let resolved = pruneEffect inner
            cell.EValue <- Some resolved
            resolved
        | None -> eff
    | _ -> eff

/// The colour an arrow is actually emitted at.
///
/// The real defaulting — an unbound cell taking the colour of the member it is
/// written in — is `EffectGraph.ground`, which has the context this does not:
/// what runs here is the same rule with nothing left to read, so it can only
/// answer `ESync`.
///
/// Which is the right answer for what reaches it. Anything that pass grounded is
/// already solved by the time this is asked, so what is left is a cell in a type
/// no expression carries — a signature printed for a diagnostic, a delegate
/// spelled for a member nobody calls. Ordinary is what those are.
///
/// Familiar shape regardless: it is the same move as defaulting an
/// unconstrained numeric type variable.
let groundEffect (eff: Effect) : Effect =
    match pruneEffect eff with
    | EMeta _
    | EPoly -> ESync
    | other -> other

/// Does calling a value of this type compile to an `await`?
///
/// The effect is pruned rather than matched literally, because by the time
/// anyone asks, a colour can be sitting in a *solved cell* rather than written
/// on the arrow: an `-?->` instantiated at a call site, or a two-copy name
/// whose reference was grounded to the colour of the member it appears in.
/// Reading such an arrow as ordinary because it is not spelled `EAsync` emits a
/// call to a `ValueTask<T>`-returning delegate with no `await` on it, which
/// Roslyn then rejects in a file nobody wrote.
let callSuspends (t: HMType) : bool =
    // The callee's type is followed through solved metavariables first. A
    // callee that is itself a call, `((make 1) 1)`, has the type its result
    // variable was solved to rather than an arrow.
    let rec solved (t: HMType) =
        match t with
        | TMeta { Value = Some inner } -> solved inner
        | _ -> t

    match solved t with
    | TFun(_, _, eff) -> pruneEffect eff = EAsync
    | _ -> false

/// Does this signature accept a callback of either colour?
///
/// Parameters only. `-?->` is refused everywhere else, so there is no deeper
/// occurrence to look for.
let declaresPolyParam (t: HMType) : bool =
    match t with
    | TFun(args, _, _) ->
        args
        |> List.exists (function
            | TFun(_, _, EPoly) -> true
            | _ -> false)
    | _ -> false

/// Was this call's `-?->` parameter instantiated at the suspending colour?
///
/// `EMeta` is the whole test, and it is exact: a declared parameter's arrow
/// gets a cell in two places, `instantiate`'s `EPoly` case and the template
/// instantiator's, so a cell in one *is* an `-?->` instantiated at this call. A
/// parameter declared `-bjo->` arrives as a plain `EAsync` and must not be
/// mistaken for one — it was never polymorphic and has no second copy to
/// choose.
///
/// One cell is shared by every `-?->` in a signature, so any one occurrence
/// answers for all of them and `exists` is not an approximation.
let wantsSuspendingCopy (t: HMType) : bool =
    match t with
    | TFun(paramTypes, _, _) ->
        paramTypes
        |> List.exists (function
            | TFun(_, _, (EMeta _ as eff)) -> pruneEffect eff = EAsync
            | _ -> false)
    | _ -> false

let private fixPoly (eff: Effect) (p: HMType) =
    match p with
    | TFun(args, ret, EPoly) -> TFun(args, ret, eff)
    | other -> other

/// The suspending twin of a method that takes a callback of either colour: the
/// callback fixed suspending, and the method's own arrow with it.
///
/// `ForeignTyping.suspendingSignature` is the same repainting one step earlier, on
/// the written `FType`. Both exist because a trait method has no `FType` left
/// by the time its twin is derived — the signature was resolved when the trait
/// was checked — and because there the outer arrow is the definer's to set.
let suspendingTwin (t: HMType) : HMType =
    match t with
    | TFun(args, ret, _) -> TFun(List.map (fixPoly EAsync) args, ret, EAsync)
    | other -> other

/// The half that takes the plain callback. Its own arrow is whatever the trait
/// declared: a `-bjo->` method may still be handed an ordinary function.
let ordinaryHalf (t: HMType) : HMType =
    match t with
    | TFun(args, ret, own) -> TFun(List.map (fixPoly ESync) args, ret, own)
    | other -> other

let arrowHead (eff: Effect) : string =
    match pruneEffect eff with
    | ESync -> "->"
    | EAsync -> "-bjo->"
    | EPoly -> "-?->"
    | EEffVar n -> $"-e%d{n}->"
    // An unsolved cell reaching a printer is a signature published before
    // defaulting ran. Spelled as what it will become rather than as a number
    // nobody can act on.
    | EMeta _ -> "-?->"



/// The type variable standing for an associated type projected out of a
/// *generic* implementor, e.g. `%item` of `Foldable %c`.
///
/// C# has nothing to project with, so a function generic in `'c` that dispatches
/// through a `Foldable` dictionary carries the element type as a second type
/// parameter of its own and lets the dictionary argument infer it:
/// `int count<T_c, T_c_item>(Foldable<T_c, T_c_item> dict, T_c c)`.
/// `Lowering` injects the parameter and `Codegen` spells the projection with it,
/// so both have to agree on the name.
let assocTypeVar (implVar: Name) (assocName: Name) =
    Name.ofString $"%s{Name.text implVar}_%s{Name.text assocName}"

module TypeConstants =
    [<Literal>]
    let Int32Name = "System.Int32"
    /// A string of Unicode scalars stored as UTF-8, backed by
    /// `BjoString.Utf8String`.
    ///
    /// Not `System.String`, which is UTF-16 and stays a separate type: a .NET
    /// member typed with it is converted from and to this one where it is
    /// called (`ForeignTyping.marshalArg` and `marshalResult`).
    [<Literal>]
    let StringName = "String"
    /// .NET's own string, as .NET members name it.
    [<Literal>]
    let ClrStringName = "System.String"
    [<Literal>]
    let BooleanName = "System.Boolean"
    [<Literal>]
    let VoidName = "System.Void"
    [<Literal>]
    let ObjectName = "System.Object"

    [<Literal>]
    let ByteName = "System.Byte"
    [<Literal>]
    let Int16Name = "System.Int16"
    [<Literal>]
    let UInt16Name = "System.UInt16"
    [<Literal>]
    let UInt32Name = "System.UInt32"
    [<Literal>]
    let Int64Name = "System.Int64"
    [<Literal>]
    let UInt64Name = "System.UInt64"
    [<Literal>]
    let DoubleName = "System.Double"
    /// The four numbers past the eight: `decimal`, `bigint`, `int128` and
    /// `uint128`. Each is the .NET type, and nothing is wrapped.
    [<Literal>]
    let DecimalName = "System.Decimal"
    [<Literal>]
    let BigIntegerName = "System.Numerics.BigInteger"
    [<Literal>]
    let Int128Name = "System.Int128"
    [<Literal>]
    let UInt128Name = "System.UInt128"
    /// `rational`, an exact fraction: the runtime's own `INumber`.
    [<Literal>]
    let RationalName = "Bjolang.Runtime.BjoRational"
    /// `float`, a 32-bit floating-point number.
    [<Literal>]
    let SingleName = "System.Single"
    [<Literal>]
    let HalfName = "System.Half"
    [<Literal>]
    let KeywordName = "Keyword"
    [<Literal>]
    let SymbolName = "Symbol"
    /// A Unicode scalar value, backed by `Bjolang.Runtime.BjoChar`.
    ///
    /// Deliberately not `System.Char`: a C# char is a 16-bit UTF-16 code unit,
    /// which cannot hold an astral codepoint on its own.
    [<Literal>]
    let CharName = "Char"

    /// Bjolang's unit type — what `void` in a signature actually means.
    ///
    /// Backed by `Bjoml.Unit`, a one-field struct, and deliberately **not** by
    /// `System.Void`, which is not a type in C#'s type system. The difference
    /// only starts to matter once a *generic* `(-> %a %b)` is instantiated at
    /// `%b = unit`: `Action<T>` exists but `Func<T, void>` does not, and nothing
    /// at emission time can choose between the two from a type variable. With a
    /// real struct there is one answer, `Func<T, Bjoml.Unit>`.
    ///
    /// It is Bjoml's rather than a struct of the runtime's own so that it is
    /// already the right type when the concurrency surface lands: `Bjo.Spawn`
    /// over a body with no useful result hands back a `Promise<Bjoml.Unit>`, and
    /// a unit of our own would need converting at exactly that boundary.
    [<Literal>]
    let UnitName = "Unit"

    let intType = TCon(Name.ofString Int32Name, [])
    let stringType = TCon(Name.ofString StringName, [])
    let clrStringType = TCon(Name.ofString ClrStringName, [])
    let boolType = TCon(Name.ofString BooleanName, [])
    /// The **interop** void: an expression that yields no C# value at all.
    ///
    /// Reachable only from `mapClrType`, from the statement-shaped forms
    /// (`set!`, `yield`), and from a function whose inferred return type came
    /// from one of those. No Bjolang signature can name it — `void` written in
    /// source is `unitType`. `unify` lets it meet `unitType`, which is what
    /// makes a `(-> ... void)` function able to end in a `.Dispose` call.
    ///
    /// - A type variable can be bound to it, as in `(Some (.Dispose s))`.
    ///   `Codegen` spells it `Bjoml.Unit` as a type argument, and emits the
    ///   expression as a statement whose value is the unit.
    let voidType = TCon(Name.ofString VoidName, [])

    let unitType = TCon(Name.ofString UnitName, [])
    let objType = TCon(Name.ofString ObjectName, [])
    let keywordType = TCon(Name.ofString KeywordName, [])
    let symbolType = TCon(Name.ofString SymbolName, [])
    let charType = TCon(Name.ofString CharName, [])
    
    let byteType = TCon(Name.ofString ByteName, [])
    let shortType = TCon(Name.ofString Int16Name, [])
    let ushortType = TCon(Name.ofString UInt16Name, [])
    let uintType = TCon(Name.ofString UInt32Name, [])
    let longType = TCon(Name.ofString Int64Name, [])
    let ulongType = TCon(Name.ofString UInt64Name, [])
    let doubleType = TCon(Name.ofString DoubleName, [])
    let decimalType = TCon(Name.ofString DecimalName, [])
    let bigintType = TCon(Name.ofString BigIntegerName, [])
    let int128Type = TCon(Name.ofString Int128Name, [])
    let uint128Type = TCon(Name.ofString UInt128Name, [])
    let rationalType = TCon(Name.ofString RationalName, [])
    let singleType = TCon(Name.ofString SingleName, [])

/// A number as it is written, and as C# has to read it back.
///
/// Two questions with one answer, which is why they live together: what type a
/// spelling fixes, and how the same digits are spelled in the generated C#. A
/// suffix nobody translated is a Bjolang program that type-checks and then
/// fails in Roslyn — `21uy` reached C# as `21uy`, which is not a number there.
module NumericLiteral =

    /// A type with its solved metavariables followed, which is as far as a
    /// registry-free caller can get.
    let rec settled (t: HMType) : HMType =
        match t with
        | TMeta { Value = Some inner } -> settled inner
        | _ -> t

    let private isHex (text: string) =
        let bare = text.TrimStart '-'
        bare.StartsWith "0x" || bare.StartsWith "0X" || bare.StartsWith "0b" || bare.StartsWith "0B"

    /// The suffixes Bjolang writes a numeric type with, longest first.
    ///
    /// Longest first because `us` ends with `s`: tried the other way round,
    /// every `ushort` literal reads as a `short` — which is what used to
    /// happen, `ushort` having been unwritable as a result.
    let private suffixes =
        [ "uy", TypeConstants.byteType
          "us", TypeConstants.ushortType
          "UL", TypeConstants.ulongType
          "Ul", TypeConstants.ulongType
          "uL", TypeConstants.ulongType
          "ul", TypeConstants.ulongType
          "u", TypeConstants.uintType
          "U", TypeConstants.uintType
          "s", TypeConstants.shortType
          "L", TypeConstants.longType
          "l", TypeConstants.longType
          "d", TypeConstants.doubleType
          "D", TypeConstants.doubleType
          // F#'s suffixes for the two numbers it has a literal for.
          "M", TypeConstants.decimalType
          "m", TypeConstants.decimalType
          "I", TypeConstants.bigintType ]

    /// Whether the literal is a `decimal` written with a fraction or an
    /// exponent, `1.5M`, which is a decimal and not a double.
    let private isDecimalReal (text: string) =
        not (isHex text) && (text.EndsWith "M" || text.EndsWith "m")

    /// A hexadecimal literal's digits are letters, so only the suffixes that
    /// are not also hex digits can be read off one: `0xD` is thirteen and not a
    /// double, and `0x1s` is not a thing anybody writes.
    let private applicable (text: string) =
        if isHex text then
            suffixes |> List.filter (fun (s, _) -> s |> Seq.forall (fun c -> c = 'u' || c = 'U' || c = 'l' || c = 'L'))
        else
            suffixes

    /// Whether the literal has a decimal point or an exponent, `2.5` or `1e3`.
    let isReal (text: string) : bool =
        not (isHex text) && (text.Contains "." || text.Contains "e" || text.Contains "E")

    /// The type this spelling fixes, or `None` when it fixes none.
    ///
    /// A literal without a suffix, `1` or `2.5`, is left open (`None`), so
    /// that it takes the type it is used at: `byte`, `long`, `decimal`, or a
    /// newtype that is a number. See `TypeEnv.numericLiteralType`.
    let spelledType (text: string) : HMType option =
        // A real number with a suffix is a double however it ends, so that
        // `0.5s` is a malformed double rather than a short with a fraction in
        // it. The one exception is `M`, which makes a decimal of a real number.
        if isDecimalReal text then
            Some TypeConstants.decimalType
        elif isReal text then
            if System.Char.IsDigit text[text.Length - 1] || text.EndsWith "." then
                None
            else
                Some TypeConstants.doubleType
        else
            applicable text
            |> List.tryFind (fun (s, _) -> text.EndsWith s)
            |> Option.map snd

    /// The type a literal without a suffix has when nothing else says: `double`
    /// for a real number, `int` for an integer.
    let defaultType (text: string) : HMType =
        if isReal text then TypeConstants.doubleType else TypeConstants.intType

    /// Whether a value of this type can have a fraction: `double`, `float`,
    /// `decimal` and `System.Half`. A real literal can take only these.
    let holdsFraction (t: HMType) : bool =
        match settled t with
        | TCon(((Name.Is TypeConstants.DoubleName) | (Name.Is TypeConstants.DecimalName) | (Name.Is TypeConstants.SingleName) | (Name.Is TypeConstants.HalfName)
               | (Name.Is TypeConstants.RationalName)), []) -> true
        | _ -> false

    /// The literal without whatever suffix Bjolang wrote on it.
    let digits (text: string) : string =
        match applicable text |> List.tryFind (fun (s, _) -> text.EndsWith s) with
        | Some(s, _) -> text.Substring(0, text.Length - s.Length)
        | None -> text

    /// What a literal's digits are worth, or `None` when they do not spell an
    /// integer at all.
    let private value (text: string) : System.Numerics.BigInteger option =
        let negative = text.StartsWith "-"
        let bare = text.TrimStart '-'
        let invariant = System.Globalization.CultureInfo.InvariantCulture

        let parsed =
            if bare.StartsWith "0x" || bare.StartsWith "0X" then
                // A leading zero, because `BigInteger` reads a hexadecimal
                // literal as two's complement: `0xFF` alone is −1.
                match
                    System.Numerics.BigInteger.TryParse(
                        "0" + bare.Substring 2,
                        System.Globalization.NumberStyles.HexNumber,
                        invariant
                    )
                with
                | true, v -> Some v
                | _ -> None
            elif bare.StartsWith "0b" || bare.StartsWith "0B" then
                let bits = bare.Substring 2

                if bits.Length > 0 && bits |> Seq.forall (fun c -> c = '0' || c = '1') then
                    bits
                    |> Seq.fold
                        (fun acc c -> acc * System.Numerics.BigInteger 2 + System.Numerics.BigInteger(int c - int '0'))
                        System.Numerics.BigInteger.Zero
                    |> Some
                else
                    None
            else
                match
                    System.Numerics.BigInteger.TryParse(bare, System.Globalization.NumberStyles.None, invariant)
                with
                | true, v -> Some v
                | _ -> None

        parsed |> Option.map (fun v -> if negative then -v else v)

    /// Whether a type other than the eight is a .NET number: one that
    /// implements `INumber<T>`, such as `System.Numerics.BigInteger` or
    /// `System.Int128`. A literal may take such a type, as it takes a `long`.
    ///
    /// Answered by `DotNetInterop`, which can ask .NET and is compiled after
    /// this file; it sets this when it is loaded.
    let mutable isClrNumber: HMType -> bool = fun _ -> false

    /// The exact values of the literals the compiler wrote whose text rounds
    /// them, by text: a quantity literal's `5/18` is `2.77…78e-1`. A
    /// `rational` is spelled from this; every other carrier from the text.
    let exactValues = System.Collections.Generic.Dictionary<string, System.Numerics.BigInteger * System.Numerics.BigInteger>()

    let private bounds (t: HMType) =
        let range (lo: System.Numerics.BigInteger) (hi: System.Numerics.BigInteger) = Some(lo, hi)
        let big (n: int64) = System.Numerics.BigInteger n
        let bigu (n: uint64) = System.Numerics.BigInteger n
        let two = System.Numerics.BigInteger 2

        match t with
        // The .NET numbers outside the eight that have a fixed range.
        | TCon((Name.Is "System.SByte"), []) -> range (big -128L) (big 127L)
        | TCon((Name.Is "System.Int128"), []) -> range (-(System.Numerics.BigInteger.Pow(two, 127))) (System.Numerics.BigInteger.Pow(two, 127) - big 1L)
        | TCon((Name.Is "System.UInt128"), []) -> range (big 0L) (System.Numerics.BigInteger.Pow(two, 128) - big 1L)
        | TCon((Name.Is "System.IntPtr"), []) -> range (big System.Int64.MinValue) (big System.Int64.MaxValue)
        | TCon((Name.Is "System.UIntPtr"), []) -> range (big 0L) (bigu System.UInt64.MaxValue)
        | TCon((Name.Is "System.Decimal"), []) -> range (-(System.Numerics.BigInteger System.Decimal.MaxValue)) (System.Numerics.BigInteger System.Decimal.MaxValue)
        | TCon((Name.Is TypeConstants.ByteName), []) -> range (big 0L) (big 255L)
        | TCon((Name.Is TypeConstants.Int16Name), []) -> range (big -32768L) (big 32767L)
        | TCon((Name.Is TypeConstants.UInt16Name), []) -> range (big 0L) (big 65535L)
        | TCon((Name.Is TypeConstants.Int32Name), []) -> range (big (int64 System.Int32.MinValue)) (big (int64 System.Int32.MaxValue))
        | TCon((Name.Is TypeConstants.UInt32Name), []) -> range (big 0L) (big (int64 System.UInt32.MaxValue))
        | TCon((Name.Is TypeConstants.Int64Name), []) -> range (big System.Int64.MinValue) (big System.Int64.MaxValue)
        | TCon((Name.Is TypeConstants.UInt64Name), []) -> range (big 0L) (bigu System.UInt64.MaxValue)
        // A `double` holds any literal anybody writes, give or take precision,
        // and a type variable is answered at run time by `CreateChecked`.
        | _ -> None

    /// The values of an integer type a pattern can match, lowest and highest.
    /// `Exhaustiveness` reasons about ranges of them. `None` for every other
    /// type, also `double` and `decimal`, whose ranges are not modelled.
    let integerRange (t: HMType) : (System.Numerics.BigInteger * System.Numerics.BigInteger) option =
        match settled t with
        | TCon(((Name.Is TypeConstants.Int32Name) | (Name.Is TypeConstants.Int64Name) | (Name.Is TypeConstants.UInt32Name)
               | (Name.Is TypeConstants.UInt64Name) | (Name.Is TypeConstants.ByteName) | (Name.Is TypeConstants.Int16Name)
               | (Name.Is TypeConstants.UInt16Name)), []) as t -> bounds t
        | _ -> None

    /// What an integer literal is worth, suffix and all, or `None` when it is
    /// not an integer.
    let integerValue (text: string) : System.Numerics.BigInteger option = value (digits text)

    /// Does this literal fit the type it ended up at?
    ///
    /// Asked here because C# asks it too, and answers `CS0221` in generated
    /// code. A literal's value is the one thing about a number that is known
    /// while the program is still Bjolang, so there is no reason for the
    /// question to be put in the other language.
    let fits (t: HMType) (text: string) : bool =
        let digitsOnly = digits text
        let styles = System.Globalization.NumberStyles.Float
        let invariant = System.Globalization.CultureInfo.InvariantCulture

        // .NET's floating-point parsers do not read a hexadecimal or binary
        // literal, so its value is given to them in decimal digits.
        let decimalDigits =
            match value digitsOnly with
            | Some v when isHex digitsOnly -> v.ToString()
            | _ -> digitsOnly

        if settled t = TypeConstants.decimalType && isReal digitsOnly then
            // Too large a decimal is an overflow to .NET's parser, and CS0594
            // to C#.
            fst (System.Decimal.TryParse(digitsOnly, styles, invariant))
        else

        // Too large a floating-point number is infinity to .NET's parser, and
        // CS0594 to C#. A `System.Half` has no C# literal, and is infinity at
        // run time.
        match bounds (settled t) with
        | None when settled t = TypeConstants.doubleType ->
            match System.Double.TryParse(decimalDigits, styles, invariant) with
            | true, v -> not (System.Double.IsInfinity v)
            | _ -> true
        | None when settled t = TypeConstants.singleType ->
            match System.Single.TryParse(decimalDigits, styles, invariant) with
            | true, v -> not (System.Single.IsInfinity v)
            | _ -> true
        | None when settled t = TCon(Name.ofString TypeConstants.HalfName, []) ->
            match System.Half.TryParse(decimalDigits, styles, invariant) with
            | true, v -> not (System.Half.IsInfinity v)
            | _ -> true
        | None -> true
        | Some(lo, hi) ->
            match value (digits text) with
            | Some v -> v >= lo && v <= hi
            | None -> true

    /// How C# spells these digits at this type, or `None` for a type no numeric
    /// literal can have.
    ///
    /// The casts are parenthesised because a cast binds looser than member
    /// access, and `byte` and the two shorts have no C# suffix to be spelled
    /// with at all.
    let csharp (t: HMType) (text: string) : string option =
        // Zero has no sign. C# reads the sign of `-0u` as a unary minus, which
        // makes a long of it.
        let digits =
            match value (digits text) with
            | Some v when v.IsZero -> "0"
            | _ -> digits text

        let real = isReal digits

        // C#'s floating-point and decimal literals have no hexadecimal form,
        // and a cast from a hexadecimal integer refuses one wider than a ulong.
        let decimalDigits =
            match value digits with
            | Some v when isHex digits -> v.ToString()
            | _ -> digits

        // A solved metavariable is followed rather than pruned: emission has no
        // trait registry to hand, and the answer is the same.
        match settled t with
        | TCon((Name.Is TypeConstants.Int32Name), []) -> Some digits
        | TCon((Name.Is TypeConstants.Int64Name), []) -> Some(digits + "L")
        | TCon((Name.Is TypeConstants.UInt32Name), []) -> Some(digits + "u")
        | TCon((Name.Is TypeConstants.UInt64Name), []) -> Some(digits + "UL")
        | TCon((Name.Is TypeConstants.ByteName), []) -> Some $"((byte)%s{digits})"
        | TCon((Name.Is TypeConstants.Int16Name), []) -> Some $"((short)%s{digits})"
        | TCon((Name.Is TypeConstants.UInt16Name), []) -> Some $"((ushort)%s{digits})"
        | TCon((Name.Is TypeConstants.DoubleName), []) -> if real then Some digits else Some(decimalDigits + "d")
        // C# has a decimal literal, so a decimal is a constant, and a pattern.
        | TCon((Name.Is TypeConstants.DecimalName), []) -> Some(decimalDigits + "m")
        // C# has a literal for a `float` too, so it is not parsed at run time.
        | TCon((Name.Is TypeConstants.SingleName), []) -> Some(decimalDigits + "f")
        // A .NET number C# has no literal for. A value that fits in a `long`
        // or a `ulong` is converted from one, which every such type allows and
        // the JIT folds. A larger one is parsed, once per evaluation: C# has
        // no other way to write it.
        | TCon((Name.Is TypeConstants.RationalName), []) when exactValues.ContainsKey text ->
            let n, d = exactValues[text]
            let inLong (v: System.Numerics.BigInteger) =
                v >= System.Numerics.BigInteger System.Int64.MinValue && v <= System.Numerics.BigInteger System.Int64.MaxValue

            if inLong n && inLong d then
                Some $"new %s{TypeConstants.RationalName}(%s{n.ToString()}L, %s{d.ToString()}L)"
            else
                Some $"new %s{TypeConstants.RationalName}(System.Numerics.BigInteger.Parse(\"%s{n.ToString()}\"), System.Numerics.BigInteger.Parse(\"%s{d.ToString()}\"))"
        | TCon(name, []) as t when isClrNumber t ->
            let invariant = "System.Globalization.CultureInfo.InvariantCulture"

            if real then
                Some $"%s{Name.text name}.Parse(\"%s{digits}\", %s{invariant})"
            else
                match value digits with
                | Some v when v >= System.Numerics.BigInteger System.Int64.MinValue
                              && v <= System.Numerics.BigInteger System.Int64.MaxValue ->
                    Some $"((%s{Name.text name})(%s{v.ToString()}L))"
                | Some v when v >= System.Numerics.BigInteger.Zero
                              && v <= System.Numerics.BigInteger System.UInt64.MaxValue ->
                    Some $"((%s{Name.text name})(%s{v.ToString()}UL))"
                | Some v -> Some $"%s{Name.text name}.Parse(\"%s{v.ToString()}\", %s{invariant})"
                | None -> None
        | _ -> None

    /// Is this a numeric type that a C# `case` label can hold a constant of?
    let isBuiltinNumeric (t: HMType) : bool =
        match settled t with
        | TCon(((Name.Is TypeConstants.Int32Name) | (Name.Is TypeConstants.Int64Name) | (Name.Is TypeConstants.UInt32Name)
               | (Name.Is TypeConstants.UInt64Name) | (Name.Is TypeConstants.ByteName) | (Name.Is TypeConstants.Int16Name)
               | (Name.Is TypeConstants.UInt16Name) | (Name.Is TypeConstants.DoubleName) | (Name.Is TypeConstants.DecimalName)
               | (Name.Is TypeConstants.SingleName)), []) -> true
        | _ -> false

    /// Is this a type a number can have?
    ///
    /// The question `csharp` answers by having a case for it, asked without a
    /// literal to hand — so the types a literal may settle at and the types one
    /// can be emitted at are one list rather than two that could drift.
    let isNumeric (t: HMType) : bool = (csharp t "0").IsSome

// ---------------------------------------------------------------------------
// Foreign .NET interop
// ---------------------------------------------------------------------------

/// A .NET class named by `import/class`.
///
/// `Alias` is what Bjolang code writes; `ClrName` is the fully qualified name
/// the code generator emits and the reflection engine resolves. The two are
/// kept apart deliberately: the alias is also registered as a type alias, so a
/// signature may say `StreamWriter` while the emitted C# says
/// `System.IO.StreamWriter`.
type ClrClassInfo =
    { Alias: Name
      ClrName: string
      /// The alias's type parameters, for a .NET *generic* type.
      ///
      /// Empty for an ordinary class. Non-empty, the alias is registered as a
      /// type constructor of this arity rather than as a type: `(Stack %a)` means
      /// `Stack<T_a>`, and `Stack` written bare is an arity error like any
      /// other.
      TypeParams: Name list
      /// The declared constructor signature, if one was written. It is checked
      /// against the overload reflection picks rather than used instead of it.
      CtorType: HMType option
      /// Exception types the *constructor* is declared to raise. Empty means
      /// the constructor is not wrapped and anything it throws propagates.
      ///
      /// Constructor-only is deliberate: `import/class` declares one signature,
      /// the constructor's, so one exception list is all it can honestly
      /// describe. An instance method is never wrapped — nothing has said what
      /// it may raise, and inventing an answer would swallow exceptions the
      /// author never listed.
      CtorExceptions: string list
      /// `#:defect`: the class is an exception type that is a mistake in the
      /// program. Published in the module's `DefectTypes`; see `Defects`.
      IsDefect: bool
      /// What the constructor says it can raise. Published with the import.
      Raises: RaisesDecl }

/// What an `import/extern` alias names on the far side.
///
/// The alias is applied either way — a property is read by calling its alias
/// and written by calling its setter's — so this decides what the application
/// *emits*, not how it is written.
type ClrExternKind =
    /// A method, chosen from the overload set by the argument types.
    | ExternMethod
    /// `#:get`: a property or field read. There is nothing to overload, so the
    /// arity is fixed and the type is known without any arguments.
    | ExternGet
    /// `#:set`: a property or field write. Always yields void; the value is the
    /// alias's last argument.
    | ExternSet
    /// `#:event` (true) and `#:event-remove` (false): a handler added to an
    /// event, or removed from it. The handler is the alias's last argument.
    | ExternEvent of add: bool

/// How the out parameters of an `import/extern` come back. The declared result
/// says which, and the import checks it against the method.
type ExternOutForm =
    /// `bool TryXyz(..., out T)`: `Some` of the outs when the call returned
    /// true, `None` otherwise. The outs are read only on true.
    | OutOption
    /// The method's return value, unless void, followed by the outs in C#
    /// parameter order. A single element stands alone; several make a tuple.
    | OutTuple

/// The `(out T)` parameters of an `import/extern`.
type ExternOuts =
    { /// Indices among the method's own parameters, receiver excluded. The
      /// other parameters are the call's arguments, in order.
      Positions: int list
      /// One per position. In `ClrExternInfo` these are written in the
      /// declared signature's variables; in `DotNetMethodMetadata` they are
      /// instantiated at the call.
      Types: HMType list
      Form: ExternOutForm
      /// The C# return value is an element of the result. Only the tuple form
      /// with a non-void method has it.
      KeepsReturn: bool
      /// The method's own return type, in the same variables as `Types`.
      MethodReturn: HMType
      /// The arguments, by index among the call's arguments, that are declared
      /// as a Bjolang string where the method takes a .NET one, with the .NET
      /// type each is converted to at the call.
      StringIns: (int * HMType) list }

/// A .NET member bound as a first-class Bjolang function by `import/extern`.
type ClrExternInfo =
    { Alias: Name
      /// The fully qualified name of the declaring type, e.g. `System.Console`.
      ClrType: string
      /// The member's own name: a method, or a property or field under
      /// `#:get`/`#:set`.
      MemberName: string
      Kind: ClrExternKind
      /// The member is an instance one, so the alias takes the receiver as its
      /// first argument.
      ///
      /// Reflected at the import rather than written there: a name either
      /// denotes a static member of that type or an instance one, and asking
      /// the metadata is both shorter to write and impossible to get wrong.
      /// Static wins where a type has both, which is also how C# reads
      /// `Type.Member`.
      IsInstance: bool
      /// The declared signature, if one was written, receiver included: an
      /// instance member's alias is a function of its receiver, so
      /// `StreamReader.ReadLine` is written `(-> StreamReader string)`.
      ///
      /// Required in order to use a *method* import as a value: a .NET method
      /// group is not a value, so a first-class use has to be eta-expanded into
      /// a lambda, and that needs the parameter types before there are any
      /// arguments to infer them from. An accessor needs no such thing — a
      /// property has no overloads, so its type is known from the member alone.
      DeclaredType: HMType option
      Exceptions: string list
      /// `#:async`: the .NET method returns a task, so calling it is a yield
      /// point and the Bjolang type of the call is the task's result. `Task`
      /// itself is never a Bjolang type.
      IsAsync: bool
      /// `#:uncancellable`: do not thread the ambient cancellation token into
      /// the call. Written at the import because that is where the fact is
      /// decided; discovered at a `choose` instead, it is discovered as leaked
      /// work.
      Uncancellable: bool
      /// `#:cancellable`: thread the ambient token into a call that is not
      /// `#:async`. A `CancellationToken` parameter is not always optional —
      /// `File.ReadLinesAsync` returns a stream rather than a task and takes
      /// one in every overload — so without this such a method is uncallable.
      Cancellable: bool
      /// `#:blocking`: calling this parks the thread it runs on rather than
      /// suspending the fiber. Changes no emitted code — it is read by the
      /// blocking lint, which reports the ones a bjoroutine can reach.
      IsBlocking: bool
      /// `#:uses-type`: the member acts on its type arguments. See
      /// `ClrConstraints.runTimeParams`.
      UsesType: bool
      /// `#:copy`: the member answers a span, and the alias answers a new
      /// array with a copy of its elements. The span itself never becomes a
      /// Bjolang value, because it can point into memory that a later call
      /// changes or frees.
      IsCopy: bool
      /// What the member says it can raise (`#:raises`, `#:no-raise`).
      /// Published with the import; nothing reads it yet.
      Raises: RaisesDecl
      /// The target is a *generic* method, and these are its type arguments —
      /// one per parameter C# writes between the angle brackets, each a Bjolang
      /// type written in terms of `DeclaredType`'s own variables.
      ///
      /// Solved once, at the import, by matching the method's shape against the
      /// declared signature; `None` for an ordinary member, which is resolved
      /// per call site from its argument types instead. A call then instantiates
      /// the signature and these together, so the metavariables the arguments
      /// unify with are the very ones that end up between the brackets.
      ///
      /// An import with `(out T)` parameters is resolved the same way, generic
      /// or not, so it always has this — empty for a non-generic method.
      ///
      /// A member of a generic type is resolved at the import too, so it has
      /// this, empty when the method itself is not generic.
      GenericTypeArgs: HMType list option
      /// For a static member of a generic type: the type's own type
      /// arguments, in terms of `DeclaredType`'s variables. C# writes them
      /// after the type name. Empty for every other member. A call
      /// instantiates them with `GenericTypeArgs`.
      DeclaringTypeArgs: HMType list
      /// The `(out T)` parameters. `DeclaredType` is then the binding's type:
      /// the declared arrow without them, answering the declared result.
      Outs: ExternOuts option
      /// For a generic method: the parameters, by index among the method's
      /// own, that it takes as a .NET string or an array of them where the
      /// declaration has a Bjolang one, each with its .NET type. The call
      /// converts the argument. An out import has these in `Outs` instead.
      StringIns: (int * HMType) list
      /// For a generic method: its .NET result, when that is a .NET string or
      /// an array of them that the declaration has as a Bjolang one. The call
      /// converts it.
      StringResult: HMType option
      /// The member the import resolved against its declared signature: a
      /// generic method's definition, an out import's method, or a property
      /// or field of a generic type definition. `None` for a member resolved
      /// at each use instead.
      Member: System.Reflection.MemberInfo option }

/// The overload the type checker selected, carried to the code generator.
///
/// Resolution happens once, during inference, against real .NET metadata —
/// nothing downstream re-derives it and nothing is left for the C# compiler to
/// guess. `Exceptions` being non-empty is what makes the emitted call
/// `try`/`catch`-wrapped into a `Result`.
/// How C# lets a method be called. An indexer's accessors are methods to
/// reflection and not to C#, which refuses `x.get_Item(k)` (CS0571) and wants
/// `x[k]` and `x[k] = v`.
type CallSyntax =
    | ByName
    | IndexerGet
    | IndexerSet

type DotNetMethodMetadata =
    { DeclaringType: string
      MethodName: string
      ParameterTypes: HMType list
      /// The method's own return type, *before* any `Result` wrapping.
      ///
      /// For an awaited call this is the *awaited* type — what the task
      /// produces, not the task. The emitter never needs to name a `Task<T>`
      /// and the language never has one.
      ReturnType: HMType
      IsStatic: bool
      Exceptions: string list
      /// Emit this call as `(await ....ConfigureAwait(false))`. Set by an
      /// `#:async` import, and the only thing that makes a foreign call a yield
      /// point — `ColourCheck` and the emitter both read it here rather than
      /// looking the import back up.
      Await: bool
      /// Pass the ambient cancellation token as the final argument. The
      /// overload was resolved *with* it, so `ParameterTypes` includes it and
      /// the user's arguments are the prefix.
      AmbientToken: bool
      /// The call parks the thread it runs on, as declared by `#:blocking` on
      /// the import it came through. Emits nothing; it is what the blocking
      /// lint walks the call graph looking for.
      ///
      /// False for a bare `(.Method x)`, which came through no import and so
      /// has nowhere the claim could have been written.
      Blocking: bool
      /// The call acts on its type arguments, as declared by `#:uses-type` on
      /// the import it came through. False for a bare `(.Method x)`.
      UsesType: bool
      /// What the import it came through says the call can raise. `Undeclared`
      /// for a bare `(.Method x)`. Read by `RaiseGraph`.
      Raises: Ast.RaisesDecl
      /// The type arguments a generic method is called at, in order. Empty for
      /// an ordinary one.
      ///
      /// Written out rather than left to C#'s own inference, for the reason the
      /// rest of interop is: the call was *typed* against this instantiation,
      /// and generated code that resolves it a second time has to arrive at the
      /// same answer. It also covers the calls C# could not infer at all — a
      /// nullary `Empty<T>()`, whose argument comes from the context.
      TypeArguments: HMType list
      /// For a static member of a generic type: the type arguments C# writes
      /// after the type name, as in `ReadOnlyMemory<byte>.Empty`. Empty for
      /// every other call.
      DeclaringTypeArguments: HMType list
      /// The out parameters the emitter declares and passes between the
      /// arguments. With these, `ReturnType` is still the method's own, and
      /// the call's value is what `Form` builds from it and the outs.
      Outs: ExternOuts option
      Syntax: CallSyntax
      /// The .NET method the checker resolved the call to, as it reflected
      /// it: constructed at the call's instantiation, or, for an import
      /// resolved against its declared signature, the generic definition,
      /// instantiated by `TypeArguments` and `DeclaringTypeArguments`. `None`
      /// where nothing was resolved by reflection.
      ///
      /// The C# backend writes the call by name and Roslyn resolves it
      /// again; this is the member a backend that writes IL references.
      Member: System.Reflection.MethodBase option }

type DotNetConstructorMetadata =
    { ClrType: string
      ParameterTypes: HMType list
      Exceptions: string list
      /// What the class import says its constructor can raise.
      Raises: Ast.RaisesDecl
      /// The constructor the checker resolved, as `DotNetMethodMetadata.Member`.
      Member: System.Reflection.ConstructorInfo option }

/// One "this type implements that trait" demand: on a function's signature, on
/// an impl's `(where ...)`, or on a dictionary parameter derived from either.
///
/// Declared ahead of the typed-expression chain because a `TraitRef` carries
/// a member's instantiated constraints.
type TraitConstraint =
    { TraitName: Name
      TargetType: HMType
      /// The constrained trait's associated types, pinned by name — the
      /// `#:elem %added` of a member-level `(where (Iterable %s #:elem
      /// %added #:cursor %k))`. Empty everywhere else: a function's or an
      /// impl's `where` has no pin syntax, and a trait with associated types
      /// is refused there.
      ///
      /// Each pin is an equation, `(assoc Trait name target) = type`, queued
      /// when the member is instantiated and solved when both sides have
      /// said what they are.
      Pins: (Name * HMType) list }

type TypedExpr =
    { Type: HMType
      Range: Range
      Node: TExprNode }

and TypedPattern =
    { Type: HMType
      Range: Range
      Node: TPatternNode }

and TPatternNode =
    | TPWildcard
    | TPInt of string
    | TPString of string
    | TPChar of int
    | TPBool of bool
    | TPKeyword of Name
    | TPSymbol of Name
    | TPIdent of Name
    | TPList of TypedPattern list * TypedPattern option
    | TPVec of TypedPattern list * TypedPattern option
    | TPArray of TypedPattern list * TypedPattern option
    | TPTuple of TypedPattern list
    | TPConstruct of Name * TypedPattern list
    /// `(Record (field p) ...)`: the record or struct type's key and every one
    /// of its fields, in declaration order. A field the source left out is a
    /// `TPWildcard`.
    | TPRecord of Name * (Name * TypedPattern) list
    /// `(:is Clr.Type binder)`. The string is the fully qualified .NET type
    /// name, already resolved and checked against the scrutinee's type; it is
    /// emitted as a C# type pattern.
    | TPTypeTest of string * Name option
    | TPApp of TypedExpr * TypedPattern
    | TPAs of TypedPattern * Name
    /// Alternatives, none of which binds. Emitted as several labels on one
    /// `switch` section, which is the shape Roslyn turns into a jump table.
    | TPOr of TypedPattern list
    /// Conjuncts, all against the same value, each free to bind. Emitted as a
    /// C# `and` chain, which is one label — so a clause carrying one keeps its
    /// place in the section but not, if it holds a view, in the jump table.
    | TPAnd of TypedPattern list
    /// `(:at-least lo)` and the other comparisons: each pair is a C#
    /// relational operator and a bound, a `TPInt` or a `TPChar`, all of which
    /// must hold. Emitted as a C# relational pattern.
    | TPCompare of (string * TypedPattern) list

and TExprNode =
    | TInt of string
    | TBool of bool
    | TString of string
    | TIdent of Name * HMType list
    | TKeyword of Name
    | TSymbol of Name
    /// A Unicode scalar value, as a codepoint.
    | TChar of int
    //     name     isFun  parameters  value        rest of scope
    | TLet of Name * bool * LocalFun * TypedExpr * TypedExpr
    | TLetRec of (Name * bool * LocalFun * TypedExpr) list * TypedExpr
    | TLetTuple of Name list * TypedExpr * TypedExpr
    | TLambda of Name list * TypedExpr
    /// A call. For a callee with a `#:rest` parameter, the positional arguments
    /// are the mandatory ones followed by exactly one array that holds the rest
    /// arguments. Inference builds that array, so later passes never repack it.
    | TApply of TypedExpr * TypedExpr list * (Name * TypedExpr) list
    | TTupleMake of TypedExpr list
    | TListMake of TypedExpr list
    | TVecMake of TypedExpr list
    | TRecordMake of (Name * TypedExpr) list
    | TRecordUpdate of Name * (Name * TypedExpr) list
    /// `record-set!` — a write in place to one or more mutable fields of the
    /// record a name is bound to. Always void, exactly as `set!` is.
    | TRecordSet of Name * (Name * TypedExpr) list
    | TLetMutable of Name * TypedExpr * TypedExpr
    | TSet of Name * TypedExpr
    | TIf of TypedExpr * TypedExpr * TypedExpr
    /// A one-armed conditional: `(when cond body)`, or `(unless cond body)`
    /// when the flag is set. Always of type void — the body runs for its
    /// effect and its value is discarded.
    | TWhen of TypedExpr * TypedExpr * bool
    | TTryFinally of TypedExpr * TypedExpr
    /// `(try body #:catch (E1 E2 ...))`. Of type `(Result System.Exception %a)`
    /// where the body is of type `%a` — or of `()` where the body is void,
    /// since C# has no `Result<E, void>`.
    ///
    /// The strings are fully qualified .NET exception type names, checked
    /// during inference and emitted as a C# exception filter. Anything not
    /// listed keeps propagating.
    | TTryCatch of TypedExpr * string list
    /// `(please-hoist-i-promise-i-am-not-naughty expr)`, of `expr`'s type. The
    /// body is evaluated the first time the form is reached, in a method of its
    /// own, and its value is kept for every later evaluation. `HoistCheck`
    /// decides whether a body may be hoisted at all.
    | THoist of TypedExpr
    /// A lazy sequence, of type `Seq 'a`. Its body is a *function scope*: it
    /// runs when the sequence is enumerated, not where the form appears, so no
    /// tail call inside it belongs to the enclosing function's loop.
    | TSeq of TypedExpr
    /// `(bjo (f x y))`, of type `(Promise %a)` where the call is of type `%a`,
    /// and the three `spawn` forms, which are of type `Unit`.
    ///
    /// The node holds the *whole* application, not a pre-split callee and
    /// argument list, because splitting it is a code generation concern: the
    /// operands are bound to locals in the enclosing block and the call is
    /// rebuilt over them inside the spawned lambda. Keeping it whole until then
    /// means every call shape — keyword arguments, a rest parameter, an
    /// operator, a trait method — goes through the one emitter that already
    /// knows about them.
    ///
    /// The `SpawnKind` says what the enclosing cancellation scope does about the
    /// fiber: waits for it, cancels it without waiting, or lets it go. It
    /// decides the runtime entry point the emitter names and nothing else.
    | TBjo of TypedExpr * Ast.SpawnKind
    /// `(task->event (fetch url))` — the event of making an async .NET call.
    ///
    /// Deliberately *not* a `TForeignStaticCall`: the whole difference is that
    /// this one is not made here and not awaited. The fields are the receiver
    /// when the import names an instance method, the declaring type, the
    /// method, the arguments the caller wrote — which are evaluated where the
    /// form stands, as `bjo`'s are, and so is the receiver — the payload type
    /// the event carries, and whether the .NET method returns a non-generic
    /// `Task`, which has no result to hand back and so needs a lambda of a
    /// different shape.
    | TTaskEvent of TypedExpr option * string * string * TypedExpr list * HMType * bool
    /// Produce one element of the enclosing `TSeq`. Always void.
    | TYield of TypedExpr
    /// Produce every element of another sequence in turn. Always void.
    | TYieldFrom of TypedExpr
    | TMatch of TypedExpr * TMatchClause list
    /// `(with-return ret body)` — a named early-exit block, carrying the label
    /// its exits jump to. The label is generated rather than taken from the
    /// name, so that two nested blocks written with the same name after a
    /// rename still have distinct exits.
    | TWithReturn of Name * TypedExpr
    /// `(ret e)` — leave the block whose label this names. `None` is `(ret)`,
    /// which only a void-typed block admits.
    ///
    /// Never yields a value, so its own type is a fresh metavariable: it stands
    /// wherever a value of any type was wanted and constrains nothing there.
    | TReturn of Name * TypedExpr option
    /// `(def pattern scrutinee ...)` — the binding pattern, its scrutinee, the
    /// rest of the body it was written in, and the arms that stand in for that
    /// body when the pattern does not match.
    ///
    /// Every failure part is an arm by the time it gets here: a written value
    /// is the arm no pattern refines, and a bare clause is the case the pattern
    /// left out, rebuilt. No arms at all is a pattern that cannot fail.
    ///
    /// An arm is the form's other arm exactly as an `if`'s is: it produces the
    /// value of the whole form. It jumps nowhere by itself, so a body that means
    /// to leave an enclosing block writes the `(ret ...)` that does it, and that
    /// `ret` is an ordinary tail-position form there.
    ///
    /// Kept as a node rather than desugared into `TMatch`, so that the sequel
    /// stays where it was written — after the form, in the block the form stands
    /// in. As a match arm's body it would be generated inside a switch section,
    /// which scopes its bindings to the section, and every such `def` in a body
    /// would nest the whole remainder of that body one level deeper.
    | TDefMatch of TypedPattern * TypedExpr * TypedExpr * TDefMatchArm list
    /// A dispatched trait method: the dictionary's type, the method, the
    /// method's type *at this call*, the dictionary, and the arguments.
    ///
    /// The callee's type rides on the node rather than being looked up again,
    /// for the reason `TForeignStaticCall` carries `Await`: by the time
    /// `ColourCheck` and `Codegen` ask whether this call is a yield point, the
    /// trait registry that knew is several passes behind, and the dictionary
    /// type recorded here names the emitted *interface*, which an import alias
    /// may have renamed.
    ///
    /// The whole type and not just the colour, because a `-?->` parameter is
    /// answered by a cell in one of the *arguments* of that arrow rather than
    /// by its head. It is the same thing `TApply` reads off its target, and
    /// this is the one call shape with no target to read it off.
    ///
    /// It is the trait's colour and not the implementation's on purpose. A
    /// dispatched call has to decide whether to await before it knows which
    /// implementation it reached, which is the whole reason a trait's methods
    /// carry one colour between them.
    | TInterfaceCall of HMType * Name * HMType * TypedExpr * TypedExpr list
    /// A call to a trait method, with the trait recorded rather than guessed.
    ///
    /// Every downstream pass reads `TraitRef.Resolved` and none of them
    /// re-derives the trait from the method name. Looking the method name up
    /// across all traits silently picks an arbitrary one when two traits share a
    /// method — which stops being hypothetical the moment `Monad.pure` and an
    /// `Applicative.pure` coexist.
    | TTraitCall of TraitRef * TypedExpr list * (Name * TypedExpr) list
    /// `(dyn ->str 42)` — a value packed into a trait box: trait name, hole
    /// representing the erased implementor type, and the packed expression.
    ///
    /// The hole is a metavariable shared with the packed expression so that
    /// whatever binds the expression's type binds the implementation
    /// dictionary. Replaced during `Lowering` with a `Make` call.
    | TDynPack of Name * HMType * TypedExpr
    | TThrow of TypedExpr
    // Lowered
    | TIsInst of TypedExpr * HMType
    | TIsInstCase of TypedExpr * HMType * Name
    | TCast of TypedExpr * HMType
    | TCaseCast of TypedExpr * HMType * Name
    | TGetField of TypedExpr * Name
    | TTypeEq of TypedExpr * TypedExpr
    /// An array, from its elements: what `#[1 2 3]` is, and the `params`-style
    /// array a call packs a rest argument into.
    | TArrayMake of TypedExpr list
    /// A group of loops produced by `LoopLowering`. Every member is a single
    /// strongly-connected component's worth of tail recursion.
    ///
    /// `TLoop (members, None)` *is* an enclosing function's body: the loop is
    /// emitted directly into that function and `Slots` name its parameters.
    ///
    /// `TLoop (members, Some body)` binds the members as local functions that
    /// are in scope in `body`.
    | TLoop of TLoopMember list * TypedExpr option
    /// `TRecur(depth, index, args)`: a jump back to the top of member `index`
    /// of a `TLoop`, carrying a *complete* argument vector aligned with that
    /// member's `Slots`. `depth` counts loops outwards from the innermost
    /// enclosing one, which is 0. A jump with a depth above 0 stands in tail
    /// position of a nested loop that is emitted inline in the loop it jumps
    /// to, so both run in one C# method.
    | TRecur of int * int * TypedExpr list

    // --- Foreign .NET interop ---
    //
    // All five are resolved against .NET metadata during inference, so each one
    // already knows exactly which member it names. There is no late binding
    // anywhere below this point: the code generator spells out what the type
    // checker chose.

    /// `(.Method target args...)` — an instance method call.
    | TDotMethodCall of TypedExpr * string * TypedExpr list * DotNetMethodMetadata option
    /// `(.-Property target)` — an instance property or field read.
    ///
    /// The last field of this and the next three nodes is the property or
    /// field the checker resolved, as `DotNetMethodMetadata.Member`: on the
    /// generic type definition for a member of a generic type imported with
    /// a signature.
    | TDotPropertyGet of TypedExpr * string * HMType * System.Reflection.MemberInfo option
    /// An instance property or field write, from a `#:set` import: the
    /// receiver, the member's name, and the value. Always void, exactly as
    /// `set!` is.
    | TDotPropertySet of TypedExpr * string * TypedExpr * System.Reflection.MemberInfo option
    /// `(ClassName. args...)` — construction. The string is the *fully
    /// qualified* CLR name, not the alias, so the emitter needs no environment.
    | TNewObject of string * TypedExpr list * DotNetConstructorMetadata option
    /// A static method imported by `import/extern`, as declaring type and name.
    | TForeignStaticCall of string * string * TypedExpr list * DotNetMethodMetadata option
    /// A method of a `#:clr-constraint` trait, at the implementor it was called
    /// on: trait, method, implementor, arguments.
    ///
    /// Emitted as a call to the trait's generated helper —
    /// `Num_Clr.abs<int>(x)` — rather than as `int.Abs(x)` directly, and the
    /// indirection is not free-floating: *some* interface members are
    /// implemented explicitly by *some* primitives, so `int.Abs(x)` compiles
    /// while `int.IsZero(x)` and `byte.Abs(x)` do not. Reached through a
    /// constrained type parameter every member is accessible, which makes one
    /// rule cover every member at every implementor. The JIT inlines the
    /// helper away.
    | TClrMemberCall of string * string * HMType * TypedExpr list
    /// A static field or property read, as `Class.Member` — how an enum value
    /// such as `FileMode.Open` is written.
    | TForeignStaticGet of string * string * HMType * System.Reflection.MemberInfo option
    /// A static property or field write, from a `#:set` import: the declaring
    /// type, the member's name, and the value. Always void.
    | TForeignStaticSet of string * string * TypedExpr * System.Reflection.MemberInfo option
    /// A `#:event` or `#:event-remove` import, applied: the receiver (None for
    /// a static event, which the declaring type names), the declaring type,
    /// the event's name, the event's delegate type, its number of
    /// parameters, the handler, and whether it is added.
    ///
    /// Added, the handler is a Bjolang function, and the node makes the
    /// delegate of the event's type that calls it, adds it, and answers it.
    /// Removed, the handler is that delegate, and the node is void. No
    /// reflection: the delegate is made in the generated C#, so a Native AOT
    /// build keeps the event.
    | TEventHandler of
        receiver: TypedExpr option *
        clrType: string *
        eventName: string *
        delegateType: HMType *
        arity: int *
        handler: TypedExpr *
        add: bool

and TLoopMember =
    { LoopName: Name
      /// Mutable parameter slots. A `TRecur` argument vector is positionally
      /// aligned with this list.
      Slots: (Name * HMType) list
      /// Per-iteration copies of `Slots`, parallel by index. `Body` reads these
      /// rather than the slots so that a closure escaping one iteration cannot
      /// observe the next iteration's values. When the body forms no closure,
      /// each local has its slot's name, and the body reads the slots.
      Locals: Name list
      RetType: HMType
      /// The colour this member is emitted in, when the group is emitted as C#
      /// local functions rather than as a `while`.
      ///
      /// A loop member is the one function-shaped thing with no arrow of its
      /// own — its parameters are `Slots` and its result is `RetType`, and the
      /// arrow it came from was dissolved when `LoopLowering` recognised the
      /// recursion. So the colour is recorded here rather than read off a type,
      /// which is the only thing that made this case cost more than a binding's.
      ///
      /// One colour per *group*, not per member: members of a group jump to one
      /// another, so a suspending one makes suspenders of them all, and a merged
      /// loop is a single C# method besides.
      ///
      /// Unread when the group is inlined. A `while` runs in the enclosing
      /// member and takes its colour, which is the case this field does not
      /// describe.
      Effect: Effect
      Body: TypedExpr }

and TMatchClause =
    { Pattern: TypedPattern
      Guard: TypedExpr option
      Body: TypedExpr }

/// One arm of a `def`: the pattern it matches the scrutinee against, and what
/// the whole form produces when it does.
///
/// There is no `Guard` field beside the pattern, unlike `TMatchClause`: a
/// `#:when` is a second way to fail an arm, and an arm that can fail without
/// another arm catching what it let through is what exhaustiveness exists to
/// refuse. Write the test as a pattern, or as an `if` in the arm's body.
and TDefMatchArm =
    { Pattern: TypedPattern
      Body: TypedExpr }

/// The parameters of a function-shaped local binding — a body-local `defun`, a
/// named `let`, a lowered loop member.
///
/// A local `defun` takes the same argument grammar a top-level one does, so it
/// needs the same three pieces `TDefun` carries. A binding that is not a
/// function has `noParams`.
and LocalFun =
    { /// Every parameter, in the order the value's `TFun` lists their types:
      /// mandatory first, then keyword, then rest.
      Params: Name list
      /// Keyword parameters with their defaults, as `TDefun` records them.
      KeywordArgs: (Name * HMType * TypedExpr) list
      /// The rest parameter and its *element* type.
      RestArg: (Name * HMType) option }

/// Which trait a `TTraitCall` invokes, and — once the solver has said so —
/// which implementation.
///
/// `Holes` are the metavariables standing for the trait's constructor variable,
/// one per occurrence in the method's signature. For a trait whose implementor
/// takes no arguments there is exactly one and it *is* the implementor type.
/// Resolution reads their pruned heads; because they are shared with the
/// surrounding expression, anything that later pins one of them — an argument,
/// an enclosing call, a declared return type — pins the implementation.
and TraitRef =
    { Trait: Name
      Method: Name
      Holes: HMType list
      /// The method's type at this call, as instantiation left it.
      ///
      /// What a `-?->` parameter was instantiated to lives here and nowhere
      /// else. Unification binds the cell in *this* type; the argument that
      /// bound it kept its own arrow, so a callee type rebuilt out of the
      /// arguments cannot tell a parameter the trait let choose from one it
      /// declared `-bjo->`.
      MethodType: HMType
      /// The member's own `(where ...)` constraints, instantiated with the
      /// same substitution as `MethodType`. Empty for the ordinary member.
      /// `Lowering` builds one dictionary argument per entry, and constraint
      /// collection propagates them to an enclosing generic function.
      MemberConstraints: TraitConstraint list
      mutable Resolved: (string * HMType list) option }

/// How a trait is compiled.
///
/// Derived, not declared: a trait whose implementor is written applied to
/// arguments — `(def/trait (Monad (%m %a)) ...)` — is `InlineTrait`; anything
/// else is `InterfaceTrait`.
type TraitKind =
    /// A C# `interface`, an `Instance` singleton, `_dict_*` parameters for
    /// generic receivers. Unchanged, and nothing about it is removed.
    | InterfaceTrait
    /// No interface, no dictionary, no dynamic dispatch. There is no valid C#
    /// interface for `Monad<M>`, which is exactly why this kind exists.
    | InlineTrait

/// A trait signature that mentions the trait's constructor variable *applied*.
///
/// `HMType` deliberately has no case for this: `m` appears applied to two
/// different arguments in `bind`, and adding it would make the unifier
/// higher-order. `TplType` lives only in the registry and is eliminated by
/// instantiation before inference ever sees a trait method's type.
///
/// Invariant: a `TplType` never reaches `unify`, `generalize` or `Codegen`.
type TplType =
    | TplCon of Name * TplType list
    /// The trait's constructor variable, applied to these arguments.
    | TplHole of TplType list
    | TplVar of Name
    /// Carries an effect for the same reason `TFun` does: a trait method's
    /// signature is published, and an arrow inside one that lost its effect on
    /// the way through the registry would come back out as `ESync`.
    | TplFun of TplType list * TplType * Effect
    | TplTuple of TplType list

/// What a binding that is not a function carries in place of parameters.
let noParams: LocalFun = { Params = []; KeywordArgs = []; RestArg = None }

/// Only mandatory parameters — a named `let`, a loop member, or a local `defun`
/// that was written without keyword or rest arguments.
let onlyParams (names: Name list) : LocalFun =
    { Params = names; KeywordArgs = []; RestArg = None }

/// The target of an `impl`, kept as a pattern rather than a bare head name.
///
/// The trait's constructor variable abstracts over the *trailing* `HoleArity`
/// arguments; everything before them is fixed by the impl and becomes an
/// impl-level type variable.
///
///     (impl (Monad (List %a))      ...)   Ctor = "List",   FixedPrefix = []
///     (impl (Monad (Result %e %a)) ...)   Ctor = "Result", FixedPrefix = ['e]
type ImplTarget =
    { Ctor: Name
      /// The key the implementation is filed under: see `implKey`.
      Key: string
      /// For `(impl (Eq Banana) #:via int)`, the type whose implementation
      /// this one is: `int`, over this one's type variables. Such an
      /// implementation has no class of its own; its dictionary is the via
      /// type's, which is the same value at run time.
      Via: HMType option
      FixedPrefix: HMType list
      HoleArity: int
      /// What the impl demands of its own type variables — the `(where ...)` of
      /// a conditional impl. `(impl (->str (List %a)) (where (->str %a)))`
      /// records `->str` at `'a`.
      ///
      /// Every target here is a bare `TVar` naming one of `FixedPrefix`'s
      /// variables, which is what makes evidence construction terminate: the
      /// type a constraint is discharged at is always a proper subterm of the
      /// type the impl was selected for.
      Constraints: TraitConstraint list }

/// The constructor key a **blanket** impl is filed under — one written at a bare
/// type variable, `(impl (Discard %a) ...)`, which applies at any type with
/// no impl of its own.
///
/// `*` is deliberately not a legal constructor name, so this cannot collide with
/// a real one in `ImplTargets`, `Implementations` or `InlineMethods`, where it
/// is the blanket's key. It is spelled `Blanket` in the C# class name; see
/// `implClassName`.
[<Literal>]
let BlanketCtor = "*"

/// The constructor key the implementations for function types are filed
/// under: `(impl (Written Procedure) ...)` implements `Written` for every one.
///
/// A function type has no head to file an implementation by, and it is given
/// one head for all of them: an implementation cannot call a value of a
/// function type it does not know, so there is nothing it could do for one
/// arity or one colour that it could not do for all. The target is
/// `(Procedure %f)`, `%f` standing for the function type, and `Procedure` is
/// erased: a value of it is the delegate itself.
///
/// A blanket implementation does not reach a function type. A blanket answers
/// by what .NET says about a value, and of a delegate .NET says nothing a trait
/// should repeat: `=` on two functions would compare references.
[<Literal>]
let ProcedureCtor = "Procedure"

/// The constructor key a tuple of this arity is filed under.
///
/// `TTuple` has no head constructor, so an implementation for it has nothing to
/// be keyed by and `tryResolveWanted` could never reach one. A synthetic key
/// keeps tuples inside the machinery every other type already uses —
/// `ImplTargets`, `InlineMethods`, the impl class's C# name, the metadata — in
/// place of a second resolution path that every trait after `Eq` would have to
/// duplicate.
///
/// Arity is part of the key because a pair and a triple are different types
/// needing different implementations.
let tupleCtor (arity: int) : Name = Name.ofString $"Tuple%d{arity}"

let isTupleCtor (ctor: Name) =
    let ctor = Name.text ctor
    ctor.StartsWith "Tuple" && ctor.Length > 5 && ctor.Substring 5 |> Seq.forall System.Char.IsDigit

/// The key an implementation target is filed under, or `None` for a target no
/// implementation may be written at.
let implCtorKey (targetType: HMType) : Name option =
    match targetType with
    | TCon(name, _) -> Some name
    | TVar _ -> Some(Name.ofString BlanketCtor)
    | TTuple args -> Some(tupleCtor args.Length)
    | _ -> None

/// The key of an implementation whose target is the head `ctor` applied to
/// distinct type variables: the head's key itself. Most implementations are
/// of this kind, and their C# names are the head's.
let genericImplKey (ctor: Name) : string = Name.text ctor

/// The key an implementation is filed under in `ImplTargets`,
/// `Implementations` and `InlineMethods`, and that `TraitRef.Resolved` names.
///
/// The head is not enough: `(List int)` and `(List string)` have one head and
/// are two implementations. So a target that is not its head applied to
/// distinct type variables has its arguments in the key too, with the type
/// variables numbered in order of first appearance: `List(int)`,
/// `Pair(%0 %0)`. A parenthesis cannot be part of a constructor name, so no
/// such key is also a head's key.
let implKey (targetType: HMType) : string option =
    match implCtorKey targetType with
    | None -> None
    | Some ctor ->
        let args =
            match targetType with
            | TCon(_, args)
            | TTuple args -> args
            | _ -> []

        let vars = args |> List.choose (function TVar v -> Some v | _ -> None)

        if vars.Length = args.Length && (List.distinct vars).Length = vars.Length then
            Some(genericImplKey ctor)
        else
            let mutable numbering = Map.empty

            let rec text (t: HMType) =
                match t with
                | TVar v ->
                    match Map.tryFind v numbering with
                    | Some n -> $"%%%d{n}"
                    | None ->
                        let n = numbering.Count
                        numbering <- Map.add v n numbering
                        $"%%%d{n}"
                | TMeta { Value = Some inner } -> text inner
                | TCon(name, []) -> Name.text name
                | TCon(name, xs) -> "(" + String.concat " " (Name.text name :: List.map text xs) + ")"
                | TTuple xs -> "(" + String.concat " " (Name.text (tupleCtor xs.Length) :: List.map text xs) + ")"
                | TFun(xs, ret, _) -> "(-> " + String.concat " " (List.map text (xs @ [ ret ])) + ")"
                | TAssoc(traitName, assocName, inner) -> $"(assoc %s{Name.text traitName} %s{Name.text assocName} %s{text inner})"
                | other -> $"%A{other}"

            Some(Name.text ctor + "(" + String.concat " " (List.map text args) + ")")

/// A key and its arguments, put back together as the type they came from.
let implTargetType (ctor: Name) (args: HMType list) : HMType =
    match args with
    | [ functionType ] when Name.text ctor = ProcedureCtor -> functionType
    | _ -> if isTupleCtor ctor then TTuple args else TCon(ctor, args)

/// The head implementations are looked up by at `t`, a pruned type, and the
/// arguments it is applied to: a tuple's arity key, and `Procedure` applied to
/// the function type for a function type. `None` for a type with no head yet.
///
/// A number type with a unit has its carrier's implementations.
let rec implHeadOf (t: HMType) : (Name * HMType list) option =
    match t with
    | TNum(carrier, _) -> implHeadOf carrier
    | TCon(ctor, args) -> Some(ctor, args)
    | TTuple args -> Some(tupleCtor args.Length, args)
    | TFun _ -> Some(Name.ofString ProcedureCtor, [ t ])
    | _ -> None

type TDecl =
    | TImport of ImportSpec list * Range
    /// A second spelling of an existing binding or macro. It emits no C# of its
    /// own: the alias resolves to the original, which is what codegen names.
    ///
    /// The resolution is `None` for an alias of a macro, which is a parse-time
    /// name with no binding behind it.
    /// TAlias (VisibleName, Resolution, Range)
    | TAlias of Name * ImportAlias option * Range
    | TExport of Name list * Range
    | TReExport of Name list * Range
    | TModule of Name * TDecl list * Range
    | TDef of Name * TypedExpr * HMType * Range
    | TDefTuple of Name list * TypedExpr * HMType * Range
    /// `(def pattern scrutinee)` at the top level: the pattern, the value it
    /// destructures, and every name it binds with the type it binds at.
    ///
    /// The binders are carried beside the pattern rather than read back out of
    /// it, because that is the list the module class is emitted from — one
    /// static field each, in this order — and a field needs a type whether or
    /// not the pattern node it came from still has one after lowering.
    | TDefPattern of TypedPattern * TypedExpr * (Name * HMType) list * Range
    | TDefMutable of Name * TypedExpr * HMType * Range
    | TDefun of Name * Name list * (Name * HMType) list * (Name * HMType * TypedExpr) list * (Name * HMType) option * HMType * Effect * TypedExpr * Range
    //          name     tyArgs          mandatoryArgs           keywordArgs(name,type,default)      restArg(name,elemType)       retType  effect  body       range
    | TType of TypeDef list * Range
    | TTypeRec of TypeDef list * Range
    //         name     implementorVar  kind        holeArity  assocTypes    signatures
    | TTrait of Name * Name * TraitKind * int * Name list * Map<Name, HMType> * Range
    //        traitName  kind        holeArity  targetType  assocBindings           dictFields              methods
    | TImpl of Name * TraitKind * int * HMType * (Name * HMType) list * (Name * HMType) list * TDecl list * Range
    /// TExtern (VisibleName, Origin, Type, Range). The origin's module is
    /// filled in by then, so it is never `""`.
    | TExtern of Name * ImportAlias * FType * Range
    /// `(import/extern ...)` and `(import/class ...)`. Both are pure
    /// environment entries: every use site has already been resolved into a
    /// `TForeignStaticCall`, `TNewObject` or `TDotMethodCall`, so neither emits
    /// any C# of its own.
    | TImportExtern of ClrExternInfo list * Range
    | TImportClass of ClrClassInfo list * Range

/// Where a checked declaration was written.
///
/// The untyped `Ast.declRange` answers the same question about the same
/// declaration, and the whole-module checks that run after inference need it
/// too: each reports per declaration, and a failure has to be able to say which
/// one it was about even when the message it raised carries no location.
let tdeclRange (decl: TDecl) : Range =
    match decl with
    | TImport(_, r)
    | TAlias(_, _, r)
    | TExport(_, r)
    | TReExport(_, r)
    | TModule(_, _, r)
    | TDef(_, _, _, r)
    | TDefTuple(_, _, _, r)
    | TDefPattern(_, _, _, r)
    | TDefMutable(_, _, _, r)
    | TDefun(_, _, _, _, _, _, _, _, r)
    | TType(_, r)
    | TTypeRec(_, r)
    | TTrait(_, _, _, _, _, _, r)
    | TImpl(_, _, _, _, _, _, _, r)
    | TExtern(_, _, _, r)
    | TImportExtern(_, r)
    | TImportClass(_, r) -> r

type FunMeta = {
    MandatoryCount: int
    KeywordParams: (Name * HMType) list   // keyword name, type
    RestParam: HMType option                // element type of rest array
}

type Scheme = Scheme of Name list * TraitConstraint list * HMType

/// A scheme's variables that are types: a call's type arguments, in order.
/// Its unit variables are quantified beside them and are no type arguments.
let schemeTypeVars (Scheme(vars, _, t)) : Name list =
    match unitVarsOf t with
    | [] -> vars
    | unitVars -> vars |> List.filter (fun v -> not (List.contains v unitVars))

type Binding = { Scheme: Scheme; IsMutable: bool }

/// The body of one `impl` method, kept for splicing into call sites.
///
/// The body is the **untyped** `Expr`, never the typed one. `HMType` contains
/// mutable `TMeta` cells that are not meaningfully serializable, and
/// re-inferring at the call site is precisely what gives the method a type its
/// trait signature could not express.
type InlineTemplate =
    { /// The mandatory parameters.
      Params: Name list
      /// The keyword parameters, in the order they were declared. Empty for a
      /// trait method's template.
      Keywords: Name list
      /// The default of each keyword parameter, as written, in the order of
      /// `Keywords`. A default may read the parameters before it.
      Defaults: Lazy<Expr list>
      /// Lazy because one read back from an assembly's metadata is parsed
      /// when it is first spliced: a module imports hundreds and uses a few.
      Body: Lazy<Expr>
      /// Free name -> the name to emit for it. Computed where the origin
      /// module's environment is available, applied after inference.
      Qualification: Map<Name, Name>
      OriginModule: string
      /// Written `#:inline`: copied at every plain call that may take a copy,
      /// not only at a call given a known function. See `TraitInline`.
      Inline: bool
      /// Read back from a dependency's metadata, qualified where it was
      /// written, rather than this module's own.
      Imported: bool }

/// The `Defaults` of a template with no keyword parameters.
let noDefaults: Lazy<Expr list> = Lazy<_>.CreateFromValue []

/// A trait that *is* a .NET interface.
///
/// Such a trait has no implementations and no dictionary: a constraint on it
/// becomes a C# `where` clause, and is discharged by asking the runtime whether
/// the implementor implements the interface. See `Docs/Numerics.org`.
type ClrConstraintInfo =
    { /// The interface, without the arity mark: `System.Numerics.INumber`.
      InterfaceName: string
      /// The arguments as the `def/trait` wrote them, over the trait's own
      /// variables. Kept rather than assumed to be `[implementor]`, because
      /// `IAdditionOperators` takes three and `IComparisonOperators`' last one
      /// is `bool` — not every argument is the implementor.
      Args: HMType list
      /// Trait method name -> the interface member it dispatches to.
      ///
      /// Whether the member is static is *reflected* at the declaration rather
      /// than written: it is a fact the metadata already holds, so asking the
      /// source to restate it only creates a way to be wrong.
      Members: Map<Name, ClrMemberBinding> }

/// What a trait method of a CLR-constraint trait compiles to.
and ClrMemberBinding =
    { MemberName: string
      /// `T.Abs(x)` against `x.CompareTo(y)`. The generic-math members are
      /// static abstract; `IComparable`'s one is an ordinary instance method,
      /// and takes its receiver from the method's first argument.
      IsStatic: bool }

// Metadata resolution callbacks
type TraitInfo =
    { ImplementorVar: Name
      AssociatedTypes: Name list
      /// Ordinary first-order signatures. Populated for `InterfaceTrait` only,
      /// and left exactly as it was — that path must not regress.
      Signatures: Map<Name, HMType>
      Kind: TraitKind
      /// How many arguments the implementor is written applied to. Zero for an
      /// `InterfaceTrait`.
      HoleArity: int
      /// Signature templates. Populated for `InlineTrait` only.
      Templates: Map<Name, TplType>
      /// Default method bodies, by method name, as written in the `def/trait`.
      ///
      /// Untyped `DDefun`s, and deliberately never checked here. `impl`
      /// splices one in for a method the impl leaves out, and the ordinary
      /// definition-site check then runs it against *that* impl's instantiation
      /// of the signature. So a single default body may mean a different thing
      /// at each implementor — which is the whole point when the body resolves
      /// an overloaded foreign method from its argument types.
      Defaults: Map<Name, Decl>
      /// The .NET interface this trait stands for, if it stands for one.
      ///
      /// `Some` makes the trait a closed world: there is nothing to implement,
      /// so `impl` is refused, no interface is emitted, and a constraint on
      /// it costs no parameter.
      ClrConstraint: ClrConstraintInfo option

      /// Each member's own `(where ...)` constraints, by method name — empty
      /// for a trait whose members carry none, which is nearly all of them.
      ///
      /// Kept in the trait declaration's own variable space: the target is
      /// the member's type variable (`TVar 's`), and a pin's type may name
      /// the trait's associated types as bare `TVar`s (`'added`), resolved to
      /// `TAssoc` projections at each use the way the signatures themselves
      /// are.
      MemberWheres: Map<Name, TraitConstraint list>

      /// The trait's own `(where ...)`: the traits every implementor of this
      /// one also implements. Each target is the implementor variable,
      /// `TVar 'a` for `(def/trait (Ord %a) (where (Eq %a)))`. See
      /// `withSuperclasses`.
      Superclasses: TraitConstraint list

      /// Dynamic safety (boxability) verdict for `(dyn Trait ...)`.
      ///
      /// Derived directly from signatures and never serialized. Evaluated on
      /// trait creation and import.
      DynSafe: Result<unit, string> }


/// An item of a grammar, with its types resolved. See `Ast.GItem`, which this
/// mirrors, and `Docs/Grammar-design.org`.
///
/// A type here can hold the grammar's parameters as `TVar`. The matcher puts
/// the type arguments of the expected type in their place.
type GrammarItem =
    | GrType of HMType
    | GrSpliceOnly of HMType
    | GrKeyword of Name
    | GrList of Name option * GrammarElement list
    | GrVec of GrammarElement list
    | GrOpt of GrammarItem
    /// The case names are keys.
    | GrOr of (Name * GrammarItem) list
    | GrEach of (Name * GrammarItem) list

and GrammarElement =
    { Label: Name option
      Item: GrammarItem
      Rep: Ast.GRep
      Range: Range }

/// What a production is read as.
type GrammarShape =
    /// A union. Each alternative is a case, by key.
    | GsUnion of (Name * GrammarItem) list
    /// An alias: a literal of the production is a literal of the item.
    | GsAlias of GrammarItem
    /// A record read from a nested list or vec: the item is that list.
    | GsNested of GrammarItem
    /// A record read in place, from the elements around it.
    | GsSequence of GrammarElement list
    /// `(T #:check f)`: an atom of type `T`, given to `f` when the literal is
    /// compiled. The check's binding as the code that uses the grammar reaches
    /// it, and the module that declares it.
    | GsChecked of HMType * Name * string

/// One production of a grammar, by the key of its type.
type GrammarProduction =
    { /// The name source wrote, for messages.
      Name: Name
      /// The grammar it is part of, as source wrote it.
      Grammar: Name
      /// The parameters, as `'a`.
      TypeParams: Name list
      Shape: GrammarShape
      Range: Range }

/// Code that may use an `#:opaque` type's representation, by the key of the
/// module that wrote it.
///
/// A scope is stored with the type rather than the declaring module being
/// assumed, so that a type can later name more of its code than its own module:
/// a companion module, or a whole package.
type AccessScope =
    /// The module with this key.
    | ScopeModule of string
    /// The module with this key and every module under it: `BjoMod.std` is the
    /// standard library, `BjoMod.std.datetime` is `(std datetime)` together with
    /// `(std datetime clr)`.
    | ScopeTree of string

/// A set of binding names whose membership is decided one name at a time, the
/// first time the name is asked about, and then kept.
///
/// - For a test that is cheap per name but would be costly over every binding
///   in scope, when only a few names are ever asked about.
/// - Safe to ask from several threads; `decide` may then run twice for a name.
/// - Equality is by reference.
[<Sealed>]
type NameTest(decide: Name -> bool) =
    let answers = System.Collections.Concurrent.ConcurrentDictionary<Name, bool>()

    /// Holds no name.
    static member Empty = NameTest(fun _ -> false)

    /// Whether the set holds `name` exactly as given.
    member _.Contains(name: Name) : bool =
        Cache.getOrAdd answers name decide

    /// Whether the set holds `name`, as it is or as written. See
    /// `Naming.namedIn`.
    member this.Names(name: Name) : bool =
        this.Contains name || this.Contains(Name.ofString(Naming.writtenName (Name.text name)))

/// The keys of the `TraitRegistry` maps that are keyed by more than one part.
///
/// - Struct records and not tuples, for speed. The maps are `ChampMap`s,
///   which hash and compare a key through its `IEquatable`. F# generates that
///   for a struct record, and it compares a name as an int. A tuple compares
///   its fields through `obj`, which boxes each name.
/// - A key's hash includes the hash of its string, which .NET randomizes per
///   process. Iterating a map keyed by these follows no stable order: sort by
///   text before output (see `Name`).
[<RequireQualifiedAccess>]
module RegistryKey =
    /// An implementation: its trait and its impl key (`implKey`).
    [<Struct>]
    type Impl = { Trait: Name; Key: string }

    /// The implementations of a trait at a head: the trait and the head key
    /// (`implCtorKey`).
    [<Struct>]
    type Head = { Trait: Name; Head: Name }

    /// The inline template of one method of one implementation.
    [<Struct>]
    type Inline = { Trait: Name; Method: Name; Key: string }

    let impl (traitName: Name) (key: string) : Impl = { Trait = traitName; Key = key }

    let head (traitName: Name) (head: Name) : Head = { Trait = traitName; Head = head }

    let inlined (traitName: Name) (methodName: Name) (key: string) : Inline =
        { Trait = traitName; Method = methodName; Key = key }

type TraitRegistry =
    { LocalTypes: Set<Name>
      Traits: Map<Name, TraitInfo>
      /// Method name -> owning trait. `infer` recognizes a trait method in
      /// application position through this, instead of searching every trait's
      /// signature map and taking whichever matched first.
      TraitMethods: Map<Name, Name>
      // Maps (TraitName * ImplKey) -> (GenericTargetType * Map<AssociatedTypeName, HMType>)
      // The GenericTargetType preserves TVars (e.g. TCon("List", [TVar "'a"]))
      // so `Unification.associatedTypeAt` can substitute them when given a
      // concrete type.
      // `ImplsByHead` finds the keys from a head.
      Implementations: ChampMap<RegistryKey.Impl, HMType * Map<Name, HMType>>
      /// The same implementations, as target *patterns*.
      ImplTargets: ChampMap<RegistryKey.Impl, ImplTarget>
      /// The keys of the implementations of a trait at a head, by trait and
      /// head key (`implCtorKey`). A type is looked up here by its head, and
      /// the implementations found are then matched against its arguments.
      ImplsByHead: ChampMap<RegistryKey.Head, string list>
      /// Blanket impls, by trait: the one that applies when the exact head
      /// constructor has none of its own.
      ///
      /// At most one per trait, which is what keeps this a `Map` and not a list
      /// of patterns needing a specificity order. Two levels — exact head, then
      /// blanket — is all the overlap there is, so the "which is more specific"
      /// question that makes general specialization hard never arises: a
      /// candidate either matches the head exactly or it is the blanket.
      BlanketImpls: Map<Name, ImplTarget>
      /// Which module each trait was *declared* in: the orphan rule asks it. A
      /// trait read back from a `.dll` is registered under the module it was
      /// read from, and a facade's re-export is put back with the module that
      /// declared it (`Pipeline`).
      TraitOrigins: Map<Name, string>
      /// The traits of linked modules, which this module does not import. They
      /// are registered so that a body of another module that calls one of
      /// their methods checks here, and so that their implementations are
      /// known. Source does not see them: their methods are not bound, and a
      /// rule about a method in scope does not apply to them.
      LinkedTraits: Set<Name>
      /// Implementations read back from a compiled module whose trait is not
      /// registered yet, by trait key. `CheckDecl` checks them when the trait
      /// is registered, by an import or as a linked trait. One whose trait is
      /// never registered is not usable in this module, and is left out.
      PendingImpls: Map<Name, Decl list>
      /// The pin equations in force while a constrained member's body is
      /// checked — the *given* equalities its `(where ...)` grants.
      ///
      /// Each entry reads "the associated type `assoc` of `trait` at
      /// `implementor` is `type`": `("Iterable", "elem", ?s, %a)` while the
      /// body of an `add-all!` whose where pins `#:elem` is checked at an
      /// impl where `%added = %a`. `Unification.prune` consults these where
      /// it would otherwise leave a projection standing, which is what lets
      /// the body unify `(assoc Iterable elem %s)` with the concrete element
      /// type no ordinary unifier could equate.
      ///
      /// Empty outside those bodies; matched by rigid variable name or by
      /// metavariable identity, never structurally.
      PinnedAssocs: (Name * Name * HMType * HMType) list
      /// Inlineable method bodies, keyed `TraitName * MethodName * ImplKey`.
      ///
      /// The implementation is part of the key on purpose: `(TraitName,
      /// MethodName)` alone collides between `Monad for List` and `Monad for
      /// Option`, and the second registration would silently win.
      InlineMethods: ChampMap<RegistryKey.Inline, InlineTemplate>
      /// The bodies of constrained generic functions, keyed by name.
      ///
      /// `Monomorphise` copies one of these per ground instantiation a call
      /// site asks for, which needs the body rather than the signature — so a
      /// function reached through a `.dll` is only specialisable if its body
      /// travelled too.
      ///
      /// An `InlineTemplate` and not a record of its own, because a body
      /// spliced into another module needs exactly the same four things
      /// whichever pass splices it: the parameter names, the untyped body, the
      /// module it was written in, and what its free names have to be emitted
      /// as there.
      ConstrainedBodies: Map<Name, InlineTemplate>
      /// The copies `Monomorphise` made of functions written `#:inline`. Each
      /// copy's body is in `ConstrainedBodies` under the copy's name, and
      /// `TraitInline` copies it into each call to the copy. The function
      /// itself is not copied into its calls, which pass dictionaries.
      InlineCopies: Set<Name>
      /// This module's functions written `#:no-inline`. Their C# methods are
      /// marked `MethodImplOptions.NoInlining`, so that .NET keeps their calls
      /// calls too.
      NotInlined: Set<Name>
      Aliases: Map<Name, Name list * HMType>
      /// The `(Newtype T)` types, by key: their parameters and what each is at
      /// run time. Unlike an alias, a newtype is a type of its own to the
      /// checker; only code generation looks through it. See `eraseNewtypes`.
      Newtypes: Map<Name, Name list * HMType>
      /// Visible name of a value -> what it is really a spelling of: a def, a
      /// macro, a constructor or a trait method.
      ///
      /// Populated by import modifiers, by `(:alias ...)`, and by every plain
      /// imported binding — a plain import is the degenerate alias whose
      /// visible name and original agree, and recording it is what lets an
      /// `(:alias ...)` of an imported name find the module its origin lives
      /// in.
      ///
      /// On the registry rather than beside it on `Env`, because type
      /// resolution, constructor resolution and trait lookup are all handed a
      /// registry and nothing else. Not to be confused with `Aliases` above,
      /// which is the table of `type` aliases.
      ImportAliases: Map<Name, ImportAlias>
      /// Visible name of a union case -> the key of every case it is a
      /// spelling of. Two unions may each have a case of one name, and
      /// `ImportAliases` keeps one of them; with two or more here, which one a
      /// use means is decided by its type (`InferExpr.caseCandidates`).
      CaseSpellings: Map<Name, Name list>
      /// Visible name of a type -> the type it is a spelling of, always with
      /// `Kind = AliasType`. Apart from `ImportAliases` because a type name is
      /// in a namespace of its own: an imported union case may have the name
      /// of an imported type, and one must not replace the other. A record or
      /// a newtype is constructed by its name, which is then also in
      /// `ImportAliases`, as an `AliasConstructor`.
      TypeSpellings: Map<Name, ImportAlias>
      /// Visible name of a trait -> the trait it is a spelling of, always
      /// with `Kind = AliasTrait`, for the same reason.
      TraitSpellings: Map<Name, ImportAlias>
      Records: Map<Name, Name list * (Name * HMType) list>
      /// Every record type declaring a given field name.
      ///
      /// A list rather than a single owner: construction names its type, but
      /// `record-ref` and `record-set` still have to fall back to the field
      /// name when the target's type has not been resolved yet. Keeping only
      /// the last owner made a shared field name silently resolve to whichever
      /// type happened to be declared last.
      RecordFields: Map<Name, Name list>
      /// Record type -> the names of its `#:mutable` fields, in declaration
      /// order. Absent for a record that has none.
      ///
      /// Three things read it, and they are why it is keyed by type rather than
      /// folded into `Records`: `record-set!` asks whether the field it is
      /// writing is writable at all; the value restriction asks whether
      /// constructing this type allocates a cell; and code generation asks
      /// which fields have to leave the emitted record's positional parameter
      /// list, since a positional parameter is init-only. `Records` answers
      /// "what type is this field", which is a different question consulted in
      /// unification, and none of these three want to disturb it.
      MutableRecordFields: Map<Name, Name list>
      /// Union type name -> (type parameters, cases as (caseName, payload
      /// types)).
      ///
      /// `registerTypeDefs` registers each case as a constructor binding,
      /// which gives the constructor's type and not which cases a union has.
      /// Code generation and the exhaustiveness check need the cases.
      Unions: Map<Name, Name list * (Name * HMType list) list>
      /// The productions of every grammar, by the key of the type each one
      /// declares. A quoted literal where one of these types is expected is
      /// read by the production. See `InferExpr.matchGrammar`.
      Grammars: Map<Name, GrammarProduction>
      /// Classes brought in by `import/class`, keyed by alias.
      ///
      /// Each one is *also* registered in `Aliases`, so that a signature may
      /// name it. This map is what the expression side needs: which CLR type an
      /// alias stands for, and what its constructor is declared to throw.
      ClrClasses: Map<Name, ClrClassInfo>
      /// Static methods brought in by `import/extern`, keyed by the Bjolang
      /// name they were bound to.
      ClrExterns: Map<Name, ClrExternInfo>
      /// The module whose `import/extern` bound each name in `ClrExterns`:
      /// for one read from a `.dll`, the module that published it. What the
      /// REPL asks to find a foreign import's doc; nothing emitted depends on
      /// it.
      ExternOrigins: Map<Name, string>

      /// `#:opaque` type key -> the code that may use its representation.
      ///
      /// Every opaque type the compilation knows is here, the module's own and
      /// imported ones alike: an importer registers the representation like any
      /// other, so that a body the declaring module published — an inline
      /// template, a constrained generic — can be checked where it lands. Every
      /// construction, field access, pattern and exhaustiveness check on one
      /// asks `TypeEnv.representationVisible` with the module of the code doing
      /// it.
      OpaqueTypes: Map<Name, AccessScope list>

      /// Type key -> the .NET exception types a value of it holds, from
      /// `#:carries` on its definition. The module's own and imported ones
      /// alike. `RaiseGraph` reads it for `raise-err` of an `Err` of the type.
      CarriedExceptions: Map<Name, string list>

      /// Case key of an `#:opaque` union -> the type key it belongs to.
      ///
      /// A case is a binding like any constructor, and a reference to one has
      /// no type to ask about until it is looked up, so this is the direction
      /// the check needs.
      OpaqueCases: Map<Name, Name>

      /// Names whose call parks the thread it runs on.
      ///
      /// Three sources, and the set exists because they have to be asked as
      /// one: the builtins `Prelude.blockingBuiltins` names, the aliases an
      /// `import/extern` marked `#:blocking`, and the *imported* definitions a
      /// dependency published as reaching one of those.
      ///
      /// The third is what makes the lint work at all. A module sees its
      /// dependencies as signatures, so without it `(read-line p)` inside a
      /// bjoroutine is a call to an opaque extern and the graph stops there —
      /// which is exactly the call worth reporting.
      BlockingNames: Set<Name>

      /// The names whose call waits for another thread: the builtins
      /// `Prelude.waitingBuiltins` names, and the imported definitions a
      /// dependency published as reaching one of those. A subset of
      /// `BlockingNames`. The check of module initialisers uses it: a module's
      /// initialiser that waits for a thread which uses the module is a
      /// deadlock.
      WaitingNames: Set<Name>

      /// The conditions each imported definition can raise, as a dependency
      /// published them (`RaisingDefs`), by the name the origin published.
      /// Read by `RaiseGraph`, which resolves a renamed import back through
      /// `ImportAliases`.
      RaisingNames: Map<Name, string list>

      /// The type parameters that an imported generic function uses at run
      /// time, by index and name, keyed by the function's origin module and
      /// name. See `ClrConstraints.runTimeParams`.
      RunTimeTypeParams: Map<string * Name, (int * Name) list>

      /// The functions of the module being checked whose signature has
      /// `#:non-blocking`: a call of one does not park its thread. The lint
      /// of a call that parks does not go into them, and they are not
      /// published as blocking.
      NonBlockingNames: Set<Name>

      /// The positions of the parameters that a function runs on a thread
      /// that runs no fibers, from `#:elsewhere param`.
      ///
      /// - A position is counted from the last positional parameter, which
      ///   is 0: a call of a constrained function has dictionaries before
      ///   the arguments that source wrote.
      /// - Keyed by the function's origin module and name. A function of the
      ///   module being checked has the origin module "".
      ElsewhereParams: Map<string * Name, int list>

      /// Written name -> the name its suspending copy is emitted under, for
      /// every `defbjouble` in scope.
      ///
      /// Both halves are ordinary definitions by the time anything downstream
      /// sees them; this is the only record that they are two faces of one
      /// name, and it is what call-site selection reads. Imported entries are
      /// in it too — a `defbjouble` in the prelude has to be selectable from
      /// every module that imports it, which is the whole point of the port
      /// surface being written this way.
      DoubleDefs: Map<Name, Name>

      /// The emitted names of definitions the compiler *generated* rather than
      /// read: the suspending copy every `-?->` signature asks for.
      ///
      /// Only diagnostics need this, and they need it badly. A generated copy
      /// shares the source ranges of the definition it was copied from, so a
      /// failure in one is reported at a line where, as written, nothing is
      /// wrong — the call that cannot be coloured only becomes a yield point in
      /// the copy. Without knowing which definitions are copies there is no way
      /// to say so, and a `defbjouble`'s hand-written half must not be told it
      /// was generated.
      GeneratedCopies: Set<Name>

      /// Of those, the ones nobody asked for by name: the copy given to a
      /// `defun` because its call graph reaches a `defbjouble`.
      ///
      /// Kept apart from the declared ones because the two fail differently. A
      /// `-?->` copy that cannot be coloured is an error — the author wrote the
      /// arrow and is owed an answer. An inferred copy is the compiler's own
      /// idea, so one that cannot be coloured is dropped, and the call keeps the
      /// ordinary copy and the parking warning it already had. Erroring there
      /// would be blaming the author for a decision they did not make.
      InferredCopies: Set<Name>

      /// Definitions whose *signature* is written `-bjo->`, so `defbjo` was not
      /// a choice their author made.
      ///
      /// `(: broken Filter)` over a `Filter` that is a `-bjo->` alias must be
      /// defined with `defbjo` — a `defun` there is an error. Anything asking
      /// "did this need to suspend?" has to leave those alone, or it recommends
      /// a rewrite the next pass rejects.
      ColourDeclared: Set<Name>

      /// Bindings with a type parameter that none of their parameters mention.
      ///
      /// These bindings represent functions that diverge (never return), as they
      /// have no way to produce a value for a type parameter they do not take 
      /// as an argument. 
      /// 
      /// Tracks these functions because C# cannot infer such parameters, requiring
      /// `Codegen` to explicitly emit type arguments. Additionally, `MustUse` uses 
      /// this to skip discard checks since divergent functions yield no value.
      ReturnOnlyGenerics: NameTest

      /// Bindings with a type parameter that only their keyword parameters and
      /// their result mention.
      ///
      /// These return normally, so they are not `ReturnOnlyGenerics`, but C#
      /// cannot infer the parameter either: a generic keyword parameter is an
      /// `Option` that an argument reaches through an implicit conversion,
      /// which C# type inference does not look through, and an omitted one is
      /// no argument at all. `Codegen` emits their type arguments explicitly.
      KeywordOnlyGenerics: NameTest

      /// Bindings with a type parameter that only the parameters of their
      /// function-typed parameters mention, and that take no dictionary.
      ///
      /// - A lambda gives C# no parameter types to infer from, so a call that
      ///   passes one cannot infer such a parameter: `T_v` of
      ///   `fold<T_k, T_v, T_s>(Func<T_k, T_v, T_s, T_s> f, T_s init, Node<T_k> n)`.
      /// - `Codegen` emits the type arguments of a call to one of these that
      ///   has a lambda argument.
      /// - A binding that takes a dictionary is left out: its C# method has
      ///   type parameters for the trait's associated types too, which the
      ///   call's type arguments do not list.
      LambdaOnlyGenerics: NameTest
      /// The dimensions, units and prefixes declared so far, by every module
      /// checked: `def/dimension`, `def/unit`, `def/prefix`. See Docs/Units.org.
      UnitTable: UnitTable.Table }

type Env =
    { Bindings: NameMap<Binding>
      /// Local-scope overlay on top of `Bindings` inside expression bodies (`Some b`
      /// shadows with `b`; `None` hides a binding). Always empty at module level.
      LocalBindings: Map<Name, Binding option>
      /// `Bindings` as they stood at module level, which is what an `EResolved`
      /// resolves against.
      ///
      /// Set once per top-level declaration, by `checkDecl`, and never by a
      /// binder inside one — so it holds the imports, the prelude and this
      /// module's own definitions, and nothing a body binds. That is exactly
      /// the scope a name the compiler wrote was written in.
      Resolved: NameMap<Binding>
      /// `FunMetas` as they stood at module level, snapshotted beside
      /// `Resolved` for the same reason: a binder drops a shadowed name's
      /// `FunMeta`, and an `EResolved` call to a `#:rest` function — the `str`
      /// of a `#"..."` under a local `str` — needs its shape back with its
      /// binding.
      ResolvedFunMetas: NameMap<FunMeta>
      /// The names an enclosing compiler-written call gave their module-level
      /// binding back over a local, for the rest of that call. A name the
      /// compiler wrote inside it is still under the local in C#, and has to
      /// be spelled qualified there — see `TypeEnv.requalifyResolved`.
      Unshadowed: Set<Name>
      /// The trait method names whose binding is still the method's own.
      ///
      /// A method is bound like anything else, so a program that binds the same
      /// name overwrites it and there is nothing in `Bindings` to tell the two
      /// apart. `addBinding` drops the name from here, and only a `def/trait`
      /// puts one in — so this says "calling this name still means dispatching
      /// on the trait", which is what a call site has to know.
      ///
      /// An *inline* trait's methods are never bound at all and so are never
      /// listed. Their calls are recognised by the absence of a binding.
      TraitMethodNames: Set<Name>
      /// The deprecated names, each with what to write in its place, while
      /// their binding is still the deprecated one: the builtins in
      /// `Prelude.deprecatedBuiltins`, and what a `(:deprecated ...)` names,
      /// here or in a module this one imports. `addBinding` drops a name from
      /// here as it does from `TraitMethodNames`, so a program that binds the
      /// name over gets no warning for its own.
      DeprecatedNames: Map<Name, string>
      /// The trait method this declaration is the implementation of, if it is
      /// one.
      ///
      /// A `defun` binds its own name so that its body can recurse, and inside
      /// an `impl` that binding would otherwise read as shadowing the very
      /// method being implemented. It is not: `(defun (= xs ys) ... (= (list-head
      /// xs) (list-head ys)))` compares the *elements*, and has to dispatch.
      ImplMethod: Name option
      /// The implementations written in each module checked so far, by
      /// module, trait and implementation key (`implKey`): the type each was
      /// written for and where. An implementation that overlaps one of them
      /// is refused with its place. Imported implementations are not here;
      /// they come from metadata, not from an `impl`.
      ImplSites: Map<string * Name * string, HMType * Lexer.Range>
      Registry: TraitRegistry
      FunMetas: NameMap<FunMeta>
      /// The module whose declarations are currently being checked.
      ///
      /// An inline template records where its body came from, because its free
      /// variables have to be emitted as references into *that* module's class
      /// rather than resolved wherever the body ends up spliced.
      CurrentModule: string
      /// The `with-return` escapes in scope, by the name that leaves them.
      ///
      /// A separate map rather than a `Binding`, because an escape is not a
      /// value: there is no type it could be given that would let it be passed
      /// anywhere, and giving it one would make `(map ret xs)` a type error
      /// naming a function type nobody wrote instead of saying what is wrong.
      ///
      /// Shadowing still works, and works the way everything else does:
      /// `addBinding` removes the name from here, exactly as it removes one
      /// from `TraitMethodNames`. Binding over an escape is what shadowing one
      /// *is*, and after it the name means the new binding.
      Escapes: Map<Name, EscapeInfo> }

/// What a `with-return` put in scope.
and EscapeInfo =
    { /// The label its exits jump to. Generated, not the source name: two
      /// nested blocks may be written with the same name.
      Label: Name
      /// The block's type. Every `(ret e)` unifies `e` against this.
      Result: HMType }


/// Registers a trait under its key (`Naming.traitKey`). Two modules' traits of
/// one name have two keys, so neither takes the other's place; a trait
/// registered again under its key is the same declaration, read once more
/// through a module that passes it on.
let addTrait (name: Name) (info: TraitInfo) (env: Env) : Env =
    let newRegistry =
        { env.Registry with
            Traits = Map.add name info env.Registry.Traits
            TraitOrigins = Map.add name env.CurrentModule env.Registry.TraitOrigins
            // A declaration that is not a linked module's puts the trait in
            // scope. `CheckDecl`'s `DLinked` marks a linked one after this.
            LinkedTraits = Set.remove name env.Registry.LinkedTraits }

    { env with Registry = newRegistry }

/// Files `visible` as a spelling of `alias.OriginalName`, in the table of its
/// namespace: `TypeSpellings` for a type, `TraitSpellings` for a trait,
/// `ImportAliases` for a value. A spelling of a union case is also added to
/// the case's candidates in `CaseSpellings`.
let addSpelling (visible: Name) (alias: ImportAlias) (registry: TraitRegistry) : TraitRegistry =
    match alias.Kind with
    | AliasType -> { registry with TypeSpellings = Map.add visible alias registry.TypeSpellings }
    | AliasTrait -> { registry with TraitSpellings = Map.add visible alias registry.TraitSpellings }
    | AliasConstructor when (Naming.unionOfCaseKey (Name.text alias.OriginalName)).IsSome ->
        let candidates = Map.tryFind visible registry.CaseSpellings |> Option.defaultValue []

        { registry with
            ImportAliases = Map.add visible alias registry.ImportAliases
            CaseSpellings =
                if List.contains alias.OriginalName candidates then registry.CaseSpellings
                else Map.add visible (candidates @ [ alias.OriginalName ]) registry.CaseSpellings }
    | AliasDef
    | AliasMacro
    | AliasConstructor
    | AliasMethod -> { registry with ImportAliases = Map.add visible alias registry.ImportAliases }

/// The trait a method belongs to, and the method's name within the trait,
/// for a method as the module binds it: `pretty_a__pretty` gives
/// `pretty_a__Pretty` and `pretty`. A trait's signatures, templates and
/// defaults are keyed by the second.
let traitMethodOf (registry: TraitRegistry) (methodKey: Name) : (Name * Name) option =
    match Map.tryFind methodKey registry.TraitMethods with
    | Some traitName -> Some(traitName, Name.ofString(Naming.bareTraitName (Name.text methodKey)))
    | None -> None

/// Whether `methodKey` is a method of a trait that the module has in scope:
/// a trait it declares or imports, not one of a linked module
/// (`LinkedTraits`).
let isScopedTraitMethod (registry: TraitRegistry) (methodKey: Name) : bool =
    match Map.tryFind methodKey registry.TraitMethods with
    | Some traitName -> not (Set.contains traitName registry.LinkedTraits)
    | None -> false

/// The implementations of `traitName` at the head `ctor`, blanket excluded.
let implsAtHead (registry: TraitRegistry) (traitName: Name) (ctor: Name) : ImplTarget list =
    match ChampMap.tryFind (RegistryKey.head traitName ctor) registry.ImplsByHead with
    | Some keys -> keys |> List.choose (fun k -> ChampMap.tryFind (RegistryKey.impl traitName k) registry.ImplTargets)
    | None -> []

/// Whether `traitName` has an implementation at the head `ctor`, blanket
/// excluded.
let hasImplAtHead (registry: TraitRegistry) (traitName: Name) (ctor: Name) : bool =
    match ChampMap.tryFind (RegistryKey.head traitName ctor) registry.ImplsByHead with
    | Some keys -> not keys.IsEmpty
    | None -> false

let addImplementation
    (traitName: Name)
    (targetType: HMType)
    (implTarget: ImplTarget)
    (assocBindings: Map<Name, HMType>)
    (env: Env)
    : Env =
    let key = implTarget.Key
    let typeKey = implTarget.Ctor

    let atHead =
        match ChampMap.tryFind (RegistryKey.head traitName typeKey) env.Registry.ImplsByHead with
        | Some keys when List.contains key keys -> keys
        | Some keys -> keys @ [ key ]
        | None -> [ key ]

    let newRegistry =
        { env.Registry with
            Implementations = ChampMap.add (RegistryKey.impl traitName key) (targetType, assocBindings) env.Registry.Implementations
            ImplTargets = ChampMap.add (RegistryKey.impl traitName key) implTarget env.Registry.ImplTargets
            ImplsByHead =
                if Name.text typeKey = BlanketCtor then
                    env.Registry.ImplsByHead
                else
                    ChampMap.add (RegistryKey.head traitName typeKey) atHead env.Registry.ImplsByHead
            // A blanket is registered under the sentinel key like any other
            // impl — so that serialization, associated-type resolution and the
            // inline templates all treat it uniformly — and in its own map,
            // which is the one resolution consults after an exact head lookup
            // misses, rather than under a head.
            BlanketImpls =
                if Name.text typeKey = BlanketCtor then
                    Map.add traitName implTarget env.Registry.BlanketImpls
                else
                    env.Registry.BlanketImpls }

    { env with Registry = newRegistry }

/// The built-in unions, which keep the shapes the runtime gives them.
let private isBuiltinUnion (unionKey: Name) =
    match Name.text unionKey with
    | "Option"
    | "Result"
    | "Syntax"
    | "CancelReason"
    | "List" -> true
    | _ -> false

/// Where a field of a struct union is kept.
type StructUnionSlot =
    /// The one reference slot.
    | RefSlot
    /// The value slot of `size` bytes with this index among the slots of that
    /// size.
    | ValueSlot of size: int * index: int

/// What the reference slot of a struct union holds.
type StructUnionRef =
    /// `string`, which is a struct around one reference.
    | StringRef
    /// Objects of classes, held as `object` and read back with `Unsafe.As`.
    | ObjectRef

/// How a union that is a struct at run time is laid out.
type StructUnionLayout =
    { Ref: StructUnionRef option
      /// For each value size, largest first, how many slots of that size.
      ValueSlots: (int * int) list
      /// Each case in declaration order, which is its tag, with the type and
      /// the slot of each of its fields.
      Cases: (Name * (HMType * StructUnionSlot) list) list }

/// The largest struct a union becomes, tag included. A struct of 16 bytes or
/// less is returned in two registers; a larger one goes through memory, and
/// passing it to a call that is not inlined then cost more than the
/// allocation it saved (measured).
let structUnionMaxBytes = 16

/// The size of a value field of a struct union, for the types that have one
/// fixed size.
let private structValueSize (t: HMType) : int option =
    match t with
    | TCon(((Name.Is "System.Boolean") | (Name.Is "System.Byte") | (Name.Is "System.SByte")), []) -> Some 1
    | TCon(((Name.Is "System.Int16") | (Name.Is "System.UInt16")), []) -> Some 2
    | TCon(((Name.Is "System.Int32") | (Name.Is "System.UInt32") | (Name.Is "System.Single") | (Name.Is "Char")), []) -> Some 4
    | TCon(((Name.Is "System.Int64") | (Name.Is "System.UInt64") | (Name.Is "System.Double")), []) -> Some 8
    | _ -> None

/// The unions that `unionKey` holds by value: those that a field of one of its
/// cases names directly.
let private unionFieldsOf (registry: TraitRegistry) (unionKey: Name) : Name list =
    match Map.tryFind unionKey registry.Unions with
    | Some(_, cases) ->
        cases
        |> List.collect (fun (_, args) ->
            args
            |> List.choose (function
                | TCon(k, _) when Map.containsKey k registry.Unions -> Some k
                | _ -> None))
    | None -> []

/// Whether `unionKey` reaches itself through fields of union type. Such a
/// union stays a class: a struct cannot contain itself.
let private inValueCycle (registry: TraitRegistry) (unionKey: Name) : bool =
    let rec reaches (seen: Set<Name>) (key: Name) =
        unionFieldsOf registry key
        |> List.exists (fun k -> k = unionKey || (not (seen.Contains k) && reaches (seen.Add k) k))

    reaches (Set.singleton unionKey) unionKey

/// The layout of `unionKey` if it is a struct at run time.
///
/// A declared union is a struct when the struct is at most
/// `structUnionMaxBytes`: a value of it then needs no allocation, and an array
/// of it holds the values, not references to them. The conditions:
///
/// - It has no type parameters. A struct's size has to be known where the
///   union is declared, so that every module that imports it agrees.
/// - It does not contain itself through fields of union type.
/// - Each case has at most one reference: a `string`, or an object of a class.
///   The cases share one reference slot, so their references are all strings
///   or all objects.
/// - The value fields are `bool`, the integers to 64 bits, `float`, `double`
///   and `char`. Cases share value slots of the same size.
///
/// A field of another union is an object if that union is a class. A record
/// field or a struct union field makes the union a class, as its size is not
/// known here.
let rec structUnionLayout (registry: TraitRegistry) (unionKey: Name) : StructUnionLayout option =
    if isBuiltinUnion unionKey then
        None
    else
        match Map.tryFind unionKey registry.Unions with
        | Some(tArgs, cases) when tArgs.IsEmpty && not (inValueCycle registry unionKey) ->
            let refKind (t: HMType) : StructUnionRef option option =
                match t with
                | TCon((Name.Is "String"), []) -> Some(Some StringRef)
                | TCon(((Name.Is "Symbol") | (Name.Is "Keyword") | (Name.Is "Vec") | (Name.Is "Array") | (Name.Is "System.String") | (Name.Is "System.Object")), _) ->
                    Some(Some ObjectRef)
                | TCon((Name.Is "List"), [ _ ]) -> Some(Some ObjectRef)
                | TFun _ -> Some(Some ObjectRef)
                | TCon(k, _) when Map.containsKey k registry.Unions && not (isBuiltinUnion k) ->
                    // A class union is an object; a struct union does not fit.
                    if (structUnionLayout registry k).IsSome then Some None else Some(Some ObjectRef)
                | _ -> None

            // Each case's fields, as a slot request: `Choice1Of2 ref` or
            // `Choice2Of2 size`. `None` when a field fits no slot.
            let requests =
                cases
                |> List.map (fun (name, args) ->
                    let fields =
                        args
                        |> List.map (fun t ->
                            match structValueSize t with
                            | Some size -> Some(t, Choice2Of2 size)
                            | None ->
                                match refKind t with
                                | Some(Some r) -> Some(t, Choice1Of2 r)
                                | _ -> None)

                    if fields |> List.forall Option.isSome then Some(name, List.choose id fields) else None)

            if requests |> List.exists Option.isNone then
                None
            else
                let requests = List.choose id requests

                let refsOf fields =
                    fields
                    |> List.choose (fun (_, r) ->
                        match r with
                        | Choice1Of2 k -> Some k
                        | Choice2Of2 _ -> None)

                let allRefs = requests |> List.collect (snd >> refsOf) |> List.distinct
                let oneRefEach = requests |> List.forall (fun (_, fields) -> (refsOf fields).Length <= 1)

                if not oneRefEach || allRefs.Length > 1 then
                    None
                else
                    let sizes = [ 8; 4; 2; 1 ]

                    let countOf size fields =
                        fields
                        |> List.filter (fun (_, r) ->
                            match r with
                            | Choice2Of2 s -> s = size
                            | Choice1Of2 _ -> false)
                        |> List.length

                    let valueSlots =
                        sizes
                        |> List.map (fun size -> size, requests |> List.map (snd >> countOf size) |> List.fold max 0)
                        |> List.filter (fun (_, n) -> n > 0)

                    let hasRef = not allRefs.IsEmpty
                    let unpadded = (if hasRef then 8 else 0) + (valueSlots |> List.sumBy (fun (s, n) -> s * n)) + 1

                    let align =
                        if hasRef then 8
                        else match valueSlots with
                             | (s, _) :: _ -> s
                             | [] -> 1

                    let size = (unpadded + align - 1) / align * align

                    if size > structUnionMaxBytes then
                        None
                    else
                        let layoutCase (name, fields) =
                            let mutable used = Map.empty

                            let placed =
                                fields
                                |> List.map (fun (t, r) ->
                                    match r with
                                    | Choice1Of2 _ -> t, RefSlot
                                    | Choice2Of2 s ->
                                        let i = defaultArg (Map.tryFind s used) 0
                                        used <- Map.add s (i + 1) used
                                        t, ValueSlot(s, i))

                            name, placed

                        Some
                            { Ref = List.tryHead allRefs
                              ValueSlots = valueSlots
                              Cases = requests |> List.map layoutCase }
        | _ -> None

/// The case of the union `unionKey` that is `null` at run time, if it has one.
///
/// A declared union with exactly one case that carries nothing, and at least
/// one case that carries something, represents that case as `null`. A value
/// that holds it then stores no reference, which needs no GC write barrier,
/// and a test for it is a compare with zero. The rule reads only the
/// declaration, so every module that imports the union agrees on it. A union
/// that is a struct (`structUnionLayout`) has no `null` case: an empty case
/// there is only a tag.
let nullCaseOf (registry: TraitRegistry) (unionKey: Name) : Name option =
    if isBuiltinUnion unionKey || (structUnionLayout registry unionKey).IsSome then
        None
    else
        match Map.tryFind unionKey registry.Unions with
        | Some(_, cases) ->
            match cases |> List.filter (fun (_, args) -> List.isEmpty args) with
            | [ (name, _) ] when cases |> List.exists (fun (_, args) -> not (List.isEmpty args)) -> Some name
            | _ -> None
        | None -> None

/// Whether `traitName` stands for a .NET interface, such as `Num`.
let isClrTrait (registry: TraitRegistry) (traitName: Name) : bool =
    match Map.tryFind traitName registry.Traits with
    | Some info -> info.ClrConstraint.IsSome
    | None -> false

/// The constraints of an implementation's `(where ...)` that are dictionaries.
///
/// A constraint over a .NET interface, such as `(where (Num %a))`, is not one:
/// the implementation class carries it as a C# `where` clause on its type
/// parameter, so nothing is built or stored for it. An implementation with
/// only such constraints is therefore not conditional, and has an `Instance`.
let dictionaryConstraints (registry: TraitRegistry) (target: ImplTarget) : TraitConstraint list =
    target.Constraints |> List.filter (fun c -> not (isClrTrait registry c.TraitName))

/// The associated types of the dictionaries an implementation holds, each as
/// (trait, constrained variable, associated type), in the order of the where
/// clause and then of the trait's declaration.
///
/// The impl class takes one more type parameter for each, after those of its
/// target: a field of type `Iterable<T_s, T_s_elem, T_s_cursor>` has to have
/// them declared, and an associated type of the impl may be a projection of
/// them, such as `(int, T_s_elem)`. `CheckDecl` types the fields,
/// `Codegen` declares the parameters and `Lowering` passes their arguments, all
/// from this one list, which an importer derives the same way from the
/// exported where clause.
let implAssocTypeArgs (registry: TraitRegistry) (target: ImplTarget) : (Name * Name * Name) list =
    dictionaryConstraints registry target
    |> List.collect (fun c ->
        match c.TargetType, Map.tryFind c.TraitName registry.Traits with
        | TVar v, Some info ->
            // A pinned one is the pinned type, written over the others.
            info.AssociatedTypes
            |> List.filter (fun a -> not (List.exists (fun (p, _) -> p = a) c.Pins))
            |> List.map (fun a -> c.TraitName, v, a)
        | _ -> [])

/// The constraints of an implementation's `(where ...)` over .NET interfaces.
let clrConstraints (registry: TraitRegistry) (target: ImplTarget) : TraitConstraint list =
    target.Constraints |> List.filter (fun c -> isClrTrait registry c.TraitName)

let addInlineTemplate
    (traitName: Name)
    (methodName: Name)
    (implKey: string)
    (template: InlineTemplate)
    (env: Env)
    : Env =
    { env with
        Registry =
            { env.Registry with
                InlineMethods = ChampMap.add (RegistryKey.inlined traitName methodName implKey) template env.Registry.InlineMethods } }

/// The C# class an implementation is emitted as, from its key (`implKey`).
///
/// The blanket sentinel is not an identifier, so it is spelled out:
/// `Discard_Blanket`, generic in the implementor, which is what makes
/// `Discard_Blanket<int>.Instance` the dictionary for a type that has no impl
/// of its own.
///
/// A key with arguments, `List(int)`, gives the head's name, then the
/// arguments with each character that is not a letter or a digit made `_`,
/// then a hash of the arguments as written: `Show_List_int_1a2b3c4d`. The
/// readable part alone could make two keys one name; the hash keeps them
/// apart.
let implClassName (traitName: string) (implKey: string) : string =
    let targetTypeName, arguments =
        match implKey.IndexOf '(' with
        | -1 -> implKey, ""
        | i -> implKey.Substring(0, i), implKey.Substring i

    let suffix =
        if arguments = "" then
            ""
        else
            let readable =
                arguments
                |> String.map (fun c -> if System.Char.IsLetterOrDigit c then c else '_')
                |> fun s -> s.Split('_', System.StringSplitOptions.RemoveEmptyEntries)
                |> String.concat "_"

            // FNV-1a: the same on every run, which `String.GetHashCode` is not.
            let hash =
                arguments
                |> Seq.fold (fun (h: uint32) c -> (h ^^^ uint32 c) * 16777619u) 2166136261u

            $"_%s{readable}_%08x{hash}"

    let flattened =
        if targetTypeName = BlanketCtor then "Blanket"
        // A `dyn` type key contains spaces. For the trait's own auto-impl, the
        // class name suffix is `DynImpl`. An impl of a *different* trait for the
        // same `dyn` type includes the hidden trait name to prevent class name
        // collisions.
        elif Naming.isDynType targetTypeName then
            let hidden = (Naming.dynTraitOf targetTypeName).Value

            if hidden = traitName || Naming.sanitizeIdent hidden = traitName then
                "DynImpl"
            else
                $"Dyn_%s{Naming.sanitizeIdent hidden}_Impl"
        // A module type key is qualified. The class is already in the module's
        // namespace, so it is named after the last part — a `.NET` type like
        // `System.IO.TextReader` has no namespace to be in and is flattened.
        //
        // Either way the name is sanitized, as the type's own class is:
        // `Some-clash` is `Somesubclash`. The `@` of a C# keyword is dropped,
        // since the name follows a prefix.
        elif Naming.isModuleKey targetTypeName then
            (Naming.sanitizeIdent (Naming.emittedTypeName targetTypeName)).Replace("@", "")
        else
            (Naming.sanitizeIdent targetTypeName).Replace("@", "").Replace(".", "_")

    $"%s{traitName}_%s{flattened}%s{suffix}"

/// The name a dictionary is passed and stored under: a parameter of a
/// constrained generic function, a field of a conditional impl's class, and the
/// reference to either from a method body. One function so that the three
/// cannot drift apart.
let dictParamName (traitName: Name) (typeVarName: Name) : Name =
    Name.ofString $"_dict_%s{Name.text traitName}_%s{Name.text typeVarName}"

/// The dictionary singleton of an implementation: `Foldable_Vec::Instance`.
///
/// `Codegen` inserts the class's type arguments *before* the `::`, so this names
/// a class and its static field rather than a member path — `Foldable_Vec<int>`
/// followed by `.Instance`.
let implSingletonName (traitName: Name) (implKey: string) : Name =
    Name.ofString $"%s{implClassName (Name.text traitName) implKey}::Instance"

/// The factory of a *conditional* implementation: `ToStr_List::Make`.
///
/// A conditional impl holds the dictionaries its `(where ...)` demands, so it
/// has no value that exists before they do and therefore no `Instance`. The
/// factory is a static method rather than a bare constructor so that the one
/// name carries the class's type arguments through the `::` spelling every
/// other landing pad already uses — `Lowering` never has to spell C#.
let implFactoryName (traitName: Name) (implKey: string) : Name =
    Name.ofString $"%s{implClassName (Name.text traitName) implKey}::Make"

/// The landing pad for an interface-trait method: the impl class's methods are
/// instance methods, so the call goes through the singleton. `Codegen` rewrites
/// `::` to `.`.
let implInstanceMethodName (traitName: Name) (implKey: string) (methodName: Name) : Name =
    Name.ofString $"%s{implClassName (Name.text traitName) implKey}.Instance::%s{Name.text methodName}"

/// The landing pad for an inline-trait method. There is no interface and no
/// singleton to route through, so the method is `static` and the class names it
/// directly.
///
/// It is emitted unconditionally for every impl method rather than only where
/// something can be proven to need it. It costs one static method, and it is
/// what makes the recursion guard, the occurrence-check fallback, and use of a
/// trait method at a resolved type all work.
let implStaticMethodName (traitName: Name) (implKey: string) (methodName: Name) : Name =
    Name.ofString $"%s{implClassName (Name.text traitName) implKey}::%s{Name.text methodName}"

/// The landing pad for a method of `kind`.
let landingPadName (kind: TraitKind) (traitName: Name) (implKey: string) (methodName: Name) : Name =
    match kind with
    | InterfaceTrait -> implInstanceMethodName traitName implKey methodName
    | InlineTrait -> implStaticMethodName traitName implKey methodName

/// `f` applied to every declaration in the program, nested ones included.
///
/// A module's declarations and an impl's methods are declarations like any
/// other, so anything that asks a question of "every `TDefun`" or "every
/// `TType`" has to descend into both. `f` sees the `TModule` and `TImpl` nodes
/// too, which is what lets a caller that needs the enclosing module's name
/// answer at that level instead.
let rec collectDecls (f: TDecl -> 'a list) (decls: TDecl list) : 'a list =
    decls
    |> List.collect (fun d ->
        f d
        @ match d with
          | TModule(_, inner, _) -> collectDecls f inner
          | TImpl(_, _, _, _, _, _, methods, _) -> collectDecls f methods
          | _ -> [])

/// Structural traversal of a type, with `leaf` deciding what a `TVar` or a
/// `TMeta` contributes.
///
/// Only the compound cases are shared. What a metavariable *means* differs by
/// caller — some prune it through the trait registry first, some follow
/// `Value` by hand, some ignore it — and that decision stays with `leaf`.
let rec foldType (leaf: HMType -> 'a list) (t: HMType) : 'a list =
    match t with
    | TVar _
    | TMeta _ -> leaf t
    | TCon(_, args) -> List.collect (foldType leaf) args
    | TFun(args, ret, _) -> (List.collect (foldType leaf) args) @ foldType leaf ret
    | TTuple args -> List.collect (foldType leaf) args
    | TAssoc(_, _, impl) -> foldType leaf impl
    | TNum(carrier, _) -> foldType leaf carrier

/// Every type variable a type mentions, in order of first appearance.
let typeVarsOf (t: HMType) : Name list =
    let rec leaf t =
        match t with
        | TVar n -> [ n ]
        | TMeta { Value = Some inner } -> foldType leaf inner
        | _ -> []

    foldType leaf t |> List.distinct

let rec substTypeVars (subst: Map<Name, HMType>) (t: HMType) : HMType =
    match t with
    | TVar n ->
        match Map.tryFind n subst with
        | Some t' -> t'
        | None -> t
    | TCon(n, args) -> TCon(n, List.map (substTypeVars subst) args)
    | TFun(args, ret, eff) -> TFun(List.map (substTypeVars subst) args, substTypeVars subst ret, eff)
    | TTuple args -> TTuple(List.map (substTypeVars subst) args)
    | TAssoc(tn, an, impl) -> TAssoc(tn, an, substTypeVars subst impl)
    | TNum(carrier, unit) -> TNum(substTypeVars subst carrier, unit)
    | other -> other

/// `t` with each newtype in it replaced by what it wraps, at its arguments,
/// until none is left: what the value is at run time. `newtypes` is
/// `TraitRegistry.Newtypes`.
let rec eraseNewtypesIn (newtypes: Map<Name, Name list * HMType>) (t: HMType) : HMType =
    let erase = eraseNewtypesIn newtypes

    match t with
    | TCon(name, args) ->
        match Map.tryFind name newtypes with
        | Some(typeParams, underlying) -> erase (substTypeVars (List.zip typeParams args |> Map.ofList) underlying)
        | None -> TCon(name, List.map erase args)
    | TFun(args, ret, eff) -> TFun(List.map erase args, erase ret, eff)
    | TTuple args -> TTuple(List.map erase args)
    | TMeta { Value = Some inner } -> erase inner
    | TAssoc(traitName, assocName, implementor) -> TAssoc(traitName, assocName, erase implementor)
    | TNum(carrier, _) -> erase carrier
    | other -> other

/// `constraints` and the superclasses of each, transitively: `(Ord %a)` gives
/// `(Ord %a)` and `(Eq %a)`.
///
/// A constraint stands for what it implies, so a `(where (Ord %a))` lets the
/// body use `=` at `%a`, and its caller passes the `Eq` dictionary as well as
/// the `Ord` one. The constraints as given come first, in their order, and
/// then each superclass not already among them, so a list that was expanded
/// once comes back unchanged: what an importer reads back from a signature is
/// what the exporter wrote, in the same order. A superclass already given,
/// perhaps with pins, is kept as given.
let withSuperclasses (registry: TraitRegistry) (constraints: TraitConstraint list) : TraitConstraint list =
    let same (a: TraitConstraint) (b: TraitConstraint) = a.TraitName = b.TraitName && a.TargetType = b.TargetType

    let given =
        constraints
        |> List.fold (fun acc c -> if List.exists (same c) acc then acc else acc @ [ c ]) []

    let rec addSupers (acc: TraitConstraint list) (c: TraitConstraint) =
        match Map.tryFind c.TraitName registry.Traits with
        | Some info ->
            let subst = Map.ofList [ Name.ofString("'" + Name.text info.ImplementorVar), c.TargetType ]

            info.Superclasses
            |> List.fold
                (fun acc s ->
                    let s = { s with TargetType = substTypeVars subst s.TargetType }
                    if List.exists (same s) acc then acc else addSupers (acc @ [ s ]) s)
                acc
        | None -> acc

    given |> List.fold addSupers given

/// The traits a `(dyn T)` box implements besides `T`: the superclasses of
/// `T`, transitively, in the order `withSuperclasses` gives them. The box
/// holds the boxed value's dictionary for each, and forwards to it, so that
/// a `(dyn T)` is a `T` as any implementation of `T` is.
let dynSuperclasses (registry: TraitRegistry) (info: TraitInfo) : Name list =
    withSuperclasses registry info.Superclasses
    |> List.map (fun c -> c.TraitName)
    |> List.distinct

/// Turns a trait signature template into an ordinary `HMType` at one impl.
///
/// `TplHole args` becomes `TCon(Ctor, FixedPrefix @ args)`, which is what makes
/// the whole thing first-order again: after this there is no constructor
/// variable left anywhere, and the result may be handed to `unify` and
/// `generalize` like any other type.
let instantiateTemplate (target: ImplTarget) (tpl: TplType) : HMType =
    let rec go t =
        match t with
        | TplCon(n, args) -> TCon(n, List.map go args)
        | TplVar n -> TVar n
        | TplFun(args, ret, eff) -> TFun(List.map go args, go ret, eff)
        | TplTuple args -> TTuple(List.map go args)
        | TplHole args -> TCon(target.Ctor, target.FixedPrefix @ List.map go args)

    go tpl

/// `declaresPolyParam` for an inline trait's template.
let templateDeclaresPolyParam (tpl: TplType) : bool =
    match tpl with
    | TplFun(args, _, _) ->
        args
        |> List.exists (function
            | TplFun(_, _, EPoly) -> true
            | _ -> false)
    | _ -> false

/// `suspendingTwin` for an inline trait's template.
let suspendingTwinTemplate (tpl: TplType) : TplType =
    let param (p: TplType) =
        match p with
        | TplFun(args, ret, EPoly) -> TplFun(args, ret, EAsync)
        | other -> other

    match tpl with
    | TplFun(args, ret, _) -> TplFun(List.map param args, ret, EAsync)
    | other -> other

/// Evaluates whether `(dyn Trait ...)` is valid for a trait, returning `Ok()`
/// or `Error` with a human-readable explanation of why it cannot be boxed.
///
/// Derived from method signatures: a box erases the concrete type, so every
/// boxable method must mention the implementor variable exactly once, as a
/// direct parameter. Methods like `Eq`'s `(-> %a %a bool)` could receive two
/// boxes erasing different types, and `(-> %a %a)` would need to return the
/// erased type.
///
/// Associated types are statically pinned by type annotations and may appear
/// anywhere.
let dynSafety
    (traitName: Name)
    (implementorVar: Name)
    (kind: TraitKind)
    (clr: ClrConstraintInfo option)
    (signatures: Map<Name, HMType>)
    (memberWheres: Map<Name, TraitConstraint list>)
    : Result<unit, string> =

    // A constrained member's interface slot takes a dictionary argument the
    // box's forwarding method would have to thread through. Mechanical, but
    // not built — refused for now rather than half-forwarded.
    if not (Map.isEmpty memberWheres) then
        let named = memberWheres |> Map.keys |> Name.sortByText |> List.map Name.text |> String.concat ", "

        Error
            $"'%s{Name.text traitName}' gives %s{named} a where clause of its own, and a box does not yet forward the dictionary such a member takes. Dispatch through the trait unboxed instead."
    else

    let implVar = TVar(Name.ofString("'" + Name.text implementorVar))

    let mentions (t: HMType) =
        t |> foldType (fun leaf -> if leaf = implVar then [ () ] else []) |> List.length

    match kind, clr with
    | InlineTrait, _ ->
        Error
            $"'%s{Name.text traitName}' applies its implementor, so it has no interface and no dictionary — there is nothing for a box to hold or to dispatch through."
    | _, Some c ->
        Error
            $"'%s{Name.text traitName}' stands for the .NET interface '%s{c.InterfaceName}', so there is nothing to box: that interface is already the erased type. Write (cast %s{c.InterfaceName} x) to erase a .NET type."
    | InterfaceTrait, None ->

    let written = "%" + Name.text implementorVar

    /// Why the method `name` of type `t` cannot be boxed, if it cannot.
    let unboxable (name: Name) (t: HMType) : string option =
        match t with
        | TFun(args, _, _) ->
            let total = mentions t
            let receivers = args |> List.filter ((=) implVar) |> List.length

            if total = 1 && receivers = 1 then None
            elif total = 0 then
                Some
                    $"'%s{Name.text name}' never mentions %s{written}, so it has no receiver to dispatch on and a boxed value could not answer it"
            elif receivers = 0 then
                Some
                    $"'%s{Name.text name}' mentions %s{written} only inside another type or in its result, and a box hands back no concrete type to put there"
            else
                Some
                    $"'%s{Name.text name}' mentions %s{written} %d{total} times, and one box says nothing about another: two of them could hide two different types"
        | _ -> Some $"'%s{Name.text name}' is not a function, so it has no parameter for the receiver"

    // The first offending method by text is the one reported.
    let offending =
        signatures
        |> Map.toList
        // Derived color twins match the shape of the original method, so filter
        // them out to report errors against the user-written signature.
        |> List.filter (fun (name, _) -> not (Naming.isSuspendingCopy (Name.text name)))
        |> List.choose (fun (name, t) -> unboxable name t |> Option.map (fun why -> Name.text name, why))
        |> List.sortBy fst
        |> List.tryHead
        |> Option.map snd

    match offending with
    | Some why ->
        Error
            $"'%s{Name.text traitName}' cannot be boxed: %s{why}. A boxable method mentions the implementor exactly once, as one of its own parameters — which is why (-> %s{written} %s{written} bool) and (-> %s{written} %s{written}) are not."
    | None -> Ok()

/// Whether a box of `traitName` can carry each superclass in `superclasses`,
/// and theirs (see `dynSuperclasses`). Each must be boxable itself, and
/// declare no associated types, which nothing in `(dyn T ...)` pins. A
/// superclass not known here is reported where the trait is declared.
let superclassesBoxable (registry: TraitRegistry) (traitName: Name) (superclasses: TraitConstraint list) : Result<unit, string> =
    let shown = Naming.showTraitName (Name.text traitName)

    withSuperclasses registry superclasses
    |> List.tryPick (fun c ->
        let superName = Naming.showTraitName (Name.text c.TraitName)

        match Map.tryFind c.TraitName registry.Traits with
        | Some { DynSafe = Error why } ->
            Some
                $"'%s{shown}' cannot be boxed: it requires '%s{superName}', and a box of it holds the boxed value's '%s{superName}' too, which cannot be boxed. %s{why}"
        | Some { AssociatedTypes = (_ :: _) as assocs } ->
            let listed = assocs |> List.map (fun a -> "#:" + Name.text a) |> String.concat " "

            Some
                $"'%s{shown}' cannot be boxed: it requires '%s{superName}', and a box of it holds the boxed value's '%s{superName}' too, whose associated types (%s{listed}) a (dyn %s{shown} ...) does not pin."
        | _ -> None)
    |> function
        | Some why -> Error why
        | None -> Ok()

/// The key of the module whose code `r` is.
///
/// Read off the range rather than off `env.CurrentModule`, because a body is
/// not all one module's code: a macro expansion holds the macro module's code
/// and the call site's side by side, and a library body checked where it is
/// spliced is the library's code inside another module. A range no module was
/// assigned to, which only the REPL produces, is the code being checked.
let codeModule (env: Env) (r: Range) : string =
    if r.Module <> "" then r.Module else env.CurrentModule

let private covers (moduleKey: string) (scope: AccessScope) =
    match scope with
    | ScopeModule key -> moduleKey = key
    | ScopeTree key -> moduleKey = key || moduleKey.StartsWith(key + ".")

/// Whether the code of `moduleKey` may use the representation of the type
/// `typeKey`: construct it, read or write its fields, match its cases, and be
/// told which cases there are. A type that is not `#:opaque` is visible to all
/// code.
let representationVisible (registry: TraitRegistry) (moduleKey: string) (typeKey: Name) : bool =
    match Map.tryFind typeKey registry.OpaqueTypes with
    | None -> true
    | Some scopes -> List.exists (covers moduleKey) scopes

/// Why the representation of `typeKey` is not visible here, to follow the
/// sentence that says what was refused.
/// What an import calls a type or constructor whose bare name it does not
/// give, for a refusal of the bare name: `. It is imported as 'T/Crate' ...`,
/// or `""` when no import gives `name` a spelling of its own. `spellings` is
/// the table of the namespace the name was refused in: `TypeSpellings` or
/// `ImportAliases`.
///
/// A modifier that spells an import's types its own way replaces their bare
/// names (`Pipeline.keptTypes`), so a program that wrote the bare name is
/// told the one it has.
let hiddenSpellingNote (spellings: Map<Name, ImportAlias>) (name: Name) : string =
    let spellings =
        spellings
        |> Name.entriesByText
        |> List.choose (fun (visible, alias) ->
            if
                (alias.Kind = AliasType || alias.Kind = AliasConstructor)
                && visible <> name
                && (Name.text alias.OriginalName).Contains "."
            then
                match Naming.typeKeyParts (Name.text alias.OriginalName) with
                | Some(_, bare) when bare = Name.text name -> Some visible
                | _ -> None
            else
                None)
        |> List.distinct

    match spellings with
    | [] -> ""
    | _ ->
        let quoted = spellings |> List.map (fun s -> $"'%s{Name.text s}'") |> String.concat " or "
        $". It is imported as %s{quoted}: the modifier that gave it that name replaces the bare one. Import the module without it as well to have both"

let opaqueTypeNote (registry: TraitRegistry) (typeKey: Name) : string =
    let whose =
        match Map.tryFind typeKey registry.OpaqueTypes |> Option.defaultValue [] with
        | [] -> "its own module"
        | scopes ->
            scopes
            |> List.map (function
                | ScopeModule key -> Naming.moduleNameOfPath key
                | ScopeTree key -> $"every module under %s{key}")
            |> String.concat " and "

    $"%s{Naming.showTypeName (Name.text typeKey)} is exported #:opaque, so its representation is visible only to the code of %s{whose}. A value of it can be held and passed on here, and built and taken apart through the functions that module exports."

/// Every type variable a template mentions, in order of first appearance.
let templateVarsOf (tpl: TplType) : Name list =
    let rec go t =
        match t with
        | TplVar n -> [ n ]
        | TplCon(_, args)
        | TplHole args
        | TplTuple args -> List.collect go args
        | TplFun(args, ret, _) -> (List.collect go args) @ go ret

    go tpl |> List.distinct

