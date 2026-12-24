using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Contra.DevSync
{
    public sealed class UpdateOutcome
    {
        public bool Changed;
        public string BuildId;
        /// <summary>The files that were installed and taken out, and those the player had changed since the last update.</summary>
        public List<string> Updated = new List<string>(), Removed = new List<string>(), Replaced = new List<string>();
        /// <summary>Whether the source is no longer what was installed. Only looks at names, sizes and times.</summary>
        public Func<bool> IsOutdated;
        /// <summary>Set when the update includes a launcher: the plan for <see cref="LauncherSwap.Handoff"/>.</summary>
        public string PendingPlan;
    }

    /// <summary>
    /// Keeps the game folder the same as a folder that Dropbox, or anything else, syncs to this PC.
    /// The source is only ever read. Files are copied and checked before any game file is touched.
    /// </summary>
    public static class FolderSync
    {
        /// <summary>Publisher files at the top of the source that are not part of the game.</summary>
        private const string PublisherFolder = "__ContraUpdater";
        private static readonly string[] SystemFiles = { "desktop.ini", "thumbs.db", ".ds_store" };
        /// <summary>After something new arrives, or after Dropbox starts, more may follow for this long.</summary>
        private static readonly TimeSpan SyncTime = TimeSpan.FromMinutes(1);
        private const int Attempts = 5;

        /// <summary>Returns the full path of a usable source folder, or throws with what is wrong with it.</summary>
        public static string ValidateSource(string game, string source)
        {
            if (string.IsNullOrWhiteSpace(source)) throw new UpdateException("Click Source folder and choose the synced Dev folder.");
            source = Path.GetFullPath(Environment.ExpandEnvironmentVariables(source.Trim().Trim('"'))).TrimEnd('\\');
            game = Path.GetFullPath(game).TrimEnd('\\');
            if ((source + "\\").StartsWith(game + "\\", StringComparison.OrdinalIgnoreCase) || (game + "\\").StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("The game and update folders must be separate.");
            if (!Directory.Exists(source)) throw new UpdateException("Update folder not found. Click Source folder to select it.");
            for (var dir = new DirectoryInfo(source); dir != null; dir = dir.Parent) Paths.SafeCloudPath(dir.FullName);
            if (!Paths.Roots.All(name => Directory.Exists(Path.Combine(source, name))))
                throw new UpdateException("Select the update folder containing Art, Data, Maps and Window.");
            if (new[] { "merser-release.json", "mercer-release.json" }.Any(name => File.Exists(Path.Combine(source, PublisherFolder, name))))
                throw new UpdateException("This is the Merser folder. Select the Dev folder (!010).");
            return source;
        }

        /// <param name="fresh">Read and install everything from the source again, instead of only what differs from the game.</param>
        public static UpdateOutcome Run(string game, DevSettings settings, Action<UpdateProgress> report, CancellationToken token, Action beforeCommit = null, Action<int> afterFile = null, bool fresh = false)
        {
            game = Path.GetFullPath(game);
            Paths.PlainDirectory(game);
            string source = ValidateSource(game, settings.FindSource());
            GameProcesses.EnsureStopped();
            if (settings.RequireDropboxRunning) EnsureDropbox(report, token);

            using (Lock(game))
            using (var watch = new SourceWatch(source))
            {
                FileTransaction.Recover(game);
                CleanUp(game);
                for (int attempt = 1; ; attempt++)
                    try
                    {
                        WaitForSync(source, watch, attempt > 1, settings.QuietMilliseconds, report, token);
                        return Update(game, source, watch, settings, report, token, beforeCommit, afterFile, fresh);
                    }
                    // Files that vanish are being synced as well.
                    catch (IOException ex) when (attempt < Attempts && (ex is SourceChangedException || ex is FileNotFoundException || ex is DirectoryNotFoundException)) { }
            }
        }

        /// <summary>
        /// Waits until nothing in the source has changed for a while. Dropbox cannot be asked whether it is
        /// done: Windows has a status for that, but it says "idle" even during a sync.
        /// </summary>
        private static void WaitForSync(string source, SourceWatch watch, bool syncing, int quiet, Action<UpdateProgress> report, CancellationToken token)
        {
            report.Stage("Checking for updates...");
            DateTime now = DateTime.UtcNow;
            Func<DateTime, bool> recent = time => time > now - SyncTime && time <= now;
            syncing |= List(source).Any(f => recent(new DateTime(f.Ticks)) || recent(File.GetCreationTimeUtc(f.FullPath)));
            do
            {
                if (syncing) report.Stage("Waiting for Dropbox...");
                watch.Start();
                // Files arrive one after the other, with pauses while a large one is downloaded.
                if (token.WaitHandle.WaitOne(quiet * (syncing ? 5 : 1))) token.ThrowIfCancellationRequested();
            }
            while (watch.Changed && (syncing = true));
        }

        private static UpdateOutcome Update(string game, string source, SourceWatch watch, DevSettings settings, Action<UpdateProgress> report, CancellationToken token, Action beforeCommit, Action<int> afterFile, bool fresh)
        {
            var files = List(source);
            CheckFiles(files, settings);
            Paths.KeepOffline(files, token);
            watch.Start();
            Action assertUnchanged = () => watch.AssertUnchanged(files);
            string known = KnownFiles(game);
            if (!fresh) RecallHashes(known, files);
            var unread = files.Where(f => f.Hash == null).ToList();
            var reader = new Reader("Checking local update", unread, report, token);
            foreach (var file in unread) file.Hash = reader.Read(file, null);
            if (unread.Count > 0)
                FileTransaction.IfPossible(() =>
                {
                    File.Delete(known);
                    Json.Write(known, files);
                });
            assertUnchanged();

            string fingerprint = Fingerprint(files), buildId = fingerprint.Substring(0, 12).ToUpperInvariant();
            Func<bool> isOutdated = () => !Same(files, List(source));
            report.Stage("Verifying installed files...");
            var installed = FullState.Load(game);
            if (!fresh && installed.Channel == "Dev" && installed.Fingerprint == fingerprint && installed.Matches(game, token)) return new UpdateOutcome { BuildId = buildId, IsOutdated = isOutdated };

            var wanted = InstallPlan.Wanted(files);
            var ready = fresh ? new List<AssetFile>() : AlreadyInstalled(game, wanted, settings.TargetArchive, report, token);
            var names = new HashSet<string>(ready.Select(f => f.Name));
            var changed = wanted.Where(f => !names.Contains(f.Name)).ToList();
            CheckSpace(game, changed.Sum(f => f.Size) + files.Where(f => Paths.InRoots(f.Name)).Sum(f => f.Size) + settings.MinimumFreeBytes);
            return InStage(game, plan =>
            {
                plan.Fingerprint = fingerprint;
                plan.BuildId = buildId;
                plan.SourceCount = files.Count;
                plan.SourceBytes = files.Sum(f => f.Size);
                plan.Updated.AddRange(changed.Select(f => f.Name));
                var all = ready.Concat(CopyToStage(plan, changed, report, token)).ToList();
                var online = OnlinePackage.Latest(all);
                if (online != null && BigArchive.Read(online.FullPath).Count == 0) throw new UpdateException("The Generals Online package is empty. Wait for Dropbox to finish syncing and retry.");
                assertUnchanged();
                InstallPlan.Update(plan, all, settings.TargetArchive, report, token);
                if (beforeCommit != null) beforeCommit();
                assertUnchanged();
                var outcome = Install(plan, report, token, afterFile);
                outcome.IsOutdated = isOutdated;
                return outcome;
            });
        }

        private static bool Same(List<AssetFile> files, List<AssetFile> others)
        {
            return files.Count == others.Count && !files.Where((f, i) => f.Name != others[i].Name || f.Size != others[i].Size || f.Ticks != others[i].Ticks).Any();
        }

        private static string KnownFiles(string game) { return Path.Combine(game, FileTransaction.AreaName, "source-files.json"); }

        /// <summary>
        /// Fills in the hashes of files that have the size and time they had when they were last read. The
        /// list only saves time, so one that is missing or damaged is ignored.
        /// </summary>
        private static void RecallHashes(string path, List<AssetFile> files)
        {
            Paths.PlainFile(path);
            if (!File.Exists(path)) return;
            List<AssetFile> last;
            try { last = Json.Read<List<AssetFile>>(path) ?? new List<AssetFile>(); }
            catch (IOException) { return; }
            var known = last.ToLookup(f => f.FullPath);
            foreach (var file in files) file.Hash = known[file.FullPath].Where(f => f.Size == file.Size && f.Ticks == file.Ticks).Select(f => f.Hash).FirstOrDefault();
        }

        /// <summary>
        /// The files of the update that the game has already, found by reading the Dev archive and the
        /// files beside it. Each points to where it is now.
        /// </summary>
        private static List<AssetFile> AlreadyInstalled(string game, List<AssetFile> files, string archiveName, Action<UpdateProgress> report, CancellationToken token)
        {
            string archive = FileTransaction.Target(game, archiveName);
            var packed = new Dictionary<string, AssetFile>();
            try { if (File.Exists(archive)) packed = BigArchive.ReadFiles(archive, report, token).ToDictionary(f => f.Name); }
            catch (IOException ex) { UpdateLog.Write(game, "The Dev archive could not be read and is built again: " + ex.Message); }

            var found = new List<AssetFile>();
            foreach (var file in files)
            {
                AssetFile own;
                if (!Paths.InRoots(file.Name))
                {
                    string path = FileTransaction.Target(game, InstallPlan.InstalledName(game, file.Name));
                    own = new AssetFile { Name = file.Name, FullPath = path, Size = file.Size, Hash = FileTransaction.HashOrNull(path, token) };
                }
                else if (!packed.TryGetValue(file.Name, out own)) continue;
                if (own.Hash == file.Hash) found.Add(own);
            }
            return found;
        }

        /// <summary>Puts the files from before Dev back. Returns those that were changed since, which are left alone.</summary>
        public static List<string> Restore(string game, Action<UpdateProgress> report, CancellationToken token)
        {
            game = Path.GetFullPath(game);
            Paths.PlainDirectory(game);
            GameProcesses.EnsureStopped();
            using (Lock(game))
            {
                FileTransaction.Recover(game);
                CleanUp(game);
                report.Stage("Restoring previous files...");
                var kept = new List<string>();
                InStage(game, plan => Install(InstallPlan.Restore(plan, kept, token), report, token, null));
                FileTransaction.DeleteReplaced(game);
                return kept;
            }
        }

        /// <summary>Keeps a second launcher, or the one being replaced, from updating at the same time.</summary>
        internal static FileStream Lock(string game)
        {
            string area = Path.Combine(game, FileTransaction.AreaName), path = Path.Combine(area, "update.lock");
            Paths.PlainDirectory(area);
            Directory.CreateDirectory(area);
            Paths.PlainFile(path);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        /// <summary>
        /// Removes what earlier updates left behind. One that is neither finished nor a day old may be
        /// about to be installed by <see cref="LauncherSwap"/>.
        /// </summary>
        internal static void CleanUp(string game)
        {
            foreach (var stage in Directory.GetDirectories(Path.Combine(game, FileTransaction.AreaName), "client-*"))
            {
                try
                {
                    bool ended = new[] { "completed.json", "recovered-*.json", "rolled-back-*.json" }.Any(name => Directory.GetFiles(stage, name).Length > 0);
                    if (!ended && DateTime.UtcNow - Directory.GetCreationTimeUtc(stage) < TimeSpan.FromDays(1)) continue;
                    string helper = Path.Combine(stage, "apply-helper.exe");
                    if (File.Exists(helper)) File.Delete(helper);
                    FileTransaction.DeleteStage(game, stage);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            FileTransaction.DeleteReplaced(game);
        }

        private static UpdateOutcome InStage(string game, Func<FullPlan, UpdateOutcome> work)
        {
            string id = Guid.NewGuid().ToString("N"), stage = Path.Combine(game, FileTransaction.AreaName, "client-" + id);
            Directory.CreateDirectory(stage);
            UpdateOutcome outcome = null;
            try { return outcome = work(new FullPlan { Game = game, Stage = stage, Id = id }); }
            finally
            {
                bool needed = (outcome != null && outcome.PendingPlan != null) || FileTransaction.Interrupted(game);
                if (!needed) FileTransaction.DeleteStage(game, stage);
            }
        }

        private static UpdateOutcome Install(FullPlan plan, Action<UpdateProgress> report, CancellationToken token, Action<int> afterFile)
        {
            token.ThrowIfCancellationRequested();
            GameProcesses.EnsureStopped();
            var outcome = new UpdateOutcome { Changed = true, Updated = plan.Updated, Removed = plan.Removed, Replaced = plan.Replaced, BuildId = plan.BuildId };
            if (plan.RestartRequired)
            {
                outcome.PendingPlan = Path.Combine(plan.Stage, "plan.json");
                return outcome;
            }
            report.Stage("Installing verified files...");
            FileTransaction.Commit(plan, token, afterFile, GameProcesses.EnsureStopped);
            return outcome;
        }

        private static List<AssetFile> CopyToStage(FullPlan plan, List<AssetFile> files, Action<UpdateProgress> report, CancellationToken token)
        {
            string root = Path.Combine(plan.Stage, "files");
            Directory.CreateDirectory(root);
            var staged = new List<AssetFile>();
            var reader = new Reader("Preparing update", files, report, token);
            foreach (var file in files)
            {
                string destination = FileTransaction.Target(root, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (reader.Read(file, output) != file.Hash)
                    {
                        // The remembered hash may be the wrong one, and the next attempt would stop here again.
                        FileTransaction.IfPossible(() => File.Delete(KnownFiles(plan.Game)));
                        throw new SourceChangedException("Update files changed during preparation. Please retry.");
                    }
                    output.Flush(true);
                }
                staged.Add(new AssetFile { Name = file.Name, FullPath = destination, Size = file.Size, Hash = file.Hash });
            }
            return staged;
        }

        private static void CheckSpace(string game, long required)
        {
            if (new DriveInfo(Path.GetPathRoot(game)).AvailableFreeSpace < required)
                throw new UpdateException("At least " + Math.Ceiling(required / 1073741824.0) + " GB of free space is required.");
        }

        /// <summary>
        /// The version players compare before a match: the first 12 digits of this are shown. The older
        /// add-on computes it the same way, so both show the same version for the same files.
        /// </summary>
        private static string Fingerprint(List<AssetFile> files)
        {
            return Hashing.Bytes(Encoding.UTF8.GetBytes("ContraFull/v1\n" + string.Join("\n", files.Select(f => f.Name.ToLowerInvariant() + "\t" + f.Size + "\t" + f.Hash))));
        }

        private static List<AssetFile> List(string source)
        {
            var files = new List<AssetFile>();
            Walk(source, source, files);
            if (files.Count > 100000 || files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count) throw new IOException("The update folder has too many files.");
            return OnlinePackage.KeepLatest(files).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void Walk(string root, string folder, List<AssetFile> files)
        {
            Paths.SafeCloudPath(folder);
            foreach (var path in Directory.GetFiles(folder))
            {
                if (IsIgnored(Path.GetFileName(path))) continue;
                Paths.SafeCloudPath(path);
                var file = new FileInfo(path);
                files.Add(new AssetFile { Name = Paths.Asset(path.Substring(root.Length + 1)), FullPath = path, Size = file.Length, Ticks = file.LastWriteTimeUtc.Ticks });
            }
            foreach (var child in Directory.GetDirectories(folder))
                if (folder != root || !IsPublisherPath(Path.GetFileName(child))) Walk(root, child, files);
        }

        private static bool IsIgnored(string fileName) { return SystemFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase); }

        private static bool IsPublisherPath(string relative) { return relative.Split('\\')[0].Equals(PublisherFolder, StringComparison.OrdinalIgnoreCase); }

        private static void CheckFiles(List<AssetFile> files, DevSettings settings)
        {
            if (files.Sum(f => f.Size) > settings.MaximumSourceBytes) throw new UpdateException("The update folder exceeds the configured size limit.");
            if (!Paths.Roots.All(root => files.Any(f => f.Name.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))) throw new UpdateException("Update files are missing. Wait for Dropbox to finish syncing and retry.");
            foreach (var file in files)
            {
                if (file.Name.IndexOf("conflicted copy", StringComparison.OrdinalIgnoreCase) >= 0) throw new UpdateException("The update folder contains a conflicted copy. Ask the developer to resolve it: " + file.Name);
                if (file.Name.Equals(DevSettings.FileName, StringComparison.OrdinalIgnoreCase)) throw new UpdateException("The shared update folder must not contain " + DevSettings.FileName + ". Ask the developer to remove it.");
                if (file.Name.StartsWith(FileTransaction.AreaName + "\\", StringComparison.OrdinalIgnoreCase)) throw new UpdateException("The shared update folder must not contain a " + FileTransaction.AreaName + " folder. Ask the developer to remove it.");
            }
        }

        /// <summary>When Dropbox was started, or null if it is not running.</summary>
        private static DateTime? DropboxStart()
        {
            DateTime? first = null;
            foreach (var client in Process.GetProcessesByName("Dropbox"))
                using (client)
                {
                    DateTime start = DateTime.MinValue;
                    try { start = client.StartTime; }
                    catch (System.ComponentModel.Win32Exception) { } // Of another user, so not started by this launcher.
                    catch (InvalidOperationException) { continue; } // It has just ended.
                    if (first == null || start < first) first = start;
                }
            return first;
        }

        private static void EnsureDropbox(Action<UpdateProgress> report, CancellationToken token)
        {
            StartDropbox(report, token);
            // Right after its start, Dropbox does not know yet what is new.
            while (DateTime.Now - DropboxStart() < SyncTime)
            {
                report.Stage("Waiting for Dropbox...");
                if (token.WaitHandle.WaitOne(500)) token.ThrowIfCancellationRequested();
            }
        }

        private static void StartDropbox(Action<UpdateProgress> report, CancellationToken token)
        {
            if (DropboxStart() != null) return;
            string installed = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData }
                .Select(folder => Path.Combine(Environment.GetFolderPath(folder), @"Dropbox\Client\Dropbox.exe")).FirstOrDefault(File.Exists);
            if (installed != null)
            {
                report.Stage("Starting Dropbox...");
                // By way of Explorer, as Dropbox would otherwise run as administrator like the launcher.
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorer, "\"" + installed + "\"") { UseShellExecute = false }).Dispose();
                for (int i = 0; i < 30; i++)
                {
                    if (token.WaitHandle.WaitOne(500)) token.ThrowIfCancellationRequested();
                    if (DropboxStart() != null) return;
                }
            }
            throw new UpdateException("Start Dropbox, wait for sync to finish, then click Retry update.");
        }

        /// <summary>Notices anything changing in the source while an update is being prepared from it.</summary>
        private sealed class SourceWatch : IDisposable
        {
            private readonly string source;
            private readonly FileSystemWatcher watcher;
            private int changes;

            public SourceWatch(string source)
            {
                this.source = source;
                watcher = new FileSystemWatcher(source)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                };
                FileSystemEventHandler changed = (s, e) => Count(e.Name);
                watcher.Changed += changed;
                watcher.Created += changed;
                watcher.Deleted += changed;
                watcher.Renamed += (s, e) => { Count(e.Name); Count(e.OldName); };
                watcher.Error += (s, e) => Interlocked.Increment(ref changes);
                watcher.EnableRaisingEvents = true;
            }

            public bool Changed { get { return Volatile.Read(ref changes) != 0; } }

            /// <summary>Forgets the changes so far; those to the listed files still show in the list.</summary>
            public void Start() { Volatile.Write(ref changes, 0); }

            private void Count(string name)
            {
                if (name == null || (!IsPublisherPath(name) && !IsIgnored(Path.GetFileName(name)))) Interlocked.Increment(ref changes);
            }

            public void AssertUnchanged(List<AssetFile> files)
            {
                // Watchers can miss events, so the list is compared as well.
                if (Changed || !Same(files, List(source)))
                    throw new SourceChangedException("Update files are changing. Wait for Dropbox to finish syncing and retry.");
            }

            public void Dispose() { watcher.Dispose(); }
        }

        /// <summary>Reads source files one after the other, reporting progress over all of them.</summary>
        private sealed class Reader
        {
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private readonly TransferMeter meter = new TransferMeter();
            private readonly string stage;
            private readonly long total;
            private readonly Action<UpdateProgress> report;
            private readonly CancellationToken token;
            private long bytes;
            private double lastReport;

            public Reader(string stage, List<AssetFile> files, Action<UpdateProgress> report, CancellationToken token)
            {
                this.stage = stage;
                this.report = report;
                this.token = token;
                total = files.Sum(f => f.Size);
            }

            /// <summary>Returns the hash of the file, which must not change meanwhile.</summary>
            public string Read(AssetFile file, Stream output)
            {
                file.AssertUnchanged();
                using (var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var sha = SHA256.Create())
                {
                    var buffer = new byte[262144];
                    long count = 0;
                    int read;
                    while ((read = ReadBlock(input, buffer)) > 0)
                    {
                        if (output != null) output.Write(buffer, 0, read);
                        sha.TransformBlock(buffer, 0, read, buffer, 0);
                        count += read;
                        bytes += read;
                        double now = clock.Elapsed.TotalSeconds;
                        if (now - lastReport < 0.15 && bytes != total) continue;
                        report(meter.Sample(stage, bytes, total, now));
                        lastReport = now;
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    file.AssertUnchanged();
                    if (count != file.Size) throw new SourceChangedException("An update file changed while being read: " + file.Name + ". Please retry.");
                    return Hashing.Hex(sha.Hash);
                }
            }

            /// <summary>Reading an online-only file waits for Dropbox to download it, which may never finish.</summary>
            private int ReadBlock(Stream input, byte[] buffer)
            {
                token.ThrowIfCancellationRequested();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(90));
                    try { return input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new UpdateException("Dropbox is not responding. Resume its sync, then retry the update.");
                    }
                }
            }
        }
    }
}
