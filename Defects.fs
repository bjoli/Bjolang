/// Which exception types are defects and which are conditions.
///
/// - A *defect* is a mistake in the program: an index outside an array, an
///   argument that the function rejects, a state that must not occur. Nothing
///   rescues it, and the raises check does not count it.
/// - A *condition* is the world outside the program: a file that is not there,
///   a connection that closes, text that does not parse. Every exception type
///   that is not a defect is one.
/// - A type is a defect when it, or a type it derives from, is on `builtIn` or
///   is marked `#:defect` by an `import/class` (`ModuleMetadata.DefectTypes`).
/// - The kind is the type's. Where an import declares `#:raises (T ...)`, each
///   `T` counts as a condition at that call whatever its kind: that rule
///   belongs to whoever reads the import, not here.
///
/// Nothing reads the kinds yet: they are for the sets of step 3 of the design.
module Bjolang.Defects

open System

/// The .NET types that are defects, as `DotNetInterop.clrTypeName` spells
/// them. A type under one of them is a defect too.
///
/// The division is .NET's own, between usage errors and execution errors.
let builtIn: Set<string> =
    Set.ofList
        [ "System.ArgumentException" // and ArgumentNullException, ArgumentOutOfRangeException
          "System.InvalidOperationException" // and ObjectDisposedException
          "System.IndexOutOfRangeException"
          "System.NullReferenceException"
          "System.InvalidCastException"
          "System.NotSupportedException" // and PlatformNotSupportedException
          "System.NotImplementedException"
          "System.ArithmeticException" // and DivideByZeroException, OverflowException
          "System.StackOverflowException"
          "System.OutOfMemoryException"
          // The runtime's own: `map-ref` and its kin for an absent key, and
          // `own!` or a port opened with no scope to own it, or one that has
          // released what it held.
          "Bjolang.Runtime.MissingKey"
          "Bjolang.Runtime.ScopeEnded" ]

type Kind =
    | Defect
    | Condition

/// The kind of the exception type `t`.
///
/// - `marked`: the types marked `#:defect`, by the module being compiled and
///   by the modules it imports.
/// - Returns `Defect` when `t` or a type it derives from is on `builtIn` or
///   in `marked`, and `Condition` otherwise.
let kindOf (marked: Set<string>) (t: Type) : Kind =
    let rec walk (t: Type) =
        if isNull t then
            Condition
        else
            let name = DotNetInterop.clrTypeName t

            if Set.contains name builtIn || Set.contains name marked then
                Defect
            else
                walk t.BaseType

    walk t
