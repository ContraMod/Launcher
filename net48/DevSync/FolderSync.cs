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

        public static UpdateOutcome Run(string game, DevSettings settings, Action<UpdateProgress> report, CancellationToken token, Action beforeCommit = null, Action<int> afterFile = null)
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

                report.Stage("Checking local update folder...");
                var files = List(source);
                CheckFiles(files, settings);
                Paths.KeepOffline(files, token);
                watch.Start();
                Action assertUnchanged = () => watch.AssertUnchanged(files);
                if (token.WaitHandle.WaitOne(settings.QuietMilliseconds)) token.ThrowIfCancellationRequested();
                assertUnchanged();
                var reader = new Reader("Checking local update", "Reading the synced update folder.", files, report, token);
                foreach (var file in files) file.Hash = reader.Read(file, null);
                assertUnchanged();

                string fingerprint = Fingerprint(files), buildId = fingerprint.Substring(0, 12).ToUpperInvariant();
                report.Stage("Verifying installed files...");
                var installed = FullState.Load(game);
                if (installed.Channel == "Dev" && installed.Fingerprint == fingerprint && installed.Matches(game, token)) return new UpdateOutcome { BuildId = buildId };

                long size = files.Sum(f => f.Size);
                CheckSpace(game, size * 3 + settings.MinimumFreeBytes);
                return InStage(game, plan =>
                {
                    plan.Fingerprint = fingerprint;
                    plan.BuildId = buildId;
                    plan.SourceCount = files.Count;
                    plan.SourceBytes = size;
                    var staged = CopyToStage(plan, files, report, token);
                    var online = OnlinePackage.Latest(staged);
                    if (online != null && BigArchive.Read(online.FullPath).Count == 0) throw new UpdateException("The Generals Online package is empty. Wait for Dropbox to finish syncing and retry.");
                    assertUnchanged();
                    InstallPlan.Update(plan, staged, settings.TargetArchive, report, token);
                    if (beforeCommit != null) beforeCommit();
                    assertUnchanged();
                    return Install(plan, report, token, afterFile);
                });
            }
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
            var outcome = new UpdateOutcome { Changed = true, BuildId = plan.BuildId };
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
            var reader = new Reader("Preparing update", "Preparing verified game files.", files, report, token);
            foreach (var file in files)
            {
                string destination = FileTransaction.Target(root, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (reader.Read(file, output) != file.Hash) throw new UpdateException("Update files changed during preparation. Please retry.");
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

        private static bool DropboxRunning()
        {
            var clients = Process.GetProcessesByName("Dropbox");
            foreach (var client in clients) client.Dispose();
            return clients.Length > 0;
        }

        private static void EnsureDropbox(Action<UpdateProgress> report, CancellationToken token)
        {
            if (DropboxRunning()) return;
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
                    if (DropboxRunning()) return;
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

            /// <summary>Forgets the changes so far; those to the listed files still show in the list.</summary>
            public void Start() { Volatile.Write(ref changes, 0); }

            private void Count(string name)
            {
                if (name == null || (!IsPublisherPath(name) && !IsIgnored(Path.GetFileName(name)))) Interlocked.Increment(ref changes);
            }

            public void AssertUnchanged(List<AssetFile> files)
            {
                // Watchers can miss events, so the list is compared as well.
                var now = List(source);
                if (Volatile.Read(ref changes) != 0 || now.Count != files.Count || files.Where((f, i) => f.Name != now[i].Name || f.Size != now[i].Size || f.Ticks != now[i].Ticks).Any())
                    throw new UpdateException("Update files are changing. Wait for Dropbox to finish syncing and retry.");
            }

            public void Dispose() { watcher.Dispose(); }
        }

        /// <summary>Reads source files one after the other, reporting progress over all of them.</summary>
        private sealed class Reader
        {
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private readonly TransferMeter meter = new TransferMeter();
            private readonly string stage, detail;
            private readonly long total;
            private readonly Action<UpdateProgress> report;
            private readonly CancellationToken token;
            private long bytes;
            private double lastReport;

            public Reader(string stage, string detail, List<AssetFile> files, Action<UpdateProgress> report, CancellationToken token)
            {
                this.stage = stage;
                this.detail = detail;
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
                        var progress = meter.Sample(stage, bytes, total, now);
                        progress.Detail = detail;
                        report(progress);
                        lastReport = now;
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    file.AssertUnchanged();
                    if (count != file.Size) throw new UpdateException("An update file changed while being read: " + file.Name + ". Please retry.");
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
