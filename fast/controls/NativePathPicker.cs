using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace fast.controls {
  /// <summary>Opens the Windows Common Item dialog for one file or folder.</summary>
  internal static class NativePathPicker {
    private const uint PickFolders = 0x20;
    private const uint ForceFileSystem = 0x40;
    private const uint PathMustExist = 0x800;
    private const uint FileMustExist = 0x1000;
    private const int Cancelled = unchecked((int)0x800704C7);
    private static readonly Guid ShellItemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private static readonly Guid OpenDialogId = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");

    /// <summary>Returns an absolute file path, or null when the user cancels.</summary>
    internal static string PickFile(Window owner, string title, string filter, string current = null) {
      return Pick(owner, title, current, filter, false);
    }

    /// <summary>Returns an absolute folder path, or null when the user cancels.</summary>
    internal static string PickFolder(Window owner, string title, string current = null) {
      return Pick(owner, title, current, null, true);
    }

    /// <summary>Configures and releases one native Common Item dialog.</summary>
    private static string Pick(Window owner, string title, string current, string filter, bool folder) {
      var dialog = (IFileOpenDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(OpenDialogId));
      try {
        if (!string.IsNullOrEmpty(title)) dialog.SetTitle(title);
        if (!folder && !string.IsNullOrEmpty(filter)) {
          var parts = filter.Split('|');
          if (parts.Length % 2 != 0) throw new ArgumentException("File filter must contain label and pattern pairs.", nameof(filter));
          var types = Enumerable.Range(0, parts.Length / 2).Select(i => new FilterSpec { Name = parts[i * 2], Pattern = parts[i * 2 + 1] }).ToArray();
          dialog.SetFileTypes((uint)types.Length, types);
        }
        dialog.GetOptions(out var options);
        dialog.SetOptions(options | ForceFileSystem | PathMustExist | (folder ? PickFolders : FileMustExist));
        var initial = folder || string.IsNullOrEmpty(current) ? current : Path.GetDirectoryName(current);
        if (Directory.Exists(initial)) {
          var id = ShellItemId;
          Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(initial, IntPtr.Zero, ref id, out var item));
          try { dialog.SetDefaultFolder(item); }
          finally { Marshal.ReleaseComObject(item); }
        }
        if (!folder && !string.IsNullOrEmpty(current)) dialog.SetFileName(Path.GetFileName(current));
        var result = dialog.Show(owner == null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle);
        if (result == Cancelled) return null;
        Marshal.ThrowExceptionForHR(result);
        dialog.GetResult(out var selected);
        try {
          selected.GetDisplayName(0x80058000, out var pointer); // SIGDN_FILESYSPATH
          try { return Marshal.PtrToStringUni(pointer); }
          finally { Marshal.FreeCoTaskMem(pointer); }
        } finally { Marshal.ReleaseComObject(selected); }
      } finally { Marshal.ReleaseComObject(dialog); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindingContext, ref Guid interfaceId, out IShellItem item);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec {
      [MarshalAs(UnmanagedType.LPWStr)] internal string Name;
      [MarshalAs(UnmanagedType.LPWStr)] internal string Pattern;
    }

    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog {
      [PreserveSig] int Show(IntPtr owner);
      void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FilterSpec[] types);
      void SetFileTypeIndex(uint index);
      void GetFileTypeIndex(out uint index);
      void Advise(IntPtr events, out uint cookie);
      void Unadvise(uint cookie);
      void SetOptions(uint options);
      void GetOptions(out uint options);
      void SetDefaultFolder(IShellItem item);
      void SetFolder(IShellItem item);
      void GetFolder(out IShellItem item);
      void GetCurrentSelection(out IShellItem item);
      void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
      void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
      void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
      void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
      void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
      void GetResult(out IShellItem item);
      void AddPlace(IShellItem item, int location);
      void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
      void Close(int result);
      void SetClientGuid(ref Guid guid);
      void ClearClientData();
      void SetFilter(IntPtr filter);
      void GetResults(out IntPtr items);
      void GetSelectedItems(out IntPtr items);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem {
      void BindToHandler(IntPtr bindingContext, ref Guid handlerId, ref Guid interfaceId, out IntPtr result);
      void GetParent(out IShellItem parent);
      void GetDisplayName(uint nameType, out IntPtr name);
      void GetAttributes(uint mask, out uint attributes);
      void Compare(IShellItem other, uint hint, out int order);
    }
  }
}
