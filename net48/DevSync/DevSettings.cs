using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Contra.DevSync
{
    /// <summary>
    /// ContraDevSync.json, kept beside the game. The name and fields are those of the Dev add-on that
    /// used to be patched into the launcher, so its installations carry on where they were.
    /// </summary>
    public sealed class DevSettings
    {
        public const string FileName = "ContraDevSync.json";

        public bool Enabled = true;
        public string Channel = "Dev";
        public string UpdateMode = "LocalFolder";
        public string SourcePath = "";
        public string DropboxRelativePath = @"inserted files\!010";
        public string TargetArchive = "!!!ContraX_Dev.big";
        public bool RequireDropboxRunning = true;
        public int QuietMilliseconds = 2000;
        public long MinimumFreeBytes = 1073741824;
        public long MaximumSourceBytes = 2147483648;

        /// <summary>An add-on installation set to Merser is left alone until Dev is ticked.</summary>
        internal bool IsOn() { return Enabled && Channel == "Dev"; }

        public static DevSettings Load(string game)
        {
            string path = Path.Combine(game, FileName);
            if (!File.Exists(path)) return new DevSettings { Enabled = false };
            var value = Json.Read<DevSettings>(path);
            if (value == null || value.QuietMilliseconds < 0 || value.QuietMilliseconds > 30000 || value.MinimumFreeBytes < 0 || value.MaximumSourceBytes < 1 || value.MaximumSourceBytes > uint.MaxValue - 16777216L)
                throw new IOException("The update settings are invalid.");
            string archive = value.TargetArchive;
            if (archive == null || archive != Path.GetFileName(archive) || !archive.StartsWith("!!!ContraX_Dev", StringComparison.OrdinalIgnoreCase) || !archive.EndsWith(".big", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Only a !!!ContraX_Dev*.big archive can be updated.");
            return value;
        }

        public void Save(string game)
        {
            string path = Path.Combine(game, FileName), temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Paths.PlainFile(path);
            Json.Write(temp, this);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        public void TurnOn(string source)
        {
            Enabled = true;
            Channel = "Dev";
            UpdateMode = "LocalFolder";
            SourcePath = source;
            RequireDropboxRunning = DropboxFolders().Any(d => source.StartsWith(d.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The chosen folder, or the shared Dev folder if it is synced to this PC; otherwise null.</summary>
        public string FindSource()
        {
            if (!string.IsNullOrWhiteSpace(SourcePath)) return SourcePath;
            var found = DropboxFolders().Select(d => Path.Combine(d, DropboxRelativePath)).Where(Directory.Exists).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        private static List<string> DropboxFolders()
        {
            var folders = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Dropbox") };
            foreach (var parent in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData })
            {
                string info = Path.Combine(Environment.GetFolderPath(parent), @"Dropbox\info.json");
                try
                {
                    if (File.Exists(info)) folders.AddRange(Json.Read<Dictionary<string, DropboxAccount>>(info).Values.Where(a => a != null && !string.IsNullOrEmpty(a.path)).Select(a => a.path));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return folders.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <summary>An account in Dropbox's own info.json, hence the lower case.</summary>
    public sealed class DropboxAccount
    {
        public string path;
    }
}
