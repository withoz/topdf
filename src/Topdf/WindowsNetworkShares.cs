using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace Topdf;

internal static class WindowsNetworkShares
{
    internal static bool IsServer(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) &&
        path.Length > 2 && path[2] is not ('?' or '.') && path.IndexOf('\\', 2) < 0;

    internal static IEnumerable<string> Enumerate(string server, CancellationToken cancellation)
    {
        const uint moreData = 234;
        uint resume = 0;
        uint result;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            result = NetShareEnum(server, 1, out var buffer, uint.MaxValue, out var count, out _, ref resume);
            try
            {
                if (result != 0 && result != moreData)
                    throw new IOException(new Win32Exception((int)result).Message);
                var size = Marshal.SizeOf<ShareInfo>();
                for (var index = 0; index < count; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var share = Marshal.PtrToStructure<ShareInfo>(IntPtr.Add(buffer, index * size));
                    if (share.Type == 0 && Marshal.PtrToStringUni(share.Name) is { Length: > 0 } name &&
                        !name.EndsWith('$'))
                        yield return name;
                }
            }
            finally { if (buffer != IntPtr.Zero) NetApiBufferFree(buffer); }
        } while (result == moreData);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ShareInfo
    {
        public IntPtr Name;
        public uint Type;
        public IntPtr Remark;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint NetShareEnum(string server, uint level, out IntPtr buffer, uint maxLength,
        out uint entriesRead, out uint totalEntries, ref uint resume);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    static extern uint NetApiBufferFree(IntPtr buffer);
}
