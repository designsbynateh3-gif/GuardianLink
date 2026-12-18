using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Media;
using System.Windows.Forms;

namespace GuardianLink.App.UI
{
    public static class WarningWindow
    {
        public static void ShowWarning(int warningNumber, int maxWarnings, string reason)
        {
            ShowThemedDialog(
                title: $"Warning {warningNumber} of {maxWarnings}",
                icon: "⚠",
                iconBg: GuardianTheme.StatusWarning,
                message: reason + "\n\n" + (warningNumber >= maxWarnings - 1
                    ? "Another violation will trigger a temporary restriction."
                    : "Continued violations may temporarily restrict this computer."),
                buttonText: "I Understand",
                isPrimary: true);
        }

        public static void ShowRestriction(string title, string message, DateTime? untilUtc)
        {
            string remaining = untilUtc.HasValue
                ? $"Restricted until {untilUtc.Value.ToLocalTime():t} — local time"
                : "A parent must unlock this computer from the GuardianLink app.";
            ShowThemedDialog(
                title: title,
                icon: "🔒",
                iconBg: GuardianTheme.StatusOffline,
                message: message + "\n\n" + remaining,
                buttonText: "OK",
                isPrimary: false);
        }

        private static void ShowThemedDialog(string title, string icon, Color iconBg, string message, string buttonText, bool isPrimary)
        {
            if (Application.OpenForms.Count > 0)
            {
                try
                {
                    var mainForm = Application.OpenForms[0];
                    if (mainForm != null && mainForm.InvokeRequired)
                    {
                        mainForm.BeginInvoke(new Action(() => ShowThemedDialogInner(title, icon, iconBg, message, buttonText, isPrimary)));
                        return;
                    }
                }
                catch { }
            }
            ShowThemedDialogInner(title, icon, iconBg, message, buttonText, isPrimary);
        }

        private static void ShowThemedDialogInner(string title, string icon, Color iconBg, string message, string buttonText, bool isPrimary)
        {
            SystemSounds.Exclamation.Play();

            using var form = new Form
            {
                Text = "GuardianLink — Premium",
                Width = 520,
                Height = 340,
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                TopMost = true,
                BackColor = GuardianTheme.SurfaceDark,
                ShowInTaskbar = false
            };
            GuardianTheme.EnableDoubleBuffering(form);
            form.Paint += (s, e) =>
            {
                using var brush = new LinearGradientBrush(new Rectangle(0, 0, form.Width, 4), GuardianTheme.GradientStart, GuardianTheme.GradientEnd, 0f);
                GuardianTheme.ConfigureHighQualityGraphics(e.Graphics);
                e.Graphics.FillRectangle(brush, 0, 0, form.Width, 4);
            };

            var iconPanel = new ModernCardPanel { Location = new Point(24, 24), Size = new Size(48, 48), BackColor = iconBg, CornerRadius = 14, BorderWidth = 0 };
            var iconLabel = new Label { Text = icon, Font = new Font("Segoe UI", 20), ForeColor = Color.White, AutoSize = false, Size = new Size(48, 48), TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent, Location = new Point(0, 0) };
            iconPanel.Controls.Add(iconLabel);
            form.Controls.Add(iconPanel);

            var titleLabel = new Label
            {
                Text = title,
                Font = GuardianTheme.HeadingMedium,
                ForeColor = GuardianTheme.TextPrimary,
                Location = new Point(88, 28),
                AutoSize = true
            };
            form.Controls.Add(titleLabel);

            var premiumBadge = GuardianTheme.CreateBadge("PREMIUM", Color.FromArgb(30, 91, 111, 230), GuardianTheme.PrimaryLight);
            premiumBadge.Location = new Point(88, 54);
            form.Controls.Add(premiumBadge);

            var msgLabel = new Label
            {
                Text = message,
                Font = GuardianTheme.Body,
                ForeColor = GuardianTheme.TextSecondary,
                Location = new Point(24, 88),
                Size = new Size(460, 130),
                TextAlign = ContentAlignment.MiddleLeft
            };
            form.Controls.Add(msgLabel);

            var divider = new Panel { BackColor = GuardianTheme.Divider, Location = new Point(24, 224), Size = new Size(460, 1) };
            form.Controls.Add(divider);

            Button btn = isPrimary ? GuardianTheme.CreatePrimaryButton(buttonText, 160) : GuardianTheme.CreateSurfaceButton(buttonText, 160);
            btn.Location = new Point(324, 240);
            btn.Height = 40;
            btn.Click += (s, e) => form.Close();
            form.Controls.Add(btn);
            form.AcceptButton = btn;

            form.ShowDialog();
        }
    }
}
