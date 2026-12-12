using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace PassDpi.Setup;

/// <summary>
/// Creates a .lnk via the shell's IShellLinkW (no scripting host needed). Uses source-generated COM
/// interop, so it keeps working in the trimmed single-file build (built-in COM interop does not).
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class Shortcut
{
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal partial interface IShellLinkW
    {
        void GetPath(nint file, int cch, nint findData, uint flags);
        void GetIDList(out nint pidl);
        void SetIDList(nint pidl);
        void GetDescription(nint name, int cch);
        void SetDescription(string name);
        void GetWorkingDirectory(nint dir, int cch);
        void SetWorkingDirectory(string dir);
        void GetArguments(nint args, int cch);
        void SetArguments(string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation(nint path, int cch, out int icon);
        void SetIconLocation(string path, int icon);
        void SetRelativePath(string path, uint reserved);
        void Resolve(nint hwnd, uint flags);
        void SetPath(string file);
    }

    /// <summary>IPersistFile (methods of its base IPersist first).</summary>
    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    internal partial interface IPersistFile
    {
        void GetClassID(out Guid clsid);
        [PreserveSig] int IsDirty();
        void Load(string file, uint mode);
        void Save(string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted(string file);
        void GetCurFile(out nint file);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint obj);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    public static void Create(string lnkPath, string target, string description)
    {
        // The installer may run on any thread; make sure COM is initialized here (S_OK / S_FALSE → balance it).
        var hr = CoInitializeEx(0, 0x2 /* COINIT_APARTMENTTHREADED */);
        try
        {
            var iid = typeof(IShellLinkW).GUID;
            Marshal.ThrowExceptionForHR(CoCreateInstance(ClsidShellLink, 0, 1 /* CLSCTX_INPROC_SERVER */, iid, out var ptr));
            try
            {
                var link = (IShellLinkW)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.None);
                link.SetPath(target);
                link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
                link.SetDescription(description);
                link.SetIconLocation(target, 0);
                ((IPersistFile)link).Save(lnkPath, true);
            }
            finally { Marshal.Release(ptr); }
        }
        finally { if (hr >= 0) CoUninitialize(); }
    }
}
