/* This Source Code Form is subject to the terms of the Mozilla Public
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
 */

using System.Runtime.CompilerServices;
namespace Bjolang.Runtime;

/// <summary>
/// A read-only stream that opens the stream it reads on its first read.
/// Standard input is one: opening it takes a few hundred microseconds of a
/// program's start-up, and most programs never read it.
/// </summary>
/// <remarks>
/// - The factory runs at most once, under a lock, also when two threads read
///   first at the same time.
/// - Disposing disposes the inner stream only if it was opened.
/// </remarks>
[NonUserCode]
internal sealed class LazyReadStream(Func<Stream> open) : Stream
{
    private readonly object _lock = new();
    private Stream? _inner;

    private Stream Inner
    {
        get
        {
            var inner = Volatile.Read(ref _inner);
            if (inner != null) return inner;
            lock (_lock)
            {
                if (_inner == null) Volatile.Write(ref _inner, open());
                return _inner!;
            }
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => Inner.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Inner.ReadAsync(buffer, cancellationToken);

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) Volatile.Read(ref _inner)?.Dispose();
        base.Dispose(disposing);
    }
}
