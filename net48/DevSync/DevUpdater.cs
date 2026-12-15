using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Contra.DevSync
{
    /// <summary>
    /// The Dev checkbox: while it is ticked, the launcher keeps the game the same as the synced Dev
    /// folder and only starts it once it is.
    /// </summary>
    internal sealed class DevUpdater
    {
        /// <summary>What stays usable while the game is not ready.</summary>
        private static readonly string[] AlwaysEnabled = { "ExitBtnSm", "MinBtnSm", "ExitBtn", "versionLabel", "MOTD" };

        private readonly Form form;
        private readonly CheckBox toggle;
        private readonly string game;
        private readonly UpdatePanel panel;
        private readonly System.Windows.Forms.Timer display = new System.Windows.Forms.Timer { Interval = 150 };
        private readonly TaskCompletionSource<bool> settled = new TaskCompletionSource<bool>();
        private Dictionary<Control, bool> locked;
        private CancellationTokenSource cancellation;
        private UpdateProgress latest;
        private bool ready, resumed, closeWhenIdle;

        public DevUpdater(Form form, CheckBox toggle, string game)
        {
            this.form = form;
            this.toggle = toggle;
            this.game = game;
            panel = new UpdatePanel(form);
            panel.FolderButton.Click += async (s, e) => { if (ChooseFolder()) await UpdateAsync(); };
            panel.ActionButton.Click += async (s, e) => { if (Busy) Cancel(); else await UpdateAsync(); };
            panel.FreshButton.Click += async (s, e) => await UpdateAsync(true);
            toggle.Click += async (s, e) => await ToggleAsync();
            display.Tick += (s, e) => ShowLatest();
            form.FormClosing += FormClosing;
            form.Disposed += (s, e) => { display.Dispose(); panel.Dispose(); };

            // The add-on this replaces also patches launchers it finds in the update folder, this one
            // included. Such a copy already has that add-on's panel, so it must not get a second one.
            if (typeof(DevUpdater).Assembly.GetReferencedAssemblies().Any(a => a.Name == "ContraDevSync"))
            {
                toggle.Visible = false;
                return;
            }
            Enabled = LoadSettings().IsOn();
            toggle.Checked = Enabled;
            if (!Enabled) return;
            panel.Open();
            LockControls();
        }

        public bool Enabled { get; private set; }

        /// <summary>The launcher is closing to be replaced: the game files must stay as the update found them.</summary>
        public bool RestartPending { get; private set; }

        public bool CanLaunch { get { return !Enabled || ready; } }

        private bool Busy { get { return cancellation != null; } }

        /// <summary>
        /// Starts the first update. The task completes when Dev is ready or turned off, so that the rest
        /// of the launcher's startup does not rename archives while they are being updated.
        /// </summary>
        public Task StartAsync()
        {
            _ = UpdateAsync();
            return settled.Task;
        }

        private DevSettings LoadSettings()
        {
            try { return DevSettings.Load(game); }
            catch (Exception ex)
            {
                UpdateLog.Write(game, "Settings ignored: " + ex.Message);
                return new DevSettings { Enabled = false };
            }
        }

        private async Task ToggleAsync()
        {
            if (Busy) return;
            if (!toggle.Checked)
            {
                await TurnOffAsync();
            }
            else if (HasFolder() ? Try(() => Save(LoadSettings().FindSource())) : ChooseFolder())
            {
                Enabled = true;
                panel.Open();
                await UpdateAsync();
            }
            if (!toggle.IsDisposed) toggle.Checked = Enabled;
        }

        /// <summary>Whether a folder was chosen before; one that was only found still has to be confirmed.</summary>
        private bool HasFolder()
        {
            string chosen = LoadSettings().SourcePath;
            if (string.IsNullOrWhiteSpace(chosen)) return false;
            try { return FolderSync.ValidateSource(game, chosen) != null; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private bool ChooseFolder()
        {
            if (Busy) return false;
            string folder = null;
            return Try(() =>
            {
                folder = FolderPicker.Show(form, "Choose the synced Dev folder (!010), the one with Art, Data, Maps and Window in it", LoadSettings().FindSource());
                if (folder != null) Save(folder);
            }) && folder != null;
        }

        private void Save(string source)
        {
            var settings = LoadSettings();
            settings.TurnOn(FolderSync.ValidateSource(game, source));
            settings.Save(game);
        }

        /// <summary>Runs something the player just asked for, showing what went wrong if it fails.</summary>
        private bool Try(Action action)
        {
            try { action(); return true; }
            catch (Exception ex)
            {
                UpdateLog.Write(game, "ERROR " + ex);
                MessageBox.Show(form, Explain(ex), "Contra Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        private async Task TurnOffAsync()
        {
            bool installed = File.Exists(Path.Combine(game, FileTransaction.StatePath));
            if (installed && MessageBox.Show(form, "Turn off Dev and put your previous game files back?", "Contra Launcher", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            var kept = new List<string>();
            bool done = await WorkAsync("Dev could not be turned off", (report, token) =>
            {
                if (installed) kept = FolderSync.Restore(game, report, token);
                var settings = LoadSettings();
                settings.Enabled = false;
                settings.Save(game);
            });
            if (!done) return;
            Enabled = ready = false;
            panel.Close();
            UnlockControls();
            settled.TrySetResult(true);
            if (kept.Count > 0)
                MessageBox.Show(form, "These files were changed after Dev installed them, so they were left as they are:\n\n" + string.Join("\n", kept.Take(15)) + (kept.Count > 15 ? "\n..." : ""), "Contra Launcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private async Task UpdateAsync(bool fresh = false)
        {
            if (Busy || !Enabled || form.IsDisposed) return;
            ready = false;
            panel.ShowBuild(null);
            UpdateOutcome outcome = null;
            if (!await WorkAsync("Update failed", (report, token) => outcome = Update(fresh, report, token))) return;
            UpdateLog.Write(game, "OK build=" + outcome.BuildId + "; changed=" + outcome.Changed + "; fresh=" + fresh + "; updated=" + outcome.UpdatedCount + "; removed=" + outcome.RemovedCount);
            panel.ShowBuild(outcome.BuildId);

            if (outcome.PendingPlan != null)
            {
                panel.ShowResult("Restarting launcher...", "Installing the new launcher.", "", true);
                RestartPending = Try(() => LauncherSwap.Handoff(game, outcome.PendingPlan));
                if (RestartPending) form.Close();
                else panel.ShowResult("Update failed", "The new launcher could not be installed. Please retry.", "", false);
                return;
            }
            ready = true;
            panel.ShowResult("Ready to play", "Dev is up to date." + (outcome.Changed ? " Files updated: " + outcome.UpdatedCount + ", removed: " + outcome.RemovedCount + "." : ""), "Compare the version with other players before a match.", true);
            panel.ActionButton.Text = "Check updates";
            UnlockControls();
            settled.TrySetResult(true);
        }

        private UpdateOutcome Update(bool fresh, Action<UpdateProgress> report, CancellationToken token)
        {
            if (!resumed)
            {
                resumed = true;
                string build = LauncherSwap.TryResume(game);
                if (build != null) return new UpdateOutcome { BuildId = build };
            }
            return FolderSync.Run(game, DevSettings.Load(game), report, token, fresh: fresh);
        }

        /// <summary>Does work on the game files in the background. Returns whether it succeeded; if not, the panel says why.</summary>
        private async Task<bool> WorkAsync(string failure, Action<Action<UpdateProgress>, CancellationToken> work)
        {
            LockControls();
            cancellation = new CancellationTokenSource();
            toggle.Enabled = panel.FolderButton.Enabled = panel.FreshButton.Enabled = false;
            panel.ActionButton.Text = "Cancel";
            panel.ActionButton.Enabled = true;
            panel.ShowProgress(new UpdateProgress { Stage = "Checking for updates..." });
            display.Start();
            var token = cancellation.Token;
            try
            {
                await Task.Run(() => work(progress => Interlocked.Exchange(ref latest, progress), token));
                return !closeWhenIdle;
            }
            catch (Exception ex)
            {
                UpdateLog.Write(game, "ERROR " + ex);
                bool cancelled = token.IsCancellationRequested;
                panel.ShowResult(cancelled ? "Cancelled" : failure, cancelled ? "Click Retry update to continue, or untick Dev." : Explain(ex), "", false);
                return false;
            }
            finally
            {
                display.Stop();
                latest = null;
                cancellation.Dispose();
                cancellation = null;
                toggle.Enabled = panel.FolderButton.Enabled = panel.FreshButton.Enabled = panel.ActionButton.Enabled = true;
                panel.ActionButton.Text = "Retry update";
                if (closeWhenIdle && !form.IsDisposed) form.Close();
            }
        }

        private void ShowLatest()
        {
            var progress = Interlocked.Exchange(ref latest, null);
            if (progress != null && Busy) panel.ShowProgress(progress);
        }

        private void Cancel()
        {
            cancellation.Cancel();
            panel.ActionButton.Enabled = false;
            panel.ActionButton.Text = "Cancelling...";
        }

        private void FormClosing(object sender, FormClosingEventArgs e)
        {
            // When Windows shuts down there is no time to wait; the journal covers an update cut off by that.
            if (!Busy || e.CloseReason == CloseReason.WindowsShutDown) return;
            e.Cancel = true;
            closeWhenIdle = true;
            Cancel();
        }

        private void LockControls()
        {
            if (locked != null) return;
            locked = form.Controls.Cast<Control>().Where(c => c != panel && c != toggle && !AlwaysEnabled.Contains(c.Name)).ToDictionary(c => c, c => c.Enabled);
            foreach (var control in locked.Keys) control.Enabled = false;
        }

        private void UnlockControls()
        {
            if (locked == null) return;
            foreach (var pair in locked) pair.Key.Enabled = pair.Value;
            locked = null;
        }

        private static string Explain(Exception ex)
        {
            if (ex is UpdateException) return ex.Message;
            if (ex is UnauthorizedAccessException) return "Cannot access update or game files. Check folder permissions and retry.";
            return "Unable to complete the update. Please retry. Details are in " + FileTransaction.AreaName + @"\update.log.";
        }
    }
}
