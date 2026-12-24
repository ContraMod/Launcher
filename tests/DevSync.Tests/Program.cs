using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Contra.DevSync.Tests
{
    /// <summary>Runs the updater against small game and source folders made in the temp folder.</summary>
    internal static class Program
    {
        private static readonly CancellationToken None = CancellationToken.None;
        private static string root, source, game;
        private static int passed;

        private static string Archive { get { return Path.Combine(game, "!!!ContraX_Dev.big"); } }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--crash")
            {
                FileTransaction.Commit(Json.Read<FullPlan>(args[1]), None, i => { if (i == 0) Environment.Exit(71); });
                return 72;
            }
            var others = GameProcesses.Others;
            // The developer may well have the game or WorldBuilder open.
            GameProcesses.Others = () => new List<string>();
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            if (args.Length > 0 && args[0] == LauncherSwap.ApplyArgument) return LauncherSwap.Apply(Environment.GetCommandLineArgs());
            if (Path.GetFileName(exe) == LauncherSwap.ExeName) return ActAsLauncher();

            root = Path.Combine(Path.GetTempPath(), "DevSyncTests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Updating();
                Comparing();
                Programs(others);
                Launchers();
                // A netcoreapp3.1 exe can only be copied like the launcher once it is published as a single file.
                if (File.Exists(Path.ChangeExtension(exe, ".dll"))) Console.WriteLine("SKIPPED: replacing a running launcher");
                else Replacing();
                OnlinePackages();
                TurningOff();
                Transactions();
                SettingsAndState();
                GameOptions();
                Interface();
                Console.WriteLine("PASS TOTAL: " + passed);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FAILED after " + passed + ": " + ex);
                return 1;
            }
            finally { Directory.Delete(root, true); }
        }

        private static void Test(string name, Action test)
        {
            try { test(); }
            catch (Exception ex) { throw new Exception(name, ex); }
            Console.WriteLine("PASS " + ++passed + ": " + name);
        }

        private static void Check(bool ok) { if (!ok) throw new Exception("Assertion failed"); }

        private static T Throws<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T ex) { return ex; }
            throw new Exception("Expected " + typeof(T).Name);
        }

        private static string Put(string folder, string name, string text)
        {
            string path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
            return path;
        }

        private static string Get(string name) { return File.ReadAllText(Path.Combine(game, name)); }
        private static bool Exists(string name) { return File.Exists(Path.Combine(game, name)); }
        private static string Hash(string path) { return Hashing.File(path, None); }

        /// <summary>A fresh source folder, and a game folder that has not seen it yet.</summary>
        private static void Start(string name)
        {
            source = Path.Combine(root, name, "source");
            game = Path.Combine(root, name, "game");
            Directory.CreateDirectory(game);
            foreach (string folder in Paths.Roots) Put(source, folder + @"\test.dat", folder + "-v1");
            Put(source, "Changelog.txt", "log-v1");
            Put(source, "extra.big", "addon-v1");
            Put(source, "generalszh.exe", "engine-v1");
            Put(source, @"new-folder\sub\sample.dat", "extra-v1");
            Put(source, @"__ContraUpdater\latest.json", "publisher file");
            Put(source, "desktop.ini", "windows file");
        }

        private static DevSettings Settings() { return new DevSettings { SourcePath = source, QuietMilliseconds = 0, MinimumFreeBytes = 0, RequireDropboxRunning = false }; }

        private static UpdateOutcome Run(DevSettings settings = null, Action beforeCommit = null, Action<int> afterFile = null, CancellationToken token = default(CancellationToken))
        {
            return FolderSync.Run(game, settings ?? Settings(), progress => { }, token, beforeCommit, afterFile);
        }

        private static List<string> Restore() { return FolderSync.Restore(game, progress => { }, None); }

        /// <summary>The contents of the files in the backups, without the saved states.</summary>
        private static string Backups()
        {
            return string.Join(",", Directory.GetFiles(Path.Combine(game, FileTransaction.BackupsPath), "*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(FileTransaction.StatePath)).Select(f => Path.GetFileName(f) == Path.GetFileName(Archive) ? "archive" : File.ReadAllText(f)).OrderBy(t => t));
        }

        private static void Updating()
        {
            Start("updating");
            Put(game, "personal.txt", "keep");
            Test("Resources go into the Dev archive and everything else beside the game", () =>
            {
                Check(Run().Changed);
                Check(BigArchive.Read(Archive).Select(e => e.Name).SequenceEqual(new[] { @"Art\test.dat", @"Data\test.dat", @"Maps\test.dat", @"Window\test.dat" }));
                Check(Get(@"new-folder\sub\sample.dat") == "extra-v1" && Get("extra.big") == "addon-v1" && Get("generalszh.exe") == "engine-v1");
                Check(!Directory.Exists(Path.Combine(game, "__ContraUpdater")) && !Exists("desktop.ini") && !Directory.Exists(Path.Combine(game, "Art")));
            });
            Test("Nothing is replaced when nothing changed", () =>
            {
                DateTime time = File.GetLastWriteTimeUtc(Archive);
                Check(!Run().Changed && File.GetLastWriteTimeUtc(Archive) == time && Backups() == "");
            });
            Test("A changed resource gives a new archive and version", () =>
            {
                string before = Hash(Archive), build = Run().BuildId;
                Put(source, @"Data\test.dat", "Data-v2");
                var outcome = Run();
                Check(outcome.Changed && outcome.BuildId != build && Hash(Archive) != before);
            });
            Test("An archive the player turned off stays off but is updated", () =>
            {
                File.Move(Path.Combine(game, "extra.big"), Path.Combine(game, "extra.ctr"));
                Check(!Run().Changed);
                Put(source, "extra.big", "addon-v2");
                Check(Run().Changed && !Exists("extra.big") && Get("extra.ctr") == "addon-v2");
                File.Move(Path.Combine(game, "extra.ctr"), Path.Combine(game, "extra.big"));
                Check(!Run().Changed);
            });
            Test("An archive that comes turned off stays off until the player turns it on", () =>
            {
                Put(source, "option.ctr", "option-v1");
                Check(Run().Changed && !Exists("option.big") && Get("option.ctr") == "option-v1" && !Run().Changed);
                File.Move(Path.Combine(game, "option.ctr"), Path.Combine(game, "option.big"));
                Check(!Run().Changed);
                Put(source, "option.ctr", "option-v2");
                Check(Run().Changed && !Exists("option.ctr") && Get("option.big") == "option-v2" && !Run().Changed);
            });
            Test("An archive that comes both on and off is one file in the game folder", () =>
            {
                Action<string> pair = text =>
                {
                    Put(source, "pair.ctr", text);
                    Put(source, "pair.big", text);
                    File.SetLastWriteTimeUtc(Path.Combine(source, "pair.ctr"), File.GetLastWriteTimeUtc(Path.Combine(source, "pair.big")));
                };
                pair("pair-v1");
                Check(Run().Changed && !Exists("pair.big") && Get("pair.ctr") == "pair-v1" && !Run().Changed);
                pair("pair-v2");
                Check(Run().Updated.Count == 1 && !Exists("pair.big") && Get("pair.ctr") == "pair-v2" && !Run().Changed);
                File.Move(Path.Combine(game, "pair.ctr"), Path.Combine(game, "pair.big"));
                Put(source, "pair.big", "pair-v3");
                File.SetLastWriteTimeUtc(Path.Combine(source, "pair.ctr"), DateTime.UtcNow.AddMinutes(-5));
                Check(Run().Changed && !Exists("pair.ctr") && Get("pair.big") == "pair-v3" && !Run().Changed);

                // As earlier launchers left it.
                string path = Path.Combine(game, FileTransaction.StatePath);
                var state = Json.Read<FullState>(path);
                state.Items.Add(state.Items.Single(i => i.Path == "pair.big"));
                File.Delete(path);
                Json.Write(path, state);
                File.Delete(Path.Combine(source, "pair.big"));
                File.Delete(Path.Combine(source, "pair.ctr"));
                Check(Run().Removed.Count == 1 && !Exists("pair.big") && !Run().Changed);
            });
            Test("Having an archive both on and off stops the update", () =>
            {
                Put(game, "extra.ctr", "second copy");
                Put(source, "extra.big", "addon-v3");
                Throws<UpdateException>(() => Run());
                Check(Get("extra.big") == "addon-v2");
                File.Delete(Path.Combine(game, "extra.ctr"));
                Run();
            });
            Test("A source that changes meanwhile leaves the installed version as it was", () =>
            {
                string archive = Hash(Archive), state = Get(FileTransaction.StatePath);
                Put(source, @"Art\test.dat", "Art-v2");
                Throws<UpdateException>(() => Run(null, () => Put(source, @"Window\test.dat", "Window-v2")));
                Check(Hash(Archive) == archive && Get(FileTransaction.StatePath) == state);
                Check(Run().Changed);
            });
            Test("One that changes only once is read again without the player having to retry", () =>
            {
                int times = 0;
                Put(source, @"Art\test.dat", "Art-once");
                Check(Run(null, () => { if (times++ == 0) Put(source, @"Window\test.dat", "Window-once"); }).Changed && times == 2);
                Check(Packed(@"Art\test.dat") == "Art-once" && Packed(@"Window\test.dat") == "Window-once" && !Run().Changed);
            });
            Test("While files are still arriving, the update waits for the last one", () =>
            {
                var patient = Settings();
                patient.QuietMilliseconds = 100;
                int arrived = 0;
                Put(source, @"Data\test.dat", "Data-first");
                var clock = Stopwatch.StartNew();
                FolderSync.Run(game, patient, p =>
                {
                    if (!p.Stage.StartsWith("Waiting for Dropbox") || ++arrived > 3) return;
                    string text = "late-" + arrived;
                    // Well within the half second that the update waits each time.
                    System.Threading.Tasks.Task.Delay(150).ContinueWith(done => Put(source, @"Data\late.dat", text));
                }, None);
                Check(arrived == 4 && clock.ElapsedMilliseconds >= 2000 && Packed(@"Data\test.dat") == "Data-first" && Packed(@"Data\late.dat") == "late-3" && !Run().Changed);
                File.Delete(Path.Combine(source, @"Data\late.dat"));
                Run();
            });
            Test("Backup files in the source are not installed", () =>
            {
                Put(source, @"Art\W3D\test.W3D.bak", "x");
                Put(source, "notes.bak", "x");
                Check(Run().Updated.Count == 0 && Packed(@"Art\W3D\test.W3D.bak") == null && !Exists("notes.bak") && !Run().Changed);
            });
            Test("A cancelled update changes nothing", () =>
            {
                string archive = Hash(Archive);
                Put(source, @"Art\test.dat", "Art-v3");
                Throws<OperationCanceledException>(() => Run(token: new CancellationToken(true)));
                Check(Hash(Archive) == archive);
            });
            Test("A failure halfway puts every file back", () =>
            {
                string archive = Hash(Archive);
                Throws<IOException>(() => Run(null, null, i => { throw new IOException("injected"); }));
                Check(Hash(Archive) == archive && Directory.Exists(Path.Combine(game, FileTransaction.AreaName, "rejected")));
                Check(Run().Changed && !Directory.Exists(Path.Combine(game, FileTransaction.AreaName, "rejected")));
            });
            Test("Finished updates leave no temporary files", () => Check(Directory.GetDirectories(Path.Combine(game, FileTransaction.AreaName), "client-*").Length == 0));
            Test("A file dropped from the source is moved to the backups", () =>
            {
                File.Delete(Path.Combine(source, @"new-folder\sub\sample.dat"));
                Run();
                Check(!Exists(@"new-folder\sub\sample.dat") && Directory.GetFiles(Path.Combine(game, FileTransaction.BackupsPath), "sample.dat", SearchOption.AllDirectories).Length == 1);
            });
            Test("A damaged archive is repaired without a new version", () =>
            {
                string expected = Hash(Archive);
                File.WriteAllText(Archive, "damaged");
                Check(Run().Changed && Hash(Archive) == expected);
            });
            Test("The player's own files are never touched", () => Check(Get("personal.txt") == "keep"));
            Test("Two installations get the same archive and version", () =>
            {
                string first = Archive, build = Run().BuildId;
                game = Path.Combine(root, @"updating\second");
                Directory.CreateDirectory(game);
                Check(Run().BuildId == build && Hash(first) == Hash(Archive));
            });
            Test("A file the player changed stays when Dev drops it, and stops no update", () =>
            {
                Start("dropped");
                Run();
                Put(game, "Changelog.txt", "my notes");
                Put(game, "generalszh.exe", "my engine");
                File.Delete(Path.Combine(source, "Changelog.txt"));
                File.Delete(Path.Combine(source, "generalszh.exe"));
                Check(Run().Changed && Get("Changelog.txt") == "my notes" && Get("generalszh.exe") == "my engine" && !Run().Changed);
                Check(Get(FileTransaction.AreaName + @"\update.log").Contains("so it was kept: Changelog.txt"));
            });
            Test("Read-only game files are updated and put back like any other", () =>
            {
                Start("read-only");
                string engine = Put(game, "generalszh.exe", "player's engine");
                File.SetAttributes(engine, FileAttributes.ReadOnly);
                Run();
                Check(Get("generalszh.exe") == "engine-v1");
                foreach (string name in new[] { "generalszh.exe", "Changelog.txt", Path.GetFileName(Archive) }) File.SetAttributes(Path.Combine(game, name), FileAttributes.ReadOnly);
                File.Delete(Path.Combine(source, "Changelog.txt"));
                Put(source, "generalszh.exe", "engine-v2");
                Put(source, @"Data\test.dat", "Data-v2");
                Run();
                Check(Get("generalszh.exe") == "engine-v2" && !Exists("Changelog.txt") && Restore().Count == 0 && Get("generalszh.exe") == "player's engine");
            });
            Test("A game folder behind a link is refused with the reason", () =>
            {
                string real = game, link = real + "-link";
                using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + real + "\"") { UseShellExecute = false, CreateNoWindow = true })) mklink.WaitForExit();
                game = link;
                try { Check(Throws<UpdateException>(() => Run()).Message.Contains(link)); }
                finally { Directory.Delete(link); }
                game = real;
                Check(Run().Changed);
            });
            Test("Unsuitable sources are refused", () =>
            {
                Throws<UpdateException>(() => FolderSync.ValidateSource(source, source));
                Throws<UpdateException>(() => FolderSync.ValidateSource(Path.Combine(source, "game"), source));
                Throws<UpdateException>(() => FolderSync.ValidateSource(game, Path.Combine(root, "missing")));
                Throws<UpdateException>(() => FolderSync.ValidateSource(game, game + @"\..\.."));
                string conflict = Put(source, @"Data\test (Someone's conflicted copy).dat", "x");
                Throws<UpdateException>(() => Run());
                File.Delete(conflict);
                string settings = Put(source, DevSettings.FileName, "{}");
                Throws<UpdateException>(() => Run());
                File.Delete(settings);
                string reserved = Put(source, FileTransaction.StatePath, "{}");
                Throws<UpdateException>(() => Run());
                Directory.Delete(Path.GetDirectoryName(reserved), true);
                string merser = Put(source, @"__ContraUpdater\merser-release.json", "{}");
                Throws<UpdateException>(() => Run());
                File.Delete(merser);
                var small = Settings();
                small.MaximumSourceBytes = 1;
                Throws<UpdateException>(() => Run(small));
                Check(!Run().Changed);
            });
        }

        /// <summary>Runs an update and notes how many bytes the stages that read the source went through.</summary>
        private static UpdateOutcome Watch(out long read, out long copied, bool fresh = false)
        {
            var bytes = new Dictionary<string, long> { { "Checking local update", 0 }, { "Preparing update", 0 } };
            var outcome = FolderSync.Run(game, Settings(), p => { if (bytes.ContainsKey(p.Stage)) bytes[p.Stage] = p.Completed; }, None, fresh: fresh);
            read = bytes["Checking local update"];
            copied = bytes["Preparing update"];
            return outcome;
        }

        private static string Packed(string name)
        {
            var entry = BigArchive.Read(Archive).SingleOrDefault(e => e.Name == name);
            return entry == null ? null : Encoding.ASCII.GetString(File.ReadAllBytes(Archive), (int)entry.Offset, (int)entry.Size);
        }

        private static void Comparing()
        {
            long read, copied;
            Start("comparing");
            Put(source, @"Data\second.dat", "second-v1");
            Run();
            Test("Only a changed file is read and copied, the rest stays in the archive", () =>
            {
                Put(source, @"Data\test.dat", "Data, now longer");
                var outcome = Watch(out read, out copied);
                Check(read == 16 && copied == 16 && outcome.Updated.Count == 1 && outcome.Removed.Count == 0);
                Check(Packed(@"Data\test.dat") == "Data, now longer" && Packed(@"Data\second.dat") == "second-v1" && Packed(@"Art\test.dat") == "Art-v1");
            });
            Test("Files dropped from the source leave the archive and the game folder", () =>
            {
                File.Delete(Path.Combine(source, @"Data\second.dat"));
                File.Delete(Path.Combine(source, "Changelog.txt"));
                var outcome = Watch(out read, out copied);
                Check(read == 0 && copied == 0 && outcome.Updated.Count == 0 && outcome.Removed.Count == 2);
                Check(Packed(@"Data\second.dat") == null && Packed(@"Data\test.dat") == "Data, now longer" && !Exists("Changelog.txt"));
            });
            Test("A change beside the archive leaves the archive alone", () =>
            {
                DateTime time = File.GetLastWriteTimeUtc(Archive);
                Put(source, "generalszh.exe", "engine-v2");
                var outcome = Watch(out read, out copied);
                Check(copied == 9 && outcome.Updated.Count == 1 && Get("generalszh.exe") == "engine-v2" && File.GetLastWriteTimeUtc(Archive) == time && !Run().Changed);
            });
            Test("Updating step by step gives the same archive as installing at once", () =>
            {
                string first = game, build = Run().BuildId;
                game = first + "-second";
                Directory.CreateDirectory(game);
                Check(Run().BuildId == build && Hash(Path.Combine(first, Path.GetFileName(Archive))) == Hash(Archive));
                game = first;
            });
            Test("Of a damaged archive only the damaged file is replaced", () =>
            {
                string expected = Hash(Archive);
                uint offset = BigArchive.Read(Archive)[0].Offset;
                using (var file = new FileStream(Archive, FileMode.Open)) { file.Position = offset; file.WriteByte(0); }
                Check(Watch(out read, out copied).Updated.Count == 1 && read == 0 && copied == 6 && Hash(Archive) == expected);
            });
            Test("An archive of a kind the game does not open is built again", () =>
            {
                string expected = Hash(Archive);
                using (var file = new FileStream(Archive, FileMode.Open)) { file.Position = 3; file.WriteByte((byte)'4'); }
                Check(Run().Changed && Hash(Archive) == expected);
            });
            Test("An archive larger than the game can read is refused", () =>
                Throws<UpdateException>(() => BigArchive.Build(new[] { new AssetFile { Name = "large", Size = int.MaxValue } }, Path.Combine(root, "large.big"), progress => { }, None)));
            Test("Fresh reads and copies everything, also what looks unchanged", () =>
            {
                long all = Directory.GetFiles(source, "*", SearchOption.AllDirectories).Where(f => !f.Contains("__ContraUpdater") && !f.EndsWith("desktop.ini")).Sum(f => new FileInfo(f).Length);
                string art = Path.Combine(source, @"Art\test.dat");
                DateTime time = File.GetLastWriteTimeUtc(art);
                File.WriteAllText(art, "Art-v9");
                File.SetLastWriteTimeUtc(art, time);
                Check(!Run().Changed && Packed(@"Art\test.dat") == "Art-v1");
                Check(Watch(out read, out copied, true).Changed && read == all && copied == all && Packed(@"Art\test.dat") == "Art-v9" && !Run().Changed);
            });
            Test("Without the list of known files they are all read again", () =>
            {
                File.WriteAllText(Path.Combine(game, FileTransaction.AreaName, "source-files.json"), "[{");
                Check(!Watch(out read, out copied).Changed && read > 0 && !Watch(out read, out copied).Changed && read == 0);
            });
            Test("A list that cannot be saved does not stop the update", () =>
            {
                Put(source, @"Data\test.dat", "Data while locked");
                using (new FileStream(Path.Combine(game, FileTransaction.AreaName, "source-files.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                    Check(Run().Updated.Count == 1 && Packed(@"Data\test.dat") == "Data while locked");
                Check(!Run().Changed);
            });
            Test("A file that differs from the list is read again", () =>
            {
                string art = Path.Combine(source, @"Art\test.dat");
                DateTime time = File.GetLastWriteTimeUtc(art);
                File.WriteAllText(art, "Art-vX");
                File.SetLastWriteTimeUtc(art, time);
                File.WriteAllText(Archive, "damaged");
                Check(Run().Changed && Packed(@"Art\test.dat") == "Art-vX");
            });
        }

        private static void Programs(Func<List<string>> others)
        {
            Test("A running game, WorldBuilder or second launcher stops the update", () =>
            {
                foreach (string name in new[] { "generals", "generalszh", "game.dat", "GeneralsZH_SmartAttack", "WorldBuilderZH_Qt_D3D9", "contra_launcher" })
                {
                    GameProcesses.Others = () => new List<string> { "explorer", name };
                    Throws<UpdateException>(() => Run());
                }
                GameProcesses.Others = () => new List<string> { "explorer" };
                Run();
            });
            Test("This process itself does not count", () =>
            {
                string own = Process.GetCurrentProcess().ProcessName;
                Check(others().Count(name => name == own) == Process.GetProcessesByName(own).Length - 1);
            });
        }

        private static void Launchers()
        {
            Start("launchers");
            string own = typeof(LauncherSwap).Assembly.Location;
            Put(game, LauncherSwap.ExeName, "installed launcher");
            Test("A launcher without the updater in the source is never installed", () =>
            {
                Put(source, LauncherSwap.ExeName, "old stock launcher");
                var outcome = Run();
                Check(outcome.Changed && outcome.Updated.Count == 8 && outcome.PendingPlan == null && Get(LauncherSwap.ExeName) == "installed launcher" && !Run().Changed);
            });
            Test("Neither is one the older add-on patched", () =>
            {
                File.WriteAllBytes(Path.Combine(source, LauncherSwap.ExeName), File.ReadAllBytes(own).Concat(Encoding.ASCII.GetBytes("ContraDevSync.Patched.v1")).ToArray());
                Check(Run().PendingPlan == null && Get(LauncherSwap.ExeName) == "installed launcher");
            });
            Test("A launcher with the updater waits for a restart, along with everything else", () =>
            {
                File.Copy(own, Path.Combine(source, LauncherSwap.ExeName), true);
                Put(source, "Changelog.txt", "log-v2");
                var outcome = Run();
                Check(outcome.PendingPlan != null && Get(LauncherSwap.ExeName) == "installed launcher" && Get("Changelog.txt") == "log-v1");
                FileTransaction.Commit(Json.Read<FullPlan>(outcome.PendingPlan), None);
                Check(Hash(Path.Combine(game, LauncherSwap.ExeName)) == Hash(own) && Get("Changelog.txt") == "log-v2");
                outcome = Run();
                Check(!outcome.Changed && outcome.PendingPlan == null);
            });
            Test("It stays when Dev is turned off or drops it", () =>
            {
                File.Delete(Path.Combine(source, LauncherSwap.ExeName));
                Run();
                Check(Hash(Path.Combine(game, LauncherSwap.ExeName)) == Hash(own));
                Restore();
                Check(Hash(Path.Combine(game, LauncherSwap.ExeName)) == Hash(own));
            });
        }

        private static Form Window()
        {
            var form = new Form { Name = "MainForm", FormBorderStyle = FormBorderStyle.None, ClientSize = new Size(800, 600), MinimumSize = new Size(800, 600), MaximumSize = new Size(800, 600), BackgroundImageLayout = ImageLayout.Center, ShowInTaskbar = false, Opacity = 0 };
            form.Controls.Add(new Button { Name = "LaunchBtn" });
            form.Controls.Add(new Button { Name = "DonateBtn", Enabled = false });
            form.Controls.Add(new Button { Name = "ExitBtn" });
            form.Controls.Add(new Label { Name = "versionLabel", Top = 555 });
            form.Controls.Add(new Label { Name = "MOTD", Top = 578 });
            form.Controls.Add(new CheckBox { Name = "DevCheckBox" });
            return form;
        }

        private static Control Find(Form form, string name) { return form.Controls.Find(name, true).FirstOrDefault(); }

        /// <summary>A copy of this program named Contra_Launcher.exe: what the real one does, as far as the updater goes.</summary>
        private static int ActAsLauncher()
        {
            string folder = LauncherSwap.GameFolder;
            string logFile = Path.Combine(folder, "launcher.log");
            bool restarted = File.Exists(logFile);
            Action<string> log = text => File.AppendAllText(logFile, text + "\n");
            using (new System.Threading.Timer(state => { log("timeout"); Environment.Exit(9); }, null, 40000, Timeout.Infinite))
            using (var form = Window())
            {
                var updater = new DevUpdater(form, (CheckBox)Find(form, "DevCheckBox"), folder);
                form.Shown += async (s, e) =>
                {
                    await updater.StartAsync();
                    log((restarted ? "restarted" : "started") + " ready");
                    form.Close();
                };
                Application.Run(form);
                if (updater.RestartPending) log("replacing");
            }
            return 0;
        }

        private static void Replacing()
        {
            Start("replacing");
            string own = Process.GetCurrentProcess().MainModule.FileName, installed = Path.Combine(game, LauncherSwap.ExeName), update = Path.Combine(source, LauncherSwap.ExeName), log = Path.Combine(game, "launcher.log");
            Test("A running launcher is replaced and restarted, ready to play", () =>
            {
                File.Copy(own, installed);
                File.WriteAllBytes(update, File.ReadAllBytes(own).Concat(Encoding.ASCII.GetBytes("a newer launcher")).ToArray());
                string newer = Hash(update);
                Settings().Save(game);
                using (var launcher = Process.Start(new ProcessStartInfo(installed) { UseShellExecute = false, WorkingDirectory = game })) Check(launcher.WaitForExit(40000));
                Pump(() => File.Exists(log) && File.ReadAllText(log).Contains("ready"));
                Check(File.ReadAllText(log) == "replacing\nrestarted ready\n" && Hash(installed) == newer && Get("Changelog.txt") == "log-v1");
                // The folder can only be deleted once the helper and the new launcher are gone.
                Pump(() => { try { Directory.Delete(game, true); return true; } catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; } });
            });
        }

        private static void OnlinePackages()
        {
            Start("online");
            Action<string, string> package = (folder, version) =>
            {
                string data = Put(root, "package.dat", version);
                var file = new AssetFile { Name = @"Data\test.dat", FullPath = data, Size = new FileInfo(data).Length, Hash = Hash(data) };
                string path = Path.Combine(folder, "genonline_zerohour@" + version + ".gpk");
                File.Delete(path);
                BigArchive.Build(new[] { file }, path, progress => { }, None);
            };
            Func<string> installed = () => string.Join(",", Directory.GetFiles(game, "*.gpk").Select(p => Path.GetFileNameWithoutExtension(p).Split('@')[1]).OrderBy(v => v));
            Test("Only the newest online package is installed, replacing older ones", () =>
            {
                package(game, "2026.9.1");
                package(source, "2026.10.2");
                package(source, "2026.9.30");
                Run();
                Check(installed() == "2026.10.2" && !Run().Changed);
                package(source, "2026.11.1");
                Run();
                Check(installed() == "2026.11.1");
            });
            Test("An older package that comes back is removed again", () =>
            {
                package(game, "2026.10.2");
                Check(Run().Changed && installed() == "2026.11.1");
            });
            Test("A package that is still empty stops the update", () =>
            {
                BigArchive.Build(new AssetFile[0], Path.Combine(source, "genonline_zerohour@2026.12.1.gpk"), progress => { }, None);
                Throws<UpdateException>(() => Run());
                Check(installed() == "2026.11.1");
                File.Delete(Path.Combine(source, "genonline_zerohour@2026.12.1.gpk"));
            });
            Test("The newest package stays when Dev is turned off", () =>
            {
                Restore();
                Check(installed() == "2026.11.1");
            });
        }

        private static void TurningOff()
        {
            Start("turning-off");
            Put(game, "generalszh.exe", "player's engine");
            Put(game, "extra.ctr", "player's addon");
            Test("Turning Dev off brings back the previous files, also after several updates", () =>
            {
                Run();
                Put(source, "generalszh.exe", "engine-v2");
                Put(source, "extra.big", "addon-v2");
                Run();
                Check(Get("generalszh.exe") == "engine-v2" && Get("extra.ctr") == "addon-v2");
                Check(Restore().Count == 0);
                Check(Get("generalszh.exe") == "player's engine" && Get("extra.ctr") == "player's addon");
                Check(!File.Exists(Archive) && !Exists("Changelog.txt") && !Exists("extra.big"));
                Check(FullState.Load(game).Items.Count == 0);
            });
            Test("Turning it on again installs everything again", () => Check(Run().Changed && Get("generalszh.exe") == "engine-v2" && !Run().Changed));
            Test("A file changed since is kept and reported", () =>
            {
                Put(game, "Changelog.txt", "my notes");
                Check(Restore().SequenceEqual(new[] { "Changelog.txt" }) && Get("Changelog.txt") == "my notes" && Get("generalszh.exe") == "player's engine");
            });
            Test("A program that Dev added is removed too", () =>
            {
                Start("turning-off-program");
                Run();
                Check(Restore().Count == 0 && !Exists("generalszh.exe"));
            });
            Test("Replaced Dev files are deleted, the player's own are kept for as long as they are needed", () =>
            {
                Start("backups");
                Put(game, "generalszh.exe", "player's engine");
                Put(game, "extra.big", "addon-v1"); // The same as in Dev, so it is first replaced by the second version.
                Run();
                foreach (string version in new[] { "v2", "v3", "v4" })
                {
                    Put(source, "generalszh.exe", "engine-" + version);
                    Put(source, "extra.big", "addon-" + version);
                    Put(source, @"Data\test.dat", "Data-" + version);
                    if (version == "v3") Put(game, "Changelog.txt", "my notes");
                    Check(Run().Changed);
                }
                Check(Backups() == "addon-v1,addon-v3,archive,engine-v3,my notes,player's engine");
                Check(!Run().Changed && Backups() == "addon-v1,my notes,player's engine");
                Check(Restore().Count == 0 && Get("generalszh.exe") == "player's engine" && Get("extra.big") == "addon-v1" && Get("Changelog.txt") == "my notes" && !File.Exists(Archive));
                Check(Backups() == "my notes,player's engine");
            });
            Test("A file the player puts there while Dev is on is reported, kept once and brought back", () =>
            {
                Start("own-files");
                Put(game, "generalszh.exe", "player's engine");
                Check(Run().Replaced.Count == 0);
                foreach (string build in new[] { "my build", "my build", "my build", "my second build" })
                {
                    Put(game, "generalszh.exe", build);
                    Check(Run().Replaced.SequenceEqual(new[] { "generalszh.exe" }) && Get("generalszh.exe") == "engine-v1");
                }
                File.WriteAllText(Archive, "edited by hand");
                Check(Run().Replaced.SequenceEqual(new[] { Path.GetFileName(Archive) }));
                Check(!Run().Changed && Backups() == "archive,my build,my second build,player's engine");
                foreach (string set in Directory.GetDirectories(Path.Combine(game, FileTransaction.BackupsPath))) Directory.SetCreationTimeUtc(set, DateTime.UtcNow.AddDays(-8));
                Check(!Run().Changed && Backups() == "my build,my second build,player's engine");
                Check(Restore().Count == 0 && Get("generalszh.exe") == "my second build" && !File.Exists(Archive));
            });
            Test("Backups stay when it is not known what is installed", () =>
            {
                Start("backups-unknown");
                Put(game, "generalszh.exe", "player's engine");
                Run();
                File.Delete(Path.Combine(game, FileTransaction.StatePath));
                FolderSync.CleanUp(game);
                Check(Backups() == "player's engine");
            });
            Test("An update may not remove a program the game needs", () =>
            {
                Start("needed-program");
                Run();
                File.Delete(Path.Combine(source, "generalszh.exe"));
                Throws<UpdateException>(() => Run());
                Check(Get("generalszh.exe") == "engine-v1");
            });
        }

        private static FullPlan SmallPlan(string name)
        {
            string folder = Path.Combine(root, name), id = Guid.NewGuid().ToString("N"), stage = Path.Combine(folder, FileTransaction.AreaName, "client-" + id);
            var plan = new FullPlan { Game = folder, Stage = stage, Id = id, BuildId = "TEST", Fingerprint = "fixture" };
            foreach (string file in new[] { "a.txt", "b.txt" })
                plan.Files.Add(new PlannedFile { Target = file, Staged = file, PreviousHash = Hash(Put(folder, file, "old-" + file)), Hash = Hash(Put(stage, file, "new-" + file)) });
            game = folder;
            return plan;
        }

        private static bool Untouched() { return Get("a.txt") == "old-a.txt" && Get("b.txt") == "old-b.txt"; }

        private static void Crash(FullPlan plan)
        {
            string path = Path.Combine(plan.Stage, "plan.json"), exe = Process.GetCurrentProcess().MainModule.FileName;
            Json.Write(path, plan);
            using (var child = Process.Start(new ProcessStartInfo(exe, "--crash \"" + path + "\"") { UseShellExecute = false, CreateNoWindow = true }))
                Check(child.WaitForExit(20000) && child.ExitCode == 71);
        }

        private static void Transactions()
        {
            Test("A process killed halfway is undone on the next start", () =>
            {
                Crash(SmallPlan("crash"));
                Check(Get("a.txt") == "new-a.txt" && Get("b.txt") == "old-b.txt");
                Check(FileTransaction.Recover(game) && Untouched() && !FileTransaction.Recover(game));
            });
            Test("So is one killed after removing a file", () =>
            {
                var plan = SmallPlan("crash-removal");
                plan.Files[0] = new PlannedFile { Target = "a.txt", PreviousHash = plan.Files[0].PreviousHash, Remove = true };
                Crash(plan);
                Check(!Exists("a.txt") && FileTransaction.Recover(game) && Untouched());
            });
            Test("A prepared file that was tampered with is not installed", () =>
            {
                var plan = SmallPlan("tampered");
                File.AppendAllText(Path.Combine(plan.Stage, "a.txt"), "x");
                Throws<IOException>(() => FileTransaction.Commit(plan, None));
                Check(Untouched());
            });
            Test("A game file changed meanwhile is not overwritten", () =>
            {
                var plan = SmallPlan("external");
                Put(game, "b.txt", "external");
                Throws<IOException>(() => FileTransaction.Commit(plan, None));
                Check(Get("a.txt") == "old-a.txt" && Get("b.txt") == "external");
            });
            Test("A plan cannot reach outside the game or into the updater's own files", () =>
            {
                var plan = SmallPlan("paths");
                foreach (string target in new[] { @"..\escape", @"C:\escape", FileTransaction.AreaName + @"\active-full-update.json" })
                {
                    plan.Files[0].Target = target;
                    Throws<IOException>(() => FileTransaction.Validate(plan));
                }
            });
        }

        private static void SettingsAndState()
        {
            string folder = Path.Combine(root, "settings");
            Directory.CreateDirectory(folder);
            Test("Dev is off for a player without settings", () => Check(!DevSettings.Load(folder).IsOn()));
            Test("An installation of the older add-on stays on, with its folder", () =>
            {
                File.WriteAllText(Path.Combine(folder, DevSettings.FileName), "{\"Enabled\":true,\"UpdateMode\":\"LocalFolder\",\"FolderUrl\":\"\",\"SourcePath\":\"C:\\\\Dropbox\\\\!010\",\"Channel\":\"Dev\",\"MerserSourcePath\":\"\"}", new UTF8Encoding(true));
                var settings = DevSettings.Load(folder);
                Check(settings.IsOn() && settings.SourcePath == @"C:\Dropbox\!010");
                Check(settings.TargetArchive == "!!!ContraX_Dev.big" && settings.QuietMilliseconds == 2000 && settings.RequireDropboxRunning);
            });
            Test("One that is set to Merser is left alone", () =>
            {
                File.WriteAllText(Path.Combine(folder, DevSettings.FileName), "{\"Enabled\":true,\"Channel\":\"Merser\"}");
                Check(!DevSettings.Load(folder).IsOn());
            });
            Test("Saved settings are read back", () =>
            {
                var settings = DevSettings.Load(folder);
                settings.TurnOn(@"D:\Some Folder");
                settings.Save(folder);
                settings = DevSettings.Load(folder);
                Check(settings.IsOn() && settings.SourcePath == @"D:\Some Folder" && !settings.RequireDropboxRunning);
            });
            Test("Damaged or unsafe settings are refused", () =>
            {
                foreach (string text in new[] { "{", "", "{\"TargetArchive\":\"INIZH.big\"}", "{\"TargetArchive\":\"..\\\\!!!ContraX_Dev.big\"}", "{\"QuietMilliseconds\":-1}" })
                {
                    File.WriteAllText(Path.Combine(folder, DevSettings.FileName), text);
                    Throws<IOException>(() => DevSettings.Load(folder));
                }
            });
            Test("The state written by the older add-on is understood", () =>
            {
                Start("older-state");
                string build = Run().BuildId;
                var items = FullState.Load(game).Items;
                // What JavaScriptSerializer writes, including the fields that are gone and the launcher it patched.
                Func<string, string> text = value => value == null ? "null" : "\"" + value.Replace("\\", "\\\\") + "\"";
                string json = "{\"Fingerprint\":" + text(FullState.Load(game).Fingerprint) + ",\"BuildId\":" + text(build) + ",\"UpdatedUtc\":\"2026-11-08T10:00:00.0000000Z\",\"Channel\":\"Dev\",\"DeltaVersion\":null,\"DeltaEndpoint\":\"\",\"SourceCount\":8,\"SourceBytes\":100,\"Items\":[" +
                    string.Join(",", items.Select(i => "{\"Path\":" + text(i.Path) + ",\"Hash\":" + text(i.Hash) + ",\"OriginKnown\":true,\"OriginalHash\":null,\"OriginalBackup\":null}")) +
                    ",{\"Path\":\"Contra_Launcher.exe\",\"Hash\":\"" + new string('a', 64) + "\",\"OriginKnown\":false,\"OriginalHash\":null,\"OriginalBackup\":null}]}";
                File.WriteAllText(Path.Combine(game, FileTransaction.StatePath), json);
                Put(game, LauncherSwap.ExeName, "this launcher");
                string archive = Hash(Archive);
                Check(Run().BuildId == build && Hash(Archive) == archive && Get(LauncherSwap.ExeName) == "this launcher" && !Run().Changed);
                Check(FullState.Load(game).Items.Count == items.Count);
            });
        }

        private static void GameOptions()
        {
            Test("Changing game options leaves the rest of Options.ini as it was", () =>
            {
                foreach (string end in new[] { "\r\n", "\n" })
                {
                    // Keys inside other keys, a key that is there twice, other spacing and no line break at the end.
                    string before = string.Join(end, "Bloom = yes", "BloomStrength = 0.50", "  VSync=yes", "Windowed = no", "VSync = no", "bloom = no", "", "Resolution = 1920 1080");
                    string after = GameOptionsIni.SetBool(before, "Bloom", false);
                    after = GameOptionsIni.SetBool(after, "VSync", true);
                    after = GameOptionsIni.SetValue(after, "GridHotkeyLayout", "$0$1");
                    after = GameOptionsIni.SetInt(after, "VoiceChatVolume", 80);
                    Check(after == string.Join(end, "Bloom = no", "BloomStrength = 0.50", "VSync = yes", "Windowed = no", "VSync = yes", "bloom = no", "", "Resolution = 1920 1080", "GridHotkeyLayout = $0$1", "VoiceChatVolume = 80", ""));
                    Check(GameOptionsIni.SetBool(after, "Bloom", false) == after);
                    Check(GameOptionsIni.GetValue(before, "VSync", null) == "no" && !GameOptionsIni.GetFlag(after, "Bloom", true) && GameOptionsIni.GetInt(after, "VoiceChatVolume", 100) == 80 && GameOptionsIni.GetValue(after, "Strength", "none") == "none");
                }
            });
        }

        private static void Pump(Func<bool> until)
        {
            var clock = Stopwatch.StartNew();
            while (!until())
            {
                Check(clock.Elapsed < TimeSpan.FromSeconds(20));
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }

        private static void Interface()
        {
            // As in the launcher, whose message loop always runs. DoEvents would drop the context each time, and
            // a click after that would go on in another thread.
            WindowsFormsSynchronizationContext.AutoInstall = false;
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            Start("interface");
            Func<Form, bool> plain = form => form.ClientSize == new Size(800, 600) && form.MaximumSize == new Size(800, 600) && Find(form, "ContraUpdatePanel") == null && Find(form, "versionLabel").Top == 555 && Find(form, "MOTD").Top == 578 && form.BackgroundImageLayout == ImageLayout.Center;

            Test("Without Dev the launcher looks and works as always", () =>
            {
                using (var form = Window())
                {
                    var toggle = (CheckBox)Find(form, "DevCheckBox");
                    var updater = new DevUpdater(form, toggle, game);
                    form.Show();
                    Check(!updater.Enabled && updater.CanLaunch && !toggle.Checked && toggle.Visible && plain(form) && Find(form, "LaunchBtn").Enabled);
                }
            });
            Test("With Dev the game can be launched once the update is through", () =>
            {
                Settings().Save(game);
                using (var form = Window())
                {
                    var toggle = (CheckBox)Find(form, "DevCheckBox");
                    var updater = new DevUpdater(form, toggle, game);
                    form.Show();
                    Check(updater.Enabled && toggle.Checked && !updater.CanLaunch && !Find(form, "LaunchBtn").Enabled && Find(form, "ExitBtn").Enabled);
                    Check(form.ClientSize.Height == 716 && Find(form, "ContraUpdatePanel").Bottom < Find(form, "versionLabel").Top);
                    var started = updater.StartAsync();
                    Check(!updater.CanLaunch && !toggle.Enabled);
                    Pump(() => started.IsCompleted);
                    Check(updater.CanLaunch && Find(form, "LaunchBtn").Enabled && !Find(form, "DonateBtn").Enabled && toggle.Enabled && File.Exists(Archive));
                }
            });
            Test("The Fresh button installs everything again", () =>
            {
                using (var form = Window())
                {
                    var updater = new DevUpdater(form, (CheckBox)Find(form, "DevCheckBox"), game);
                    form.Show();
                    var fresh = Find(form, "ContraUpdatePanel").Controls.OfType<Button>().Single(b => b.Text == "Fresh");
                    var started = updater.StartAsync();
                    Check(!fresh.Enabled);
                    Pump(() => started.IsCompleted);
                    fresh.PerformClick();
                    Check(!updater.CanLaunch && !fresh.Enabled && !Find(form, "LaunchBtn").Enabled);
                    Pump(() => updater.CanLaunch);
                    Check(fresh.Enabled && Find(form, "LaunchBtn").Enabled && Get(FileTransaction.AreaName + @"\update.log").Contains("changed=True; fresh=True; updated=8; removed=0" + Environment.NewLine + "    updated: "));
                }
            });
            Test("Something new in the source is installed before the game is launched", () =>
            {
                using (var form = Window())
                {
                    var updater = new DevUpdater(form, (CheckBox)Find(form, "DevCheckBox"), game);
                    form.Show();
                    Check(!updater.ReadyToLaunch());
                    var started = updater.StartAsync();
                    Pump(() => started.IsCompleted);
                    Check(updater.ReadyToLaunch());
                    Put(source, @"Data\test.dat", "Data, just arrived");
                    Check(!updater.ReadyToLaunch() && !updater.CanLaunch);
                    Pump(() => updater.CanLaunch);
                    Check(Packed(@"Data\test.dat") == "Data, just arrived" && updater.ReadyToLaunch());
                    Directory.Move(source, source + "-gone");
                    Check(updater.ReadyToLaunch());
                    Directory.Move(source + "-gone", source);
                }
            });
            Test("The panel keeps its place when the language is switched", () =>
            {
                using (var form = Window())
                {
                    var updater = new DevUpdater(form, (CheckBox)Find(form, "DevCheckBox"), game);
                    form.Show();
                    // The order in which the form's resources are applied, see applyResources in MainForm.
                    form.BackgroundImageLayout = ImageLayout.Center;
                    form.ClientSize = new Size(800, 600);
                    form.MaximumSize = new Size(800, 600);
                    form.MinimumSize = new Size(800, 600);
                    Find(form, "versionLabel").Top = 555;
                    Find(form, "MOTD").Top = 578;
                    Application.DoEvents();
                    Check(form.ClientSize.Height == 716 && form.BackgroundImageLayout == ImageLayout.None && Find(form, "versionLabel").Top == 670 && Find(form, "MOTD").Top == 692);
                }
            });
            Test("A failed update keeps the game locked but can be retried", () =>
            {
                string conflict = Put(source, @"Data\test (conflicted copy).dat", "x");
                using (var form = Window())
                {
                    var toggle = (CheckBox)Find(form, "DevCheckBox");
                    var updater = new DevUpdater(form, toggle, game);
                    form.Show();
                    var started = updater.StartAsync();
                    Pump(() => toggle.Enabled);
                    Check(!started.IsCompleted && !updater.CanLaunch && !Find(form, "LaunchBtn").Enabled);
                    File.Delete(conflict);
                    Find(form, "ContraUpdatePanel").Controls.OfType<Button>().Single(b => b.Text == "Retry update").PerformClick();
                    Pump(() => started.IsCompleted);
                    Check(updater.CanLaunch);
                }
            });
            Test("Closing the window during an update cancels it first", () =>
            {
                var slow = Settings();
                slow.QuietMilliseconds = 10000;
                slow.Save(game);
                using (var form = Window())
                {
                    bool closed = false;
                    form.FormClosed += (s, e) => closed = true;
                    var updater = new DevUpdater(form, (CheckBox)Find(form, "DevCheckBox"), game);
                    form.Show();
                    updater.StartAsync();
                    form.Close();
                    Check(!closed);
                    var clock = Stopwatch.StartNew();
                    Pump(() => closed);
                    Check(clock.Elapsed < TimeSpan.FromSeconds(5) && !updater.CanLaunch);
                }
            });
            Test("Unticking Dev after a failed first update lets the launcher carry on as always", () =>
            {
                Start("unticking");
                Put(source, @"Data\test (conflicted copy).dat", "x");
                Settings().Save(game);
                using (var form = Window())
                {
                    var toggle = (CheckBox)Find(form, "DevCheckBox");
                    var updater = new DevUpdater(form, toggle, game);
                    form.Show();
                    var started = updater.StartAsync();
                    Pump(() => toggle.Enabled);
                    typeof(CheckBox).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(toggle, new object[] { EventArgs.Empty });
                    Pump(() => started.IsCompleted);
                    Application.DoEvents();
                    Check(!updater.Enabled && !toggle.Checked && updater.CanLaunch && plain(form) && Find(form, "LaunchBtn").Enabled && !DevSettings.Load(game).IsOn());
                }
            });
            Test("Damaged settings turn Dev off instead of blocking the player", () =>
            {
                File.WriteAllText(Path.Combine(game, DevSettings.FileName), "{");
                using (var form = Window())
                {
                    var updater = new DevUpdater(form, (CheckBox)Find(form, "DevCheckBox"), game);
                    Check(!updater.Enabled && updater.CanLaunch && plain(form));
                }
            });
        }
    }
}
