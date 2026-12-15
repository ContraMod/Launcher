using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Contra.DevSync
{
    /// <summary>The strip that appears below the launcher's artwork while Dev is on.</summary>
    internal sealed class UpdatePanel : Panel
    {
        private const int PanelTop = 548, VersionTop = 670, MotdTop = 692, FormHeight = 716;
        private static readonly Color Gold = Color.FromArgb(255, 210, 100), ButtonBack = Color.FromArgb(47, 35, 14);

        public readonly Button ActionButton, FolderButton, FreshButton;
        private readonly Label stageLabel, buildLabel, detailsLabel, hintLabel;
        private readonly Panel track;
        private readonly ToolTip tip = new ToolTip { AutoPopDelay = 30000 };
        private readonly Timer animation = new Timer { Interval = 80 };
        private readonly Form form;
        private Action restoreForm;
        private string build;
        private int? percent;
        private int phase;
        private bool arranging;

        public UpdatePanel(Form form)
        {
            this.form = form;
            Name = "ContraUpdatePanel";
            Size = new Size(756, 112);
            BackColor = Color.FromArgb(24, 19, 11);
            ForeColor = Gold;

            stageLabel = AddLabel(16, 10, 380, 24, 12F, FontStyle.Bold, Gold);
            buildLabel = AddLabel(396, 13, 186, 20, 9F, FontStyle.Regular, Gold);
            buildLabel.TextAlign = ContentAlignment.MiddleRight;
            buildLabel.Cursor = Cursors.Hand;
            buildLabel.Click += (s, e) => CopyBuild();
            tip.SetToolTip(buildLabel, "Click to copy");
            detailsLabel = AddLabel(16, 40, 566, 21, 9F, FontStyle.Regular, Color.FromArgb(236, 229, 210));
            detailsLabel.AutoEllipsis = true;
            detailsLabel.TextChanged += (s, e) => tip.SetToolTip(detailsLabel, detailsLabel.Text);
            hintLabel = AddLabel(16, 87, 566, 18, 8F, FontStyle.Regular, Color.FromArgb(174, 160, 126));

            track = new Panel { Location = new Point(16, 70), Size = new Size(566, 8), BackColor = Color.FromArgb(64, 51, 27) };
            track.Paint += PaintTrack;
            Controls.Add(track);
            FolderButton = AddButton("Source folder...", 9, 26);
            ActionButton = AddButton("", 41, 30);
            FreshButton = AddButton("Fresh", 77, 26);
            tip.SetToolTip(FreshButton, "Reads the whole source folder again and rebuilds the Dev archive from it");

            animation.Tick += (s, e) => { if (!percent.HasValue) { phase += 14; track.Invalidate(); } };
            Paint += (s, e) => { using (var pen = new Pen(Color.FromArgb(141, 105, 36))) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1); };
            ShowBuild(null);
        }

        private Label AddLabel(int x, int y, int width, int height, float size, FontStyle style, Color color)
        {
            var label = new Label { Location = new Point(x, y), Size = new Size(width, height), Font = new Font("Segoe UI", size, style), ForeColor = color, UseMnemonic = false };
            Controls.Add(label);
            return label;
        }

        private Button AddButton(string text, int y, int height)
        {
            var button = new Button { Text = text, Location = new Point(604, y), Size = new Size(134, height), Font = new Font("Segoe UI", 9F), FlatStyle = FlatStyle.Flat, BackColor = ButtonBack, ForeColor = Gold, Cursor = Cursors.Hand, TabStop = false, UseVisualStyleBackColor = false };
            button.FlatAppearance.BorderColor = Color.FromArgb(181, 134, 37);
            Controls.Add(button);
            return button;
        }

        private void PaintTrack(object sender, PaintEventArgs e)
        {
            using (var brush = new SolidBrush(Color.FromArgb(235, 180, 52)))
            {
                if (percent.HasValue) e.Graphics.FillRectangle(brush, 0, 0, track.Width * percent.Value / 100, track.Height);
                else e.Graphics.FillRectangle(brush, phase % (track.Width + 100) - 100, 0, 100, track.Height);
            }
        }

        private void CopyBuild()
        {
            try { if (build != null) Clipboard.SetText("Dev " + build); }
            catch (System.Runtime.InteropServices.ExternalException) { } // Another program is using the clipboard.
        }

        public void ShowBuild(string id)
        {
            build = id;
            buildLabel.Text = "Version: " + (id ?? "—");
        }

        public void ShowProgress(UpdateProgress progress)
        {
            percent = progress.Percent;
            stageLabel.Text = progress.Stage + (percent.HasValue ? "  |  " + percent + "%" : "");
            if (progress.IsTransfer)
                detailsLabel.Text = TransferMeter.Megabytes(progress.Completed) + " / " + TransferMeter.Megabytes(progress.Total.Value) + "   |   " +
                    (progress.BytesPerSecond.HasValue ? TransferMeter.Megabytes(progress.BytesPerSecond.Value, "0.00") + "/s" : "Measuring speed...") + "   |   Left: " + TransferMeter.TimeLeft(progress.SecondsRemaining);
            else
                detailsLabel.Text = progress.Total.HasValue ? progress.Completed + " / " + progress.Total + " files" : "Please wait...";
            hintLabel.Text = progress.Detail ?? "";
            track.Invalidate();
        }

        public void ShowResult(string title, string details, string hint, bool success)
        {
            percent = success ? 100 : 0;
            stageLabel.Text = title;
            detailsLabel.Text = details;
            hintLabel.Text = hint;
            track.Invalidate();
        }

        /// <summary>Makes room below the artwork and shows the panel there.</summary>
        public void Open()
        {
            if (restoreForm != null) return;
            Control version = Find("versionLabel"), motd = Find("MOTD");
            Size client = form.ClientSize, minimum = form.MinimumSize, maximum = form.MaximumSize;
            Color back = form.BackColor;
            ImageLayout layout = form.BackgroundImageLayout;
            int versionTop = version == null ? 0 : version.Top, motdTop = motd == null ? 0 : motd.Top;
            restoreForm = () =>
            {
                form.MinimumSize = minimum;
                form.MaximumSize = maximum;
                form.ClientSize = client;
                form.BackColor = back;
                form.BackgroundImageLayout = layout;
                if (version != null) version.Top = versionTop;
                if (motd != null) motd.Top = motdTop;
            };
            form.Controls.Add(this);
            form.SizeChanged += FormChanged;
            form.Layout += FormChanged;
            form.BackgroundImageLayoutChanged += FormChanged;
            animation.Start();
            Arrange();
            if (!form.IsHandleCreated) return;
            // The form was centered for its usual height, which can leave the panel off a small screen.
            var screen = Screen.FromControl(form).WorkingArea;
            if (form.Bottom > screen.Bottom) form.Top = Math.Max(screen.Top, screen.Bottom - form.Height);
        }

        public void Close()
        {
            if (restoreForm == null) return;
            animation.Stop();
            form.SizeChanged -= FormChanged;
            form.Layout -= FormChanged;
            form.BackgroundImageLayoutChanged -= FormChanged;
            form.Controls.Remove(this);
            restoreForm();
            restoreForm = null;
        }

        private Control Find(string name) { return form.Controls.Find(name, true).FirstOrDefault(); }

        /// <summary>Switching the language applies the form's own size and layout again.</summary>
        private void FormChanged(object sender, EventArgs e)
        {
            if (restoreForm != null && !arranging && !form.IsDisposed) Arrange();
        }

        private void Arrange()
        {
            arranging = true;
            try
            {
                form.BackColor = Color.FromArgb(20, 15, 8);
                // Centered, the artwork would move down as the form grows.
                form.BackgroundImageLayout = ImageLayout.None;
                if (form.MaximumSize.Height != 0 && form.MaximumSize.Height < FormHeight) form.MaximumSize = new Size(form.MaximumSize.Width, FormHeight);
                if (form.MinimumSize.Height < FormHeight) form.MinimumSize = new Size(form.MinimumSize.Width, FormHeight);
                if (form.ClientSize.Height != FormHeight) form.ClientSize = new Size(form.ClientSize.Width, FormHeight);
                Location = new Point(22, PanelTop);
                Control version = Find("versionLabel"), motd = Find("MOTD");
                if (version != null) version.Top = VersionTop;
                if (motd != null) motd.Top = MotdTop;
                BringToFront();
            }
            finally { arranging = false; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                animation.Dispose();
                tip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
