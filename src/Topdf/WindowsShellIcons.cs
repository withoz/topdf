using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Topdf;

internal static class WindowsShellIcons
{
    internal static BitmapSource? ForPath(string path) => Read(path, 0, 0);

    internal static BitmapSource? ForDrive(string path)
    {
        var type = new DriveInfo(path).DriveType;
        var stockId = type switch {
            DriveType.Removable => 7,
            DriveType.Network => 9,
            DriveType.CDRom => 11,
            _ => 8
        };
        return ReadStock(stockId);
    }

    internal static BitmapSource? ForFileType(string extension, bool folder) =>
        Read(folder ? "folder" : "file" + extension, (uint)(folder ? FileAttributes.Directory : FileAttributes.Normal),
            useFileAttributes) ?? ReadStock(folder ? 3 : 0);

    const uint useFileAttributes = 0x10;
    const uint Icon = 0x100;
    const uint SmallIcon = 0x1;

    static BitmapSource? Read(string path, uint attributes, uint flags)
    {
        const int changedMode = unchecked((int)0x80010106);
        var initialized = CoInitializeEx(IntPtr.Zero, 0);
        if (initialized < 0 && initialized != changedMode) return null;
        try
        {
            if (SHGetFileInfo(path, attributes, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(),
                flags | Icon | SmallIcon) == 0 || info.Icon == IntPtr.Zero) return null;
            return LoadAndRelease(info.Icon);
        }
        finally { if (initialized >= 0) CoUninitialize(); }
    }

    static BitmapSource? ReadStock(int stockId)
    {
        var info = new StockIconInfo { Size = (uint)Marshal.SizeOf<StockIconInfo>() };
        return SHGetStockIconInfo(stockId, Icon | SmallIcon, ref info) >= 0 && info.Icon != IntPtr.Zero
            ? LoadAndRelease(info.Icon) : null;
    }

    static BitmapSource LoadAndRelease(IntPtr icon)
    {
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally { DestroyIcon(icon); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StockIconInfo
    {
        public uint Size;
        public IntPtr Icon;
        public int SystemImageIndex;
        public int IconIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int SHGetStockIconInfo(int id, uint flags, ref StockIconInfo info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nuint SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    static extern int CoInitializeEx(IntPtr reserved, uint flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    static extern void CoUninitialize();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyIcon(IntPtr icon);
}
