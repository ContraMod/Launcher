using Contra.DevSync;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyMetadata(LauncherSwap.Marker, "1")]

namespace Contra.DevSync
{
    /// <summary>
    /// Installs an update that includes a new launcher. The running exe cannot be replaced, so a copy
    /// of it waits for this one to close, installs the files and starts the launcher again.
    /// </summary>
    public static class LauncherSwap
    {
        public const string ExeName = "Contra_Launcher.exe";
        public const string ApplyArgument = "--contra-apply", ResumeArgument = "--contra-resume";

        /// <summary>Carried by every launcher with this updater, see <see cref="HasUpdater"/>. Must not change.</summary>
        public const string Marker = "ContraLauncher.DevUpdater";

        private static string RunningExe { get { using (var process = Process.GetCurrentProcess()) return process.MainModule.FileName; } }

        /// <summary>The folder of the launcher; unlike the assembly's location, also right for the single-file build.</summary>
        public static string GameFolder { get { return Path.GetDirectoryName(RunningExe); } }

        /// <summary>
        /// Whether a launcher can keep updating itself this way. Launchers that the older add-on
        /// patched cannot: they need its ContraDevSync.dll, which is not part of the update.
        /// </summary>
        public static bool HasUpdater(string exe)
        {
            byte[] bytes = File.ReadAllBytes(exe);
            return Contains(bytes, Marker) && !Contains(bytes, "ContraDevSync.Patched");
        }

        private static bool Contains(byte[] bytes, string text)
        {
            byte[] wanted = Encoding.ASCII.GetBytes(text);
            for (int i = Array.IndexOf(bytes, wanted[0]); i >= 0 && i <= bytes.Length - wanted.Length; i = Array.IndexOf(bytes, wanted[0], i + 1))
            {
                int matched = 1;
                while (matched < wanted.Length && bytes[i + matched] == wanted[matched]) matched++;
                if (matched == wanted.Length) return true;
            }
            return false;
        }

        /// <summary>Starts the copy that will install the plan. The launcher has to close right after.</summary>
        public static void Handoff(string game, string planPath)
        {
            var plan = Json.Read<FullPlan>(planPath);
            FileTransaction.Validate(plan);
            string helper = Path.Combine(plan.Stage, "apply-helper.exe");
            File.Copy(RunningExe, helper);
            using (var launcher = Process.GetCurrentProcess())
            {
                string arguments = ApplyArgument + " \"" + Path.GetFullPath(planPath) + "\" " + launcher.Id + " " + launcher.StartTime.ToUniversalTime().Ticks;
                Process.Start(new ProcessStartInfo(helper, arguments) { WorkingDirectory = game, UseShellExecute = false }).Dispose();
            }
        }

        /// <summary>Runs in the copy. Returns the exit code.</summary>
        /// <param name="args">The exe, <see cref="ApplyArgument"/>, the plan, and the launcher's process id and start time.</param>
        public static int Apply(string[] args)
        {
            string game = null;
            try
            {
                if (args.Length != 5) throw new IOException("This can only be started by the launcher.");
                var plan = Json.Read<FullPlan>(args[2]);
                FileTransaction.Validate(plan);
                game = plan.Game;
                WaitForExit(int.Parse(args[3]), long.Parse(args[4]));

                string ticket = Guid.NewGuid().ToString("N");
                using (FolderSync.Lock(game))
                {
                    FileTransaction.Recover(game);
                    FileTransaction.Commit(plan, CancellationToken.None, null, GameProcesses.EnsureStopped);
                    File.Copy(Path.Combine(game, FileTransaction.StatePath), Ticket(game, ticket));
                }
                UpdateLog.Write(game, "OK launcher replaced; build=" + plan.BuildId + "; files=" + plan.Files.Count);
                Process.Start(new ProcessStartInfo(Path.Combine(game, ExeName), ResumeArgument + " " + ticket) { WorkingDirectory = game, UseShellExecute = true });
                return 0;
            }
            catch (Exception ex)
            {
                if (game != null) UpdateLog.Write(game, "ERROR " + ex);
                MessageBox.Show("The update could not be finished: " + ex.Message + "\n\nStart the launcher to try again.", "Contra Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static void WaitForExit(int id, long startTicks)
        {
            try
            {
                using (var launcher = Process.GetProcessById(id))
                    if (launcher.StartTime.ToUniversalTime().Ticks == startTicks && !launcher.WaitForExit(60000))
                        throw new UpdateException("The launcher did not close.");
            }
            catch (ArgumentException) { } // Already gone.
            catch (InvalidOperationException) { } // It left while we were looking.
        }

        private static string Ticket(string game, string id) { return Path.Combine(game, FileTransaction.AreaName, "resume-" + id + ".json"); }

        /// <summary>
        /// After such a restart, the build that was just installed, so that the whole source folder does
        /// not have to be read a second time. Otherwise null.
        /// </summary>
        public static string TryResume(string game)
        {
            var args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, ResumeArgument);
            if (index < 0 || index + 1 >= args.Length || args[index + 1].Length != 32 || !args[index + 1].All(Uri.IsHexDigit)) return null;
            string ticket = Ticket(game, args[index + 1]);
            Paths.PlainFile(ticket);
            if (!File.Exists(ticket)) return null;
            bool recent = DateTime.UtcNow - File.GetLastWriteTimeUtc(ticket) < TimeSpan.FromMinutes(5);
            var state = Json.Read<FullState>(ticket);
            File.Delete(ticket);
            if (!recent || !state.Matches(game, CancellationToken.None)) return null;
            FolderSync.CleanUp(game);
            return state.BuildId;
        }
    }
}
