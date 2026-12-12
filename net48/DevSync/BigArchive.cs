using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Contra.DevSync
{
    public sealed class BigEntry
    {
        public string Name, Hash;
        public uint Offset, Size;
    }

    /// <summary>Reads and writes the game's .big archives.</summary>
    public static class BigArchive
    {
        public static List<BigEntry> Read(string path)
        {
            var entries = new List<BigEntry>();
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(file, Encoding.ASCII))
            {
                if (file.Length < 16 || file.Length > uint.MaxValue) throw new IOException("The BIG archive size is invalid.");
                string magic = Encoding.ASCII.GetString(reader.ReadBytes(4));
                if (magic != "BIGF" && magic != "BIG4") throw new IOException("The file is not a BIGF or BIG4 archive.");
                uint size = reader.ReadUInt32(), count = ReadBigEndian(reader), end = ReadBigEndian(reader);
                if (size != file.Length || count > 100000 || end < 16 || end > file.Length) throw new IOException("The BIG archive header is damaged.");

                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (uint i = 0; i < count; i++)
                {
                    if (file.Position + 9 > end) throw new IOException("The BIG archive index is damaged.");
                    uint offset = ReadBigEndian(reader), length = ReadBigEndian(reader);
                    var name = new StringBuilder();
                    byte letter;
                    while ((letter = file.Position < end ? reader.ReadByte() : byte.MaxValue) != 0)
                    {
                        if (letter == byte.MaxValue || name.Length > 259) throw new IOException("The BIG archive contains an incomplete name.");
                        name.Append((char)letter);
                    }
                    var entry = new BigEntry { Name = Paths.Asset(name.ToString()), Offset = offset, Size = length };
                    if (!names.Add(entry.Name) || offset < end || (long)offset + length > file.Length) throw new IOException("Overlapping or duplicate BIG entry: " + entry.Name);
                    entries.Add(entry);
                }

                long previousEnd = end;
                foreach (var entry in entries.OrderBy(e => e.Offset))
                {
                    if (entry.Offset < previousEnd) throw new IOException("The BIG archive contains overlapping data.");
                    previousEnd = (long)entry.Offset + entry.Size;
                }
            }
            return entries;
        }

        /// <summary>
        /// Packs the files into a new archive and reads it back to check it. The same files always give
        /// the same bytes, so players with the same version have identical archives.
        /// </summary>
        public static void Build(IEnumerable<AssetFile> files, string output, Action<UpdateProgress> report, CancellationToken token)
        {
            var sources = files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            long header = 16 + sources.Sum(f => 9L + Encoding.ASCII.GetByteCount(f.Name)), total = header + sources.Sum(f => f.Size);
            if (total > uint.MaxValue) throw new IOException("The archive exceeds 4 GB.");

            using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file, Encoding.ASCII, true))
            {
                writer.Write(Encoding.ASCII.GetBytes("BIGF"));
                writer.Write((uint)total);
                WriteBigEndian(writer, (uint)sources.Count);
                WriteBigEndian(writer, (uint)header);
                long position = header;
                foreach (var source in sources)
                {
                    WriteBigEndian(writer, (uint)position);
                    WriteBigEndian(writer, (uint)source.Size);
                    writer.Write(Encoding.ASCII.GetBytes(source.Name));
                    writer.Write((byte)0);
                    position += source.Size;
                }
                for (int i = 0; i < sources.Count; i++)
                {
                    using (var data = new FileStream(sources[i].FullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        if (data.Length != sources[i].Size || Hashing.Copy(data, file, sources[i].Size, token) != sources[i].Hash) throw new IOException("File contents changed: " + sources[i].Name);
                    if (i % 25 == 0 || i == sources.Count - 1) report.Stage("Building Dev archive", i + 1, sources.Count);
                }
                writer.Flush();
                file.Flush(true);
            }

            report.Stage("Verifying Dev archive...");
            var built = Read(output);
            if (built.Count != sources.Count) throw new IOException("The built BIG archive contains an unexpected file list.");
            using (var file = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
                for (int i = 0; i < built.Count; i++)
                {
                    file.Position = built[i].Offset;
                    if (built[i].Name != sources[i].Name || built[i].Size != sources[i].Size || Hashing.Copy(file, null, built[i].Size, token) != sources[i].Hash)
                        throw new IOException("BIG archive verification failed: " + sources[i].Name);
                }
        }

        private static uint ReadBigEndian(BinaryReader reader)
        {
            byte[] b = reader.ReadBytes(4);
            if (b.Length != 4) throw new EndOfStreamException();
            return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        }

        private static void WriteBigEndian(BinaryWriter writer, uint value)
        {
            writer.Write(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });
        }
    }
}
