// A stream over a file that can block (a terminal, a FIFO, a socket), whose
// reads can be cancelled without losing bytes. Linux only. See
// port-cancellable-read-plan.org.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bjolang.Runtime;

/// <summary>
/// A read-only stream whose <see cref="ReadAsync(Memory{byte}, CancellationToken)"/>
/// can be cancelled, and then takes no bytes from the kernel.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A read waits with <c>poll</c> for the file or a wakeup pipe, on a
/// thread of its own, and calls <c>read</c> only when the file is ready.</item>
/// <item>A cancel writes to the wakeup pipe. The wait ends, nothing is read,
/// and the read raises <see cref="OperationCanceledException"/>.</item>
/// <item>One read at a time. A second one raises
/// <see cref="InvalidOperationException"/>. <see cref="BjoInputPort"/>
/// never starts two.</item>
/// <item><see cref="Dispose(bool)"/> wakes a read in progress, which then
/// raises <see cref="ObjectDisposedException"/>. The file is closed after
/// that read has returned, never under it.</item>
/// <item>The file is ready when a read will not block: a whole line on a
/// terminal in canonical mode, data or no writer on a FIFO. Another reader of
/// the same file, such as another process, can still make the read
/// block.</item>
/// </list>
/// </remarks>
[NonUserCode]
[SupportedOSPlatform("linux")]
public sealed partial class CancellableFdStream : Stream {
    private const string Libc = "libc";
    private const short POLLIN = 1;
    private const int EINTR = 4;
    private const int EAGAIN = 11;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport(Libc, SetLastError = true)]
    private unsafe static partial int poll(PollFd* fds, nuint count, int timeout);

    [LibraryImport(Libc, SetLastError = true)]
    private unsafe static partial nint read(int fd, byte* buffer, nuint count);

    [LibraryImport(Libc, SetLastError = true)]
    private unsafe static partial nint write(int fd, byte* buffer, nuint count);

    [LibraryImport(Libc, SetLastError = true)]
    private unsafe static partial int pipe2(int* fds, int flags);

    [LibraryImport(Libc)]
    private static partial int close(int fd);

    private readonly FileStream inner;
    private readonly int fd;
    private readonly int wakeRead;
    private readonly int wakeWrite;
    private readonly object gate = new();
    private bool reading;
    private bool disposed;
    private bool closed;

    private unsafe CancellableFdStream(FileStream inner) {
        this.inner = inner;
        fd = (int)inner.SafeFileHandle.DangerousGetHandle();
        int* fds = stackalloc int[2];
        if (pipe2(fds, O_NONBLOCK | O_CLOEXEC) != 0) {
            throw new IOException($"pipe2 failed: errno {Marshal.GetLastPInvokeError()}");
        }
        wakeRead = fds[0];
        wakeWrite = fds[1];
    }

    /// <summary>
    /// <paramref name="stream"/> as a stream whose reads can be cancelled,
    /// when it is a readable <see cref="FileStream"/> that cannot seek (a
    /// terminal, a FIFO, a socket) on Linux. Else <paramref name="stream"/>
    /// itself: a regular file does not block.
    /// </summary>
    /// <remarks>The result owns <paramref name="stream"/>.</remarks>
    public static Stream Wrap(Stream stream) {
        if (!OperatingSystem.IsLinux()) return stream;
        if (stream is not FileStream file || file.CanSeek || !file.CanRead) return stream;
        return new CancellableFdStream(file);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    /// A blocking read, which cannot be cancelled.
    public override unsafe int Read(Span<byte> buffer) {
        Begin();
        try {
            fixed (byte* p = buffer) return Wait(p, buffer.Length, CancellationToken.None);
        } finally {
            End();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel) =>
        ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) {
        cancel.ThrowIfCancellationRequested();
        Begin();
        try {
            using var registration = cancel.Register(Wake);
            return await Task.Factory.StartNew(
                [NonUserCode] () => WaitPinned(buffer, cancel),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);
        } finally {
            End();
        }
    }

    private unsafe int WaitPinned(Memory<byte> buffer, CancellationToken cancel) {
        using var pin = buffer.Pin();
        return Wait((byte*)pin.Pointer, buffer.Length, cancel);
    }

    private void Begin() {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (reading) throw new InvalidOperationException("One read at a time.");
            reading = true;
        }
    }

    /// Ends a read, and closes the file when the stream was disposed during it.
    private void End() {
        bool close;
        lock (gate) {
            reading = false;
            close = disposed;
        }
        if (close) CloseAll();
    }

    /// Waits for the file or the wakeup pipe, then reads. Raises on cancel and
    /// dispose without reading.
    private unsafe int Wait(byte* into, int count, CancellationToken cancel) {
        var fds = stackalloc PollFd[2];
        while (true) {
            fds[0] = new PollFd { Fd = fd, Events = POLLIN };
            fds[1] = new PollFd { Fd = wakeRead, Events = POLLIN };
            if (poll(fds, 2, -1) < 0) {
                int errno = Marshal.GetLastPInvokeError();
                if (errno == EINTR) continue;
                throw new IOException($"poll failed: errno {errno}");
            }
            if (fds[1].Revents != 0) {
                DrainWake();
                cancel.ThrowIfCancellationRequested();
                lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
                // A wake left by an earlier cancel: wait again.
                continue;
            }
            if (fds[0].Revents == 0) continue;
            nint n = read(fd, into, (nuint)count);
            if (n >= 0) return (int)n;
            int error = Marshal.GetLastPInvokeError();
            if (error == EINTR || error == EAGAIN) continue;
            throw new IOException($"read failed: errno {error}");
        }
    }

    private unsafe void DrainWake() {
        byte* scratch = stackalloc byte[64];
        while (read(wakeRead, scratch, 64) > 0) { }
    }

    private unsafe void Wake() {
        lock (gate) {
            if (closed) return;
            byte one = 1;
            write(wakeWrite, &one, 1);
        }
    }

    private void CloseAll() {
        lock (gate) {
            if (closed) return;
            closed = true;
        }
        inner.Dispose();
        close(wakeRead);
        close(wakeWrite);
    }

    protected override void Dispose(bool disposing) {
        bool inFlight;
        lock (gate) {
            if (disposed) {
                base.Dispose(disposing);
                return;
            }
            disposed = true;
            inFlight = reading;
        }
        if (inFlight) {
            Wake();
        } else {
            CloseAll();
        }
        base.Dispose(disposing);
    }
}
