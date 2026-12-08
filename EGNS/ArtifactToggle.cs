using System;
using System.Drawing;
using System.Windows.Forms;
using Guna.UI2.WinForms;

namespace EGNS
{
    internal static class ArtifactToggle
    {
        private static readonly Color BackgroundColor = Color.FromArgb(11, 12, 25);
        private static readonly Color AccentColor = Color.FromArgb(81, 88, 164);
        private static readonly Color HighlightColor = Color.FromArgb(111, 118, 184);

        public static Guna2ToggleSwitch Configure(Guna2Button button, Guna2ProgressBar value, bool enabled, EventHandler changed)
        {
            button.FillColor = BackgroundColor;
            button.HoverState.FillColor = BackgroundColor;
            button.CheckedState.FillColor = BackgroundColor;
            button.DisabledState.FillColor = BackgroundColor;
            button.ForeColor = Color.White;
            button.HoverState.ForeColor = Color.White;
            button.CheckedState.ForeColor = Color.White;
            button.DisabledState.ForeColor = Color.White;
            button.PressedColor = BackgroundColor;
            button.PressedDepth = 0;
            button.Cursor = Cursors.Hand;
            button.AccessibleName = "Artifact markers";

            float scaleX = button.Width / 326F;
            float scaleY = button.Height / 32F;
            Guna2ToggleSwitch toggle = new Guna2ToggleSwitch
            {
                Name = "tglArtifact",
                BackColor = BackgroundColor,
                Location = new Point((int)Math.Round(120 * scaleX), (int)Math.Round(7 * scaleY)),
                Size = new Size((int)Math.Round(36 * scaleX), (int)Math.Round(18 * scaleY)),
                AutoRoundedCorners = true,
                Animated = true,
                Cursor = Cursors.Hand,
                TabIndex = 0,
                TabStop = true,
                AccessibleName = "Artifact markers",
                AccessibleRole = AccessibleRole.CheckButton,
                Checked = enabled
            };
            toggle.CheckedState.FillColor = AccentColor;
            toggle.CheckedState.BorderColor = HighlightColor;
            toggle.CheckedState.BorderThickness = 1;
            toggle.CheckedState.InnerColor = Color.White;
            toggle.UncheckedState.FillColor = Color.FromArgb(42, 44, 65);
            toggle.UncheckedState.BorderColor = HighlightColor;
            toggle.UncheckedState.BorderThickness = 1;
            toggle.UncheckedState.InnerColor = Color.FromArgb(190, 193, 216);

            value.Left = (int)Math.Round(166 * scaleX);
            value.Width = button.Width - value.Left - (int)Math.Round(4 * scaleX);
            value.FillColor = BackgroundColor;
            value.Cursor = Cursors.Hand;
            value.TabStop = false;
            value.Click += (sender, e) => button.PerformClick();

            toggle.CheckedChanged += (sender, e) => UpdateDescription(button, toggle);
            toggle.CheckedChanged += changed;
            button.Controls.Add(toggle);
            toggle.BringToFront();
            UpdateDescription(button, toggle);
            return toggle;
        }

        private static void UpdateDescription(Guna2Button button, Guna2ToggleSwitch toggle)
        {
            string description = toggle.Checked ? "Artifact markers: on" : "Artifact markers: off";
            button.AccessibleDescription = description;
            toggle.AccessibleDescription = description;
        }
    }
}
