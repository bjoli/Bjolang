// Exception types of the library that are defects: mistakes in the program,
// which the raises check does not count (raises-design.org). Each is imported
// with `#:defect` by the modules that raise it.

namespace Bjolang.Runtime {
    /// <summary>
    /// A key that is not in a map, raised by `map-ref`, `orderedmap-ref` and
    /// `tmap-ref`.
    /// - A defect: to call one of them is to say that the key is there. A key
    ///   that can be absent is for `map-try-ref` and its kin.
    /// - Under `KeyNotFoundException`, so that a catch of that type takes it
    ///   as before.
    /// </summary>
    [NonUserCode]
    public sealed class MissingKey : System.Collections.Generic.KeyNotFoundException {
        public MissingKey(string message) : base(message) { }
    }
}
