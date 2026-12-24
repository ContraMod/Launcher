using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Contra.DevSync
{
    /// <summary>A problem the player can act on: its message is shown as it is.</summary>
    public class UpdateException : IOException
    {
        public UpdateException(string message) : base(message) { }
    }

    /// <summary>The source changed while it was being read, so the update has to start over.</summary>
    public sealed class SourceChangedException : UpdateException
    {
        public SourceChangedException(string message) : base(message) { }
    }

    /// <summary>One file of the update, named by its path relative to the source folder.</summary>
    public sealed class AssetFile
    {
        public string Name, FullPath, Hash;
        public long Size, Ticks;
        /// <summary>Where it starts in FullPath, when that is an archive it is inside of.</summary>
        public long Offset;

        /// <summary>Throws if the file on disk is no longer the one that was listed.</summary>
        public void AssertUnchanged()
        {
            var now = new FileInfo(FullPath);
            if (!now.Exists || now.Length != Size || now.LastWriteTimeUtc.Ticks != Ticks)
                throw new SourceChangedException("An update file changed while being read: " + Name + ". Please retry.");
        }
    }

    /// <summary>JSON in a form both the net48 and the netcore launcher, and the older add-on, can read.</summary>
    public static class Json
    {
        private static DataContractJsonSerializer Serializer(Type type)
        {
            return new DataContractJsonSerializer(type, new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
        }

        public static T Read<T>(string path)
        {
            // ReadAllText drops a byte order mark, which the serializer itself rejects.
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(File.ReadAllText(path))))
            {
                try { return (T)Serializer(typeof(T)).ReadObject(stream); }
                catch (SerializationException ex) { throw new IOException("This file is damaged: " + path, ex); }
            }
        }

        public static void Write(string path, object value)
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Serializer(value.GetType()).WriteObject(file, value);
                file.Flush(true);
            }
        }
    }

    public static class Hashing
    {
        public static string Bytes(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes));
        }

        public static string File(string path, CancellationToken token)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) return Copy(file, null, file.Length, token);
        }

        /// <summary>Reads exactly <paramref name="count"/> bytes, optionally copying them, and returns their hash.</summary>
        public static string Copy(Stream input, Stream output, long count, CancellationToken token)
        {
            using (var sha = SHA256.Create())
            {
                // Most files in the archive are small, and there are thousands of them.
                var buffer = new byte[Math.Min(1048576, Math.Max(1, count))];
                while (count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
                    if (read == 0) throw new EndOfStreamException("Unexpected end of file.");
                    if (output != null) output.Write(buffer, 0, read);
                    sha.TransformBlock(buffer, 0, read, buffer, 0);
                    count -= read;
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return Hex(sha.Hash);
            }
        }

        public static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }

        public static bool IsHash(string value) { return value != null && value.Length == 64 && value.All(Uri.IsHexDigit); }
    }

    public static class Paths
    {
        /// <summary>The folders whose contents are packed into the Dev .big archive.</summary>
        public static readonly string[] Roots = { "Art", "Data", "Maps", "Window" };

        public static bool InRoots(string name) { return Roots.Contains(name.Split('\\')[0], StringComparer.OrdinalIgnoreCase); }

        /// <summary>Checks a relative path that is about to be used as a file or .big entry name.</summary>
        public static string Asset(string path)
        {
            string value = (path ?? "").Replace('/', '\\');
            if (value.Length == 0 || value.Length > 259 || value[0] == '\\' || value.Any(c => c < 32 || c > 126))
                throw new UpdateException("Invalid file name: " + path);
            foreach (string part in value.Split('\\'))
                if (part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith(".") || part.EndsWith(" "))
                    throw new UpdateException("Invalid file path: " + path);
            return value;
        }

        /// <summary>Links in the game folder could lead an update outside of it, so they are refused.</summary>
        public static void PlainDirectory(string path)
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(path)); dir != null; dir = dir.Parent)
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new UpdateException("This folder is a link (junction). Start the launcher from the game's real folder: " + dir.FullName);
        }

        public static void PlainFile(string path)
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UpdateException("This game file is a link, which cannot be updated: " + path);
        }

        /// <summary>Allows the placeholders of Dropbox and similar clients in the source, but no other links.</summary>
        public static void SafeCloudPath(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return;
            using (var handle = OpenReparsePoint(path))
            {
                var data = new byte[16384];
                int returned;
                if (handle.IsInvalid || !DeviceIoControl(handle, 0x900A8, IntPtr.Zero, 0, data, data.Length, out returned, IntPtr.Zero))
                    throw new IOException("Could not check the synced file: " + path);
                if ((BitConverter.ToUInt32(data, 0) & 0xFFFF0FFFu) != 0x9000001Au)
                    throw new UpdateException("Symbolic links and junctions are not allowed in the update folder: " + path);
            }
        }

        /// <summary>
        /// Asks the sync client to keep online-only files on this PC. Clients that do not support it
        /// download the files when they are read instead. Nothing in the shared folder is changed.
        /// </summary>
        public static void KeepOffline(IEnumerable<AssetFile> files, CancellationToken token)
        {
            const uint offline = 0x1000u, recallOnOpen = 0x40000u, recallOnRead = 0x400000u;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (((uint)File.GetAttributes(file.FullPath) & (offline | recallOnOpen | recallOnRead)) == 0) continue;
                try
                {
                    using (var handle = OpenReparsePoint(file.FullPath))
                        if (!handle.IsInvalid) CfSetPinState(handle, 1, 0, IntPtr.Zero);
                }
                catch (DllNotFoundException) { return; }
                catch (EntryPointNotFoundException) { return; }
            }
        }

        private static SafeFileHandle OpenReparsePoint(string path) { return CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        private static extern int CfSetPinState(SafeFileHandle handle, int state, int flags, IntPtr overlapped);
    }

    public static class GameProcesses
    {
        private static readonly string[] Names = { "game.dat", "worldbuilder", "worldbuilderqt", "WorldBuilderZH_Qt_D3D9", "Contra_Launcher" };

        /// <summary>The names of all processes but this one. Replaced in the tests.</summary>
        internal static Func<List<string>> Others = () =>
        {
            int own;
            using (var current = Process.GetCurrentProcess()) own = current.Id;
            var names = new List<string>();
            foreach (var process in Process.GetProcesses())
                using (process)
                    if (process.Id != own) names.Add(process.ProcessName);
            return names;
        };

        /// <summary>Throws if anything that uses the game files is running, other than this process.</summary>
        public static void EnsureStopped()
        {
            if (Others().Any(name => name.StartsWith("generals", StringComparison.OrdinalIgnoreCase) || Names.Contains(name, StringComparer.OrdinalIgnoreCase)))
                throw new UpdateException("Close the game, WorldBuilder and other launchers, then retry.");
        }
    }

    public static class UpdateLog
    {
        public static void Write(string game, string text)
        {
            try
            {
                string area = Path.Combine(game, FileTransaction.AreaName), path = Path.Combine(area, "update.log");
                Paths.PlainDirectory(area);
                Directory.CreateDirectory(area);
                Paths.PlainFile(path);
                File.AppendAllText(path, DateTime.UtcNow.ToString("o") + " " + text + Environment.NewLine);
            }
            catch { }
        }
    }
}
