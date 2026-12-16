using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ShojiWM.Runtime;

// The listener and its filesystem identity move together across reloads.
internal sealed partial class IpcListener : IDisposable
{
    internal Socket Socket { get; } = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly string path;
    private Identity? owned;
    internal bool CanReuse => !OperatingSystem.IsLinux() || (owned is { } identity && Inspect() == identity);

    // Socket.Bind(UnixDomainSocketEndPoint) enables unconditional path deletion
    // on close. Keep cleanup here so a file installed in its place survives.
    private sealed class Endpoint(UnixDomainSocketEndPoint address) : EndPoint
    {
        public override AddressFamily AddressFamily => AddressFamily.Unix;
        public override SocketAddress Serialize() => address.Serialize();
        public override EndPoint Create(SocketAddress value) => address.Create(value);
    }

    internal IpcListener(string path, int backlog)
    {
        this.path = path;
        try {
            var address = new UnixDomainSocketEndPoint(path);
            if (OperatingSystem.IsLinux()) {
                var endpoint = new Endpoint(address);
                try { Socket.Bind(endpoint); }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) {
                    if (!Recover(address)) throw;
                    Socket.Bind(endpoint);
                }
                owned = Inspect() ?? throw new IOException($"Cannot identify IPC socket {path}");
            } else Socket.Bind(address);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Socket.Listen(backlog);
        } catch { Dispose(); throw; }
    }

    private bool Recover(UnixDomainSocketEndPoint address)
    {
        // Serialize competing stale-path removals without creating sidecar files.
        const int closeOnExec = 0x80000, exclusiveNonblocking = 2 | 4;
        using var directory = Open(Path.GetDirectoryName(path)!, closeOnExec);
        if (directory.IsInvalid || Flock(directory, exclusiveNonblocking) != 0 || Inspect() is not { } stale)
            return false;
        // A socket between bind and listen also refuses connections. Avoid
        // probing a live listener or interfering with its pending connections.
        var suffix = " " + path;
        foreach (var line in File.ReadLines("/proc/net/unix")) {
            if (line.EndsWith(suffix, StringComparison.Ordinal) &&
                line.Split(' ', 8, StringSplitOptions.RemoveEmptyEntries) is { Length: 8 } fields &&
                fields[7] == path) return false;
        }
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { Blocking = false };
        try { probe.Connect(address); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) {
            if (Inspect() != stale) return false;
            File.Delete(path);
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        try {
            if (owned is { } identity && Inspect() == identity) File.Delete(path);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            // Finish closing the transport and cancelling the old generation.
            Console.Error.WriteLine($"IPC socket cleanup failed: {e.Message}");
        } finally {
            owned = null;
            Socket.Dispose();
        }
    }

    private readonly record struct Identity(uint Major, uint Minor, ulong Inode);

    private Identity? Inspect()
    {
        const int currentDirectory = -100, noFollow = 0x100;
        const uint typeLinksUidInode = 0x1 | 0x4 | 0x8 | 0x100;
        if (Statx(currentDirectory, path, noFollow, typeLinksUidInode, out var info) != 0 ||
            (info.Mask & typeLinksUidInode) != typeLinksUidInode || (info.Mode & 0xf000) != 0xc000 ||
            info.Links != 1 || info.Uid != GetEffectiveUid()) return null;
        return new(info.DeviceMajor, info.DeviceMinor, info.Inode);
    }

    // Linux statx has a fixed layout across architectures (linux/stat.h).
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int dir, string path, int flags, uint mask, out Stat info);
    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUid();
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle Open(string path, int flags);
    [LibraryImport("libc", EntryPoint = "flock")]
    private static partial int Flock(SafeFileHandle fd, int operation);
}
