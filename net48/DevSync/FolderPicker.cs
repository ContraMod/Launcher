using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Contra.DevSync
{
    /// <summary>The Explorer-style folder dialog. The FolderBrowserDialog of net48 only offers the old folder tree.</summary>
    internal static class FolderPicker
    {
        private const uint PickFolders = 0x20, ForceFileSystem = 0x40, FileSystemPath = 0x80058000;
        private const int Cancelled = unchecked((int)0x800704C7);

        /// <param name="selected">The folder to start with; ignored if it is empty or gone.</param>
        /// <returns>The chosen folder, or null if the player cancelled.</returns>
        public static string Show(IWin32Window owner, string title, string selected)
        {
            var dialog = (IFileDialog)new FileOpenDialog();
            uint options;
            dialog.GetOptions(out options);
            dialog.SetOptions(options | PickFolders | ForceFileSystem);
            dialog.SetTitle(title);
            if (!string.IsNullOrEmpty(selected) && Directory.Exists(selected))
            {
                // Shown selected in its parent folder; a drive has none, so it is opened.
                string full = Path.GetFullPath(selected).TrimEnd('\\'), parent = Path.GetDirectoryName(full);
                dialog.SetFolder(Item(parent ?? full + "\\"));
                if (parent != null) dialog.SetFileName(Path.GetFileName(full));
            }

            int result = dialog.Show(owner.Handle);
            if (result == Cancelled) return null;
            Marshal.ThrowExceptionForHR(result);
            IShellItem chosen;
            string path;
            dialog.GetResult(out chosen);
            chosen.GetDisplayName(FileSystemPath, out path);
            return path;
        }

        private static IShellItem Item(string path)
        {
            var type = typeof(IShellItem).GUID;
            IShellItem item;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref type, out item);
            return item;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid type, out IShellItem item);

        [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
        private class FileOpenDialog { }

        // The order of the methods is what counts here. Those named Unused are only there to keep it.
        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void UnusedSetFileTypes();
            void UnusedSetFileTypeIndex();
            void UnusedGetFileTypeIndex();
            void UnusedAdvise();
            void UnusedUnadvise();
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void UnusedSetDefaultFolder();
            void SetFolder(IShellItem folder);
            void UnusedGetFolder();
            void UnusedGetCurrentSelection();
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void UnusedGetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void UnusedSetOkButtonLabel();
            void UnusedSetFileNameLabel();
            void GetResult(out IShellItem item);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void UnusedBindToHandler();
            void UnusedGetParent();
            void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }
    }
}
