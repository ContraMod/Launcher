using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Contra.DevSync
{
    /// <summary>A file Dev installed, and what was there before it.</summary>
    public sealed class InstalledItem
    {
        public string Path, Hash;
        public bool OriginKnown;
        public string OriginalHash, OriginalBackup;
    }

    /// <summary>full-state.json: what is installed. Also read and written by the older add-on.</summary>
    public sealed class FullState
    {
        public string Fingerprint, BuildId, UpdatedUtc;
        public string Channel = "Dev";
        public int SourceCount;
        public long SourceBytes;
        public List<InstalledItem> Items = new List<InstalledItem>();

        public static FullState Load(string game)
        {
            string path = FileTransaction.Target(game, FileTransaction.StatePath);
            var state = File.Exists(path) ? Json.Read<FullState>(path) : null;
            if (state == null || state.Items == null) return new FullState();
            // Earlier launchers listed an archive twice when the source had it both on and off.
            state.Items = state.Items.GroupBy(i => InstallPlan.Canonical(i.Path), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            return state;
        }

        /// <summary>Whether every installed file is still there and intact.</summary>
        public bool Matches(string game, CancellationToken token)
        {
            if (Items.Count == 0 || OnlinePackage.OlderInstalled(game, Items.Select(i => OnlinePackage.VersionOf(i.Path)).Max()).Any()) return false;
            foreach (var item in Items)
            {
                string path = FileTransaction.Target(game, item.Path);
                if (InstallPlan.IsSwitchable(item.Path))
                {
                    string other = FileTransaction.Target(game, InstallPlan.Switched(item.Path));
                    if (File.Exists(path) && File.Exists(other)) return false;
                    if (!File.Exists(path)) path = other;
                }
                if (FileTransaction.HashOrNull(path, token) != item.Hash) return false;
            }
            return true;
        }
    }

    /// <summary>Works out which game files an update, or turning Dev off, has to change.</summary>
    public static class InstallPlan
    {
        /// <summary>The launcher, and the parts of the add-on that older launchers needed. Never removed.</summary>
        private static readonly string[] LauncherFiles = { LauncherSwap.ExeName, "ContraDevSync.dll", "ContraDevSync.Apply.exe", "Mono.Cecil.dll" };
        private static readonly string[] GamePrograms = { "generals.exe", "generalszh.exe", "game.dat" };

        private static bool Has(string extension, string name) { return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase); }

        /// <summary>The launcher turns an archive off by renaming it from .big to .ctr. The Dev archive itself is always on.</summary>
        internal static bool IsSwitchable(string name) { return (Has(".big", name) || Has(".ctr", name)) && !IsDevArchive(name); }

        internal static bool IsDevArchive(string name) { return name.StartsWith("!!!ContraX_Dev", StringComparison.OrdinalIgnoreCase); }

        internal static string Switched(string name) { return Path.ChangeExtension(name, Has(".big", name) ? ".ctr" : ".big"); }

        internal static string Canonical(string name) { return Has(".ctr", name) ? Switched(name) : name; }

        /// <summary>
        /// The name a file has in the game folder, so that an archive the player turned on or off stays
        /// that way. A new one is on or off as it is in the source.
        /// </summary>
        internal static string InstalledName(string game, string name)
        {
            if (!IsSwitchable(name)) return name;
            string on = Canonical(name), off = Switched(on);
            bool isOn = File.Exists(FileTransaction.Target(game, on)), isOff = File.Exists(FileTransaction.Target(game, off));
            if (isOn && isOff) throw new UpdateException("Both " + on + " and " + off + " are in the game folder. Remove one of them, then retry.");
            return isOn ? on : isOff ? off : name;
        }

        /// <summary>
        /// What to install: no .bak files, and each archive once. A source may have it both as .big and as
        /// .ctr, but in the game folder that is one file. The newer one counts, or else the .ctr, which is
        /// also the one the launcher keeps when it finds both. All of them still count for the version, so
        /// that it is the same with earlier launchers.
        /// </summary>
        internal static List<AssetFile> Wanted(List<AssetFile> files)
        {
            return files.Where(f => !Has(".bak", f.Name)).GroupBy(f => !Paths.InRoots(f.Name) && IsSwitchable(f.Name) ? Canonical(f.Name) : f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(f => f.Ticks).ThenBy(f => Has(".big", f.Name)).First()).ToList();
        }

        /// <param name="files">
        /// All files of the update. Those that are not yet in the game folder or the Dev archive were
        /// copied to the "files" folder of the stage.
        /// </param>
        public static FullPlan Update(FullPlan plan, List<AssetFile> files, string archiveName, Action<UpdateProgress> report, CancellationToken token)
        {
            if (files.Any(f => f.Name.Equals(archiveName, StringComparison.OrdinalIgnoreCase))) throw new UpdateException("The update folder contains " + archiveName + ", which the launcher builds itself.");
            if (File.Exists(Path.ChangeExtension(Path.Combine(plan.Game, archiveName), ".ctr"))) throw new UpdateException("A disabled .ctr version of the Dev archive was found. Remove it, then retry.");
            var prior = FullState.Load(plan.Game);
            var state = new FullState { Fingerprint = plan.Fingerprint, BuildId = plan.BuildId, SourceCount = plan.SourceCount, SourceBytes = plan.SourceBytes };

            string archive = FileTransaction.Target(plan.Game, archiveName), built = Path.Combine(Directory.CreateDirectory(Path.Combine(plan.Stage, "generated")).FullName, "dev.big");
            var packed = files.Where(f => Paths.InRoots(f.Name)).ToList();
            var before = NamesIn(archive);
            plan.Removed.AddRange(before.Except(packed.Select(f => f.Name), StringComparer.OrdinalIgnoreCase));
            if (before.Count != packed.Count || packed.Any(f => f.FullPath != archive))
            {
                BigArchive.Build(packed, built, report, token);
                archive = built;
            }
            Install(plan, prior, state, archiveName, @"generated\dev.big", Hashing.File(archive, token), token);

            foreach (var file in files.Where(f => !Paths.InRoots(f.Name)))
            {
                token.ThrowIfCancellationRequested();
                bool launcher = file.Name.Equals(LauncherSwap.ExeName, StringComparison.OrdinalIgnoreCase);
                // A launcher from before this updater was built in would leave the player with no updates at all.
                if (launcher && !LauncherSwap.HasUpdater(file.FullPath))
                {
                    plan.Updated.Remove(file.Name);
                    continue;
                }
                Install(plan, prior, state, InstalledName(plan.Game, file.Name), @"files\" + file.Name, file.Hash, token);
                if (launcher && plan.Files.Any(f => f.Target.Equals(file.Name, StringComparison.OrdinalIgnoreCase))) plan.RestartRequired = true;
            }

            var installed = new HashSet<string>(state.Items.Select(i => Canonical(i.Path)), StringComparer.OrdinalIgnoreCase);
            var online = OnlinePackage.Latest(files);
            var onlineVersion = online == null ? null : OnlinePackage.VersionOf(online.Name);
            foreach (var old in prior.Items.Where(i => !installed.Contains(Canonical(i.Path))))
                if (onlineVersion == null || OnlinePackage.VersionOf(old.Path) == null || OnlinePackage.VersionOf(old.Path) > onlineVersion)
                    // What cannot be taken out safely is the player's from now on. It must not stop this update and every later one.
                    try { Retire(plan, old, token); }
                    catch (UpdateException ex) { UpdateLog.Write(plan.Game, ex.Message); }
            var program = plan.Files.FirstOrDefault(f => f.Remove && GamePrograms.Contains(f.Target, StringComparer.OrdinalIgnoreCase));
            if (program != null) throw new UpdateException("The update removes a program the game needs: " + program.Target + ". Ask the developer to put it back.");
            foreach (string name in OnlinePackage.OlderInstalled(plan.Game, onlineVersion))
                plan.Files.Add(new PlannedFile { Target = name, PreviousHash = Hashing.File(FileTransaction.Target(plan.Game, name), token), Remove = true });

            plan.Removed.AddRange(plan.Files.Where(f => f.Remove).Select(f => f.Target));
            return Finish(plan, state, token);
        }

        private static List<string> NamesIn(string archive)
        {
            try { return File.Exists(archive) ? BigArchive.Read(archive).Select(e => e.Name).ToList() : new List<string>(); }
            catch (IOException) { return new List<string>(); } // Damaged, so it is built again.
        }

        /// <summary>Plans the way back to the files from before Dev.</summary>
        /// <param name="kept">Receives the files that have to stay because they were changed since.</param>
        public static FullPlan Restore(FullPlan plan, List<string> kept, CancellationToken token)
        {
            Directory.CreateDirectory(Path.Combine(plan.Stage, "generated"));
            var state = new FullState();
            // The newest online package is needed to play online whether Dev is on or not.
            foreach (var old in FullState.Load(plan.Game).Items.Where(i => OnlinePackage.VersionOf(i.Path) == null))
            {
                try { Retire(plan, old, token); }
                catch (UpdateException)
                {
                    kept.Add(old.Path);
                    state.Items.Add(old);
                }
            }
            return Finish(plan, state, token);
        }

        private static FullPlan Finish(FullPlan plan, FullState state, CancellationToken token)
        {
            const string staged = @"generated\full-state.json";
            string path = Path.Combine(plan.Stage, staged);
            state.UpdatedUtc = DateTime.UtcNow.ToString("o");
            Json.Write(path, state);
            plan.Files.Add(new PlannedFile { Target = FileTransaction.StatePath, Staged = staged, Hash = Hashing.File(path, token), PreviousHash = FileTransaction.HashOrNull(FileTransaction.Target(plan.Game, FileTransaction.StatePath), token) });
            FileTransaction.Validate(plan);
            Json.Write(Path.Combine(plan.Stage, "plan.json"), plan);
            return plan;
        }

        private static void Install(FullPlan plan, FullState prior, FullState state, string target, string staged, string hash, CancellationToken token)
        {
            string previous = FileTransaction.HashOrNull(FileTransaction.Target(plan.Game, target), token);
            var old = prior.Items.FirstOrDefault(i => Canonical(i.Path).Equals(Canonical(target), StringComparison.OrdinalIgnoreCase));
            if (old != null && previous != null && previous != old.Hash && previous != hash)
            {
                plan.Replaced.Add(target);
                // The player's own file, so from now on it is the one that turning Dev off brings back.
                if (!IsDevArchive(target)) old = null;
            }
            var item = new InstalledItem
            {
                Path = target,
                Hash = hash,
                OriginKnown = old == null || old.OriginKnown,
                OriginalHash = old == null ? previous : old.OriginalHash,
                OriginalBackup = old == null ? null : old.OriginalBackup
            };
            // The first replacement is the one whose backup holds the player's own file.
            if (item.OriginKnown && item.OriginalHash != null && item.OriginalBackup == null && previous == item.OriginalHash && previous != hash)
                item.OriginalBackup = FileTransaction.BackupName(plan, target);
            state.Items.Add(item);
            if (previous != hash) plan.Files.Add(new PlannedFile { Target = target, Staged = staged, Hash = hash, PreviousHash = previous });
        }

        /// <summary>Takes out a file that Dev installed, putting back the one it replaced. Throws if the file has to stay.</summary>
        private static void Retire(FullPlan plan, InstalledItem old, CancellationToken token)
        {
            if (LauncherFiles.Contains(old.Path, StringComparer.OrdinalIgnoreCase)) return;
            string name = InstalledName(plan.Game, old.Path), current = FileTransaction.HashOrNull(FileTransaction.Target(plan.Game, name), token);
            if (current == null || current == old.OriginalHash) return;
            if (current != old.Hash) throw new UpdateException("A file that Dev no longer uses was changed on this PC, so it was kept: " + name);
            if (!old.OriginKnown) throw new UpdateException("It is not known whether this file was there before Dev, so it was kept: " + name);
            if (old.OriginalHash == null)
            {
                plan.Files.Add(new PlannedFile { Target = name, PreviousHash = current, Remove = true });
                return;
            }
            if (old.OriginalBackup == null || !old.OriginalBackup.StartsWith(FileTransaction.BackupsPath, StringComparison.OrdinalIgnoreCase)) throw new UpdateException("The backup of the original file is missing: " + name);
            string original = FileTransaction.Target(plan.Game, old.OriginalBackup), staged = @"generated\restore-" + Guid.NewGuid().ToString("N");
            if (FileTransaction.HashOrNull(original, token) != old.OriginalHash) throw new UpdateException("The backup of the original file is missing or damaged: " + name);
            File.Copy(original, FileTransaction.Target(plan.Stage, staged));
            plan.Files.Add(new PlannedFile { Target = name, Staged = staged, Hash = old.OriginalHash, PreviousHash = current });
        }
    }
}
