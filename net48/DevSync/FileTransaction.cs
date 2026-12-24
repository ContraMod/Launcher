using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Contra.DevSync
{
    public sealed class PlannedFile
    {
        public string Target, Staged, Hash, PreviousHash;
        public bool Remove;
    }

    /// <summary>Everything one update will change, saved as plan.json and, while it runs, as the journal.</summary>
    public sealed class FullPlan
    {
        public string Game, Stage, Id, BuildId, Fingerprint;
        public bool RestartRequired;
        public List<PlannedFile> Files = new List<PlannedFile>();
        public int SourceCount;
        public long SourceBytes;
        /// <summary>For telling the player, see <see cref="UpdateOutcome"/>.</summary>
        public List<string> Updated = new List<string>(), Removed = new List<string>(), Replaced = new List<string>();
    }

    /// <summary>
    /// Replaces a set of game files all together or not at all. The journal survives a crash, after
    /// which <see cref="Recover"/> puts the previous files back.
    /// </summary>
    public static class FileTransaction
    {
        /// <summary>The updater's own folder inside the game folder.</summary>
        public const string AreaName = ".ContraDevSync";
        public const string StatePath = AreaName + @"\full-state.json";
        public const string BackupsPath = AreaName + @"\backups\";

        public static string Target(string game, string relative)
        {
            string full = Path.GetFullPath(Path.Combine(game, Paths.Asset(relative)));
            if (!full.StartsWith(Path.GetFullPath(game).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException("The path points outside the game folder.");
            Paths.PlainDirectory(Path.GetDirectoryName(full));
            Paths.PlainFile(full);
            return full;
        }

        public static string HashOrNull(string path, CancellationToken token) { return File.Exists(path) ? Hashing.File(path, token) : null; }

        public static string BackupName(FullPlan plan, string target) { return BackupsPath + "full-" + plan.Id + "\\" + target; }

        private static string Backup(FullPlan plan, PlannedFile file) { return Target(plan.Game, BackupName(plan, file.Target)); }

        private static string Journal(string game) { return Path.Combine(game, AreaName, "active-full-update.json"); }

        public static bool Interrupted(string game) { return File.Exists(Journal(game)); }

        public static void Validate(FullPlan plan)
        {
            if (plan == null || plan.Id == null || plan.Id.Length != 32 || !plan.Id.All(Uri.IsHexDigit)) throw new IOException("The update plan is damaged.");
            if (!Path.GetFullPath(plan.Stage).Equals(Path.Combine(Path.GetFullPath(plan.Game), AreaName, "client-" + plan.Id), StringComparison.OrdinalIgnoreCase)) throw new IOException("The temporary update folder is not recognized.");
            if (plan.Files == null || plan.Files.Count > 100000) throw new IOException("The update file list is invalid.");
            Paths.PlainDirectory(plan.Stage);

            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in plan.Files)
            {
                if (!targets.Add(item.Target)) throw new IOException("The update contains a duplicate destination path.");
                Target(plan.Game, item.Target);
                bool reserved = item.Target.StartsWith(AreaName + "\\", StringComparison.OrdinalIgnoreCase);
                if (reserved && (item.Remove || item.Target != StatePath)) throw new IOException("Changes to the reserved updater area are not allowed.");
                if (item.PreviousHash != null && !Hashing.IsHash(item.PreviousHash)) throw new IOException("The update plan contains an invalid checksum.");
                if (item.Remove)
                {
                    if (item.Hash != null || item.Staged != null || item.PreviousHash == null) throw new IOException("The removal plan is invalid.");
                }
                else
                {
                    Target(plan.Stage, item.Staged);
                    if (!Hashing.IsHash(item.Hash)) throw new IOException("The update plan contains an invalid checksum.");
                }
            }
        }

        public static void Commit(FullPlan plan, CancellationToken token, Action<int> afterFile = null, Action beforeWrite = null)
        {
            Validate(plan);
            string journal = Journal(plan.Game);
            Paths.PlainFile(journal);
            if (File.Exists(journal)) throw new IOException("The previous interrupted update must be recovered first.");
            foreach (var item in plan.Files)
            {
                if (HashOrNull(Target(plan.Game, item.Target), token) != item.PreviousHash) throw new UpdateException("A game file changed during preparation: " + item.Target + ". Please retry.");
                if (!item.Remove && Hashing.File(Target(plan.Stage, item.Staged), token) != item.Hash) throw new IOException("A prepared update file is damaged: " + item.Target);
                Directory.CreateDirectory(Path.GetDirectoryName(Backup(plan, item)));
            }
            token.ThrowIfCancellationRequested();
            if (beforeWrite != null) beforeWrite();

            string prepared = Path.Combine(plan.Stage, "journal-prepared-" + Guid.NewGuid().ToString("N") + ".json");
            Json.Write(prepared, plan);
            File.Move(prepared, journal);
            try
            {
                for (int i = 0; i < plan.Files.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (beforeWrite != null) beforeWrite();
                    var item = plan.Files[i];
                    string target = Target(plan.Game, item.Target);
                    if (HashOrNull(target, token) != item.PreviousHash) throw new UpdateException("A game file changed before replacement: " + item.Target + ". Please retry.");
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    // Windows does not replace read-only files.
                    if (item.PreviousHash != null) File.SetAttributes(target, FileAttributes.Normal);
                    if (item.Remove) File.Move(target, Backup(plan, item));
                    else if (item.PreviousHash != null) File.Replace(Target(plan.Stage, item.Staged), target, Backup(plan, item));
                    else File.Move(Target(plan.Stage, item.Staged), target);
                    if (afterFile != null) afterFile(i);
                }
                // Moving the journal away is what makes the whole set final. A crash before this rolls everything back.
                File.Move(journal, Path.Combine(plan.Stage, "completed.json"));
            }
            catch
            {
                Rollback(plan);
                File.Move(journal, Path.Combine(plan.Stage, "rolled-back-" + Guid.NewGuid().ToString("N") + ".json"));
                throw;
            }
        }

        /// <summary>Undoes an update that was cut off, for example by a power loss. Returns whether there was one.</summary>
        public static bool Recover(string game)
        {
            string journal = Journal(game);
            Paths.PlainFile(journal);
            if (!File.Exists(journal)) return false;
            var plan = Json.Read<FullPlan>(journal);
            Validate(plan);
            if (!Path.GetFullPath(plan.Game).Equals(Path.GetFullPath(game), StringComparison.OrdinalIgnoreCase)) throw new IOException("The recovery journal belongs to a different game folder.");
            Rollback(plan);
            File.Move(journal, Path.Combine(plan.Stage, "recovered-" + Guid.NewGuid().ToString("N") + ".json"));
            return true;
        }

        private static void Rollback(FullPlan plan)
        {
            Validate(plan);
            foreach (var item in Enumerable.Reverse(plan.Files))
            {
                string target = Target(plan.Game, item.Target), backup = Backup(plan, item), current = HashOrNull(target, CancellationToken.None);
                if (current == item.PreviousHash) continue;
                // The new file is still waiting in the stage, so this one was never touched.
                if (!item.Remove && File.Exists(Target(plan.Stage, item.Staged)) && !File.Exists(backup)) continue;
                if (current != null && current != item.Hash) throw new IOException("Recovery stopped because another program changed a file. Backups have been kept: " + target);
                // A short name, as the game may already be deep in a folder tree.
                string rejected = Target(plan.Game, AreaName + @"\rejected\" + plan.Id + "\\" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.GetDirectoryName(rejected));
                if (item.PreviousHash == null)
                {
                    if (File.Exists(target)) File.Move(target, rejected);
                    continue;
                }
                if (HashOrNull(backup, CancellationToken.None) != item.PreviousHash) throw new IOException("An intact backup could not be found: " + item.Target);
                if (File.Exists(target)) File.Replace(backup, target, rejected);
                else File.Move(backup, target);
            }
        }

        /// <summary>Deletes one of the updater's own client-* folders, and nothing else.</summary>
        public static void DeleteStage(string game, string stage)
        {
            string area = Path.Combine(Path.GetFullPath(game), AreaName), full = Path.GetFullPath(stage);
            if (!Path.GetDirectoryName(full).Equals(area, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("client-")) throw new IOException("Refusing to clean an unknown folder.");
            if (Directory.Exists(full)) DeleteTree(full);
        }

        /// <summary>
        /// Deletes what updates replaced, or each would leave a copy of the whole Dev archive. Only files
        /// that Dev had installed go: the state saved along with them tells which those are. Of the player's
        /// own files one copy each stays, as does everything that turning Dev off needs. A Dev archive that
        /// was changed by hand stays for a week.
        /// </summary>
        public static void DeleteReplaced(string game)
        {
            string area = Path.Combine(game, AreaName), backups = Path.Combine(area, "backups"), rejected = Path.Combine(area, "rejected");
            // Rolled back updates: new files only, see Rollback.
            if (Directory.Exists(rejected)) IfPossible(() => DeleteTree(rejected));
            if (!Directory.Exists(backups) || !File.Exists(Path.Combine(game, StatePath))) return;

            var needed = new HashSet<string>(FullState.Load(game).Items.Where(i => i.OriginalBackup != null).Select(i => Path.Combine(game, i.OriginalBackup)), StringComparer.OrdinalIgnoreCase);
            var kept = new HashSet<string>();
            foreach (string file in needed.Where(File.Exists)) IfPossible(() => kept.Add(Hashing.File(file, CancellationToken.None)));
            foreach (string set in Directory.GetDirectories(backups, "full-*").OrderByDescending(Directory.GetCreationTimeUtc))
                IfPossible(() =>
                {
                    bool old = DateTime.UtcNow - Directory.GetCreationTimeUtc(set) > TimeSpan.FromDays(7);
                    string state = Path.Combine(set, StatePath);
                    var installed = new HashSet<string>(File.Exists(state) ? Json.Read<FullState>(state).Items.Select(i => i.Hash) : new string[0]);
                    bool empty = true;
                    foreach (string file in Directory.GetFiles(set, "*", SearchOption.AllDirectories).Where(f => !f.Equals(state, StringComparison.OrdinalIgnoreCase)))
                    {
                        Paths.PlainDirectory(Path.GetDirectoryName(file));
                        Paths.PlainFile(file);
                        string hash = needed.Contains(file) ? null : Hashing.File(file, CancellationToken.None);
                        if (hash != null && (installed.Contains(hash) || (old && InstallPlan.IsDevArchive(Path.GetFileName(file))) || !kept.Add(hash))) File.Delete(file);
                        else empty = false;
                    }
                    if (empty) DeleteTree(set);
                });
        }

        /// <summary>For cleaning up: what is in use now is tried again next time.</summary>
        internal static void IfPossible(Action action)
        {
            try { action(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void DeleteTree(string folder)
        {
            Paths.PlainDirectory(folder);
            foreach (var child in Directory.GetDirectories(folder)) DeleteTree(child);
            foreach (var file in Directory.GetFiles(folder))
            {
                Paths.PlainFile(file);
                File.Delete(file);
            }
            Directory.Delete(folder);
        }
    }
}
