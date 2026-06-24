using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeepSeekChat.Services;

/// <summary>
/// Современный диалог выбора папки Windows (в стиле Проводника) через COM
/// IFileOpenDialog с флагом FOS_PICKFOLDERS — вместо устаревшего древовидного
/// FolderBrowserDialog. Вызывается на STA-потоке. Возвращает абсолютный путь
/// к выбранной папке или null (отмена/ошибка). Только Windows.
/// </summary>
[SupportedOSPlatform("windows")]
public static class FolderPicker
{
    public static string? Pick(string? title = null)
    {
        string? result = null;
        // IFileOpenDialog требует STA — поднимаем отдельный поток.
        var thread = new Thread(() =>
        {
            try { result = ShowDialog(title); }
            catch { result = null; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        return result;
    }

    private static string? ShowDialog(string? title)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialog();
        try
        {
            dialog.GetOptions(out var options);
            options |= FOS.FOS_PICKFOLDERS | FOS.FOS_FORCEFILESYSTEM | FOS.FOS_PATHMUSTEXIST;
            dialog.SetOptions(options);
            if (!string.IsNullOrWhiteSpace(title)) dialog.SetTitle(title);

            // Show возвращает S_OK при выборе, либо HRESULT(ERROR_CANCELLED)
            // (0x800704C7) при отмене — в обоих «не-OK» случаях возвращаем null.
            int hr = dialog.Show(IntPtr.Zero);
            if (hr != 0) return null;

            dialog.GetResult(out var item);
            item.GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out var path);
            return path;
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    // ===== COM interop =====
    // ВНИМАНИЕ: для COM-интерфейсов порядок методов в объявлении = порядок в vtable.
    // Поэтому перечислены ВСЕ методы (в т.ч. неиспользуемые) — нельзя пропускать.

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialog { }

    [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        // --- IModalWindow ---
        [PreserveSig] int Show(IntPtr parent);
        // --- IFileDialog ---
        void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(FOS fos);
        void GetOptions(out FOS pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, int fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
        // --- IFileOpenDialog ---
        void GetResults(out IntPtr ppenum);
        void GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(SIGDN sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [Flags]
    private enum FOS : uint
    {
        FOS_PATHMUSTEXIST = 0x00000800,
        FOS_FORCEFILESYSTEM = 0x00000040,
        FOS_PICKFOLDERS = 0x00000020
    }

    private enum SIGDN : uint
    {
        SIGDN_FILESYSPATH = 0x80058000
    }
}
