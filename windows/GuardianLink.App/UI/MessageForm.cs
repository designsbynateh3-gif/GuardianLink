using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace GuardianLink.App.UI
{
    public class MessageForm : Form
    {
        public MessageForm(string senderName, string message)
        {
            Text = "GuardianLink Message";
            Width = 480;
            Height = 320;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            BackColor = GuardianTheme.SurfaceDark;
            ShowInTaskbar = false;

            var header = new Panel
            {
                Dock = DockStyle.Top,
                Height = 60
            };
            header.Paint += (s, e) =>
            {
                using var brush = new LinearGradientBrush(
                    new Rectangle(0, 0, header.Width, 60),
                    GuardianTheme.GradientStart, GuardianTheme.GradientEnd, 0f);
                e.Graphics.FillRectangle(brush, header.ClientRectangle);
            };

            var titleLabel = new Label
            {
                Text = $"  Message from {senderName}",
                ForeColor = GuardianTheme.TextOnGradient,
                Font = GuardianTheme.HeadingMedium,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };
            header.Controls.Add(titleLabel);

            var bodyPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(30, 20, 30, 10)
            };

            var messageLabel = new Label
            {
                Text = message,
                ForeColor = GuardianTheme.TextPrimary,
                Font = GuardianTheme.BodyLarge,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.TopLeft
            };
            bodyPanel.Controls.Add(messageLabel);

            var footer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 60
            };

            var okBtn = new Button
            {
                Text = "OK",
                Width = 120,
                Height = 40,
                FlatStyle = FlatStyle.Flat,
                BackColor = GuardianTheme.Primary,
                ForeColor = GuardianTheme.TextOnGradient,
                Font = GuardianTheme.ButtonFontLarge,
                DialogResult = DialogResult.OK,
                Location = new Point(340, 10)
            };
            okBtn.FlatAppearance.BorderSize = 0;
            GuardianTheme.AddRoundedRegion(okBtn, 8);
            okBtn.Click += (s, e) => Close();
            footer.Controls.Add(okBtn);

            Controls.Add(bodyPanel);
            Controls.Add(header);
            Controls.Add(footer);

            Opacity = 0;
            var fadeIn = new System.Windows.Forms.Timer { Interval = 15 };
            int steps = 0;
            fadeIn.Tick += (s, e) =>
            {
                steps++;
                Opacity = Math.Min(1.0, steps / 15.0);
                if (Opacity >= 1.0) fadeIn.Stop();
            };
            fadeIn.Start();

            TopMost = true;
            BringToFront();
            Activate();
        }

        public static void ShowPopup(string senderName, string message)
        {
            var thread = new System.Threading.Thread(() =>
            {
                using var form = new MessageForm(senderName, message);
                // Parent messages are allowed to appear above the full-screen lock.
                form.Shown += (_, _) => LockScreenManager.RaiseAboveLock(form);
                Application.Run(form);
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
        }
    }
}
