using System.IO;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace Topdf;

internal static class WindowsQuickAccess
{
    internal static (string Label, string Path)[] ReadFolders()
    {
        const string quickAccess = "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}";
        var folders = new List<(string, string)>();
        object? shell = null;
        object? home = null;
        object? items = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return [];
            shell = Activator.CreateInstance(shellType);
            if (shell == null) return [];
            home = ((dynamic)shell).NameSpace(quickAccess);
            if (home == null) return [];
            items = ((dynamic)home).Items();
            if (items == null) return [];
            int count = ((dynamic)items).Count;
            for (var index = 0; index < count; index++)
            {
                object? item = ((dynamic)items).Item(index);
                if (item == null) continue;
                try
                {
                    dynamic folder = item;
                    if (!folder.IsFolder) continue;
                    string path = folder.Path;
                    string label = folder.Name;
                    if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
                        !string.IsNullOrWhiteSpace(label))
                        folders.Add((label, path));
                }
                catch (COMException) { }
                finally { Release(item); }
            }
        }
        catch (Exception error) when (error is COMException or RuntimeBinderException) { }
        finally
        {
            Release(items);
            Release(home);
            Release(shell);
        }
        return folders.ToArray();
    }

    static void Release(object? value)
    {
        if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }
}
