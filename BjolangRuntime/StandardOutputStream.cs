// Standard output and standard error on Unix. A write to a pipe whose reader
// has exited ends the process with SIGPIPE, as it ends a C program.

using System.Runtime.InteropServices;

namespace Bjolang.Runtime;

/// <summary>
/// A write-only stream over file descriptor 1 or 2.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>.NET ignores SIGPIPE, and its console stream ignores EPIPE. Then a
/// program that writes to a pipe whose reader has exited does not stop:
/// <c>program | head</c> does not end.</item>
/// <item>On EPIPE this stream sets the default action for SIGPIPE and sends
/// SIGPIPE to the process. The process ends, and a shell reports status
/// 141. Nothing after the write runs: no <c>finally</c> and no
/// <c>ProcessExit</c>.</item>
/// <item>EBADF (the descriptor is closed) is ignored, as the console stream
/// ignores it. Other errors raise <see cref="IOException"/>.</item>
/// <item>When the descriptor is in non-blocking mode, a write waits for it
/// with <c>poll</c>.</item>
/// <item>The stream does not close the descriptor.</item>
/// <item>Only <see cref="Open"/> makes one, on Linux, macOS and
/// FreeBSD.</item>
/// </list>
/// </remarks>
[NonUserCode]
public sealed partial class StandardOutputStream : Stream {
    private const string Libc = "libc";
    private const int EINTR = 4;
    private const int EBADF = 9;
    private const int EPIPE = 32;
    private const int SIGPIPE = 13;
    private const short POLLOUT = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport(Libc, SetLastError = true)]
    private unsafe static partial nint write(int fd, byte* buffer, nuint count);

    [LibraryImport(Libc, SetLastError = true)]
    private unsafe static partial int poll(PollFd* fds, nuint count, int timeout);

    [LibraryImport(Libc)]
    private static partial nint signal(int signal, nint handler);

    [LibraryImport(Libc)]
    private static partial int raise(int signal);

    [LibraryImport(Libc)]
    private static partial void _exit(int status);

    private readonly int fd;

    private StandardOutputStream(int fd) {
        this.fd = fd;
    }

    /// <summary>
    /// Returns standard error when <paramref name="error"/> is true, else
    /// standard output: this stream on Linux, macOS and FreeBSD, else the
    /// console's stream.
    /// </summary>
    public static Stream Open(bool error) {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
            return new StandardOutputStream(error ? 2 : 1);
        return error ? Console.OpenStandardError() : Console.OpenStandardOutput();
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    /// Writes all of <paramref name="buffer"/>.
    public override unsafe void Write(ReadOnlySpan<byte> buffer) {
        fixed (byte* start = buffer) {
            byte* p = start;
            nuint left = (nuint)buffer.Length;
            while (left > 0) {
                nint n = write(fd, p, left);
                if (n >= 0) {
                    p += n;
                    left -= (nuint)n;
                    continue;
                }
                int errno = Marshal.GetLastPInvokeError();
                if (errno == EINTR) continue;
                if (errno == EBADF) return;
                if (errno == EPIPE) EndWithSigpipe();
                if (IsAgain(errno)) {
                    WaitWritable();
                    continue;
                }
                throw new IOException($"write to descriptor {fd} failed: errno {errno}", errno);
            }
        }
    }

    // EAGAIN is 11 on Linux and 35 on macOS and FreeBSD.
    private static bool IsAgain(int errno) => errno == (OperatingSystem.IsLinux() ? 11 : 35);

    private unsafe void WaitWritable() {
        var fds = new PollFd { Fd = fd, Events = POLLOUT };
        while (poll(&fds, 1, -1) < 0 && Marshal.GetLastPInvokeError() == EINTR) { }
    }

    /// Ends the process as SIGPIPE ends a C program. If the signal does not
    /// end it (the signal is blocked), ends it with status 141, without
    /// <c>ProcessExit</c>, whose flush would write to the pipe again.
    private static void EndWithSigpipe() {
        signal(SIGPIPE, 0);
        raise(SIGPIPE);
        _exit(128 + SIGPIPE);
    }
}
