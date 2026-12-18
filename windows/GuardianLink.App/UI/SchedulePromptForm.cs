using System;
using System.Drawing;
using System.Windows.Forms;
using GuardianLink.App.Monitoring;

namespace GuardianLink.App.UI
{
    public class SchedulePromptForm : Form
    {
        private static bool _isShowing = false;

        public static void ShowPromptIfNeeded()
        {
            if (_isShowing) return;
            var now = DateTime.Now;
            if (now.Hour >= 6 && now.Hour < 12)
            {
                if (!ScreenshotService.IsScheduleCapturedToday())
                {
                    _isShowing = true;
                    var form = new SchedulePromptForm();
                    form.ShowDialog();
                    _isShowing = false;
                }
            }
        }

        public SchedulePromptForm()
        {
            Text = "GuardianLink - Morning Schedule Capture";
            Width = 450;
            Height = 250;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            BackColor = GuardianTheme.SurfaceDark;

            var panel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(20)
            };
            Controls.Add(panel);

            var titleLabel = new Label
            {
                Text = "Good Morning!",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 18, FontStyle.Bold),
                Location = new Point(20, 20),
                AutoSize = true
            };
            panel.Controls.Add(titleLabel);

            var descLabel = new Label
            {
                Text = "Please open your school/daily schedule on your screen, then click the button below to capture and share it with your parents.",
                ForeColor = GuardianTheme.TextSecondary,
                Font = new Font("Segoe UI", 10),
                Location = new Point(20, 60),
                Width = 390,
                Height = 60
            };
            panel.Controls.Add(descLabel);

            var btnCapture = new Button
            {
                Text = "Capture Schedule Screenshot",
                Font = new Font("Segoe UI", 10, FontStyle.Bold),
                BackColor = GuardianTheme.Accent,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(390, 45),
                Location = new Point(20, 130)
            };
            btnCapture.FlatAppearance.BorderSize = 0;
            btnCapture.Click += (s, e) =>
            {
                Hide();
                System.Threading.Thread.Sleep(300); // Give time for window to hide
                try
                {
                    ScreenshotService.CaptureSchedule();
                    Close();
                    // The schedule is now with the parents — remind the student to capture each
                    // completed assignment before submitting it.
                    ShowAssignmentReminder();
                }
                catch (Exception ex)
                {
                    Show();
                    MessageBox.Show($"Failed to capture: {ex.Message}", "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            panel.Controls.Add(btnCapture);
        }

        /// <summary>
        /// Shown right after the morning schedule screenshot is captured: reminds the student to
        /// screenshot each completed assignment before submitting it, so the parents can see the
        /// work that was handed in.
        /// </summary>
        private static void ShowAssignmentReminder()
        {
            using var form = new Form
            {
                Text = "GuardianLink - Assignment Reminder",
                Width = 480,
                Height = 340,
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                TopMost = true,
                BackColor = GuardianTheme.SurfaceDark
            };

            var titleLabel = new Label
            {
                Text = "📚 Before You Submit…",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 17, FontStyle.Bold),
                Location = new Point(24, 22),
                AutoSize = true
            };
            form.Controls.Add(titleLabel);

            var badge = GuardianTheme.CreateBadge("SCHEDULE CAPTURED ✓", GuardianTheme.Accent, Color.White);
            badge.Location = new Point(24, 58);
            form.Controls.Add(badge);

            var bodyLabel = new Label
            {
                Text = "Your schedule screenshot has been captured and shared with your parents.\n\n" +
                       "Now, for every assignment you complete today:\n" +
                       "  1. Finish the assignment.\n" +
                       "  2. Before you submit it, tap the 📷 camera button on your screen to take a " +
                       "screenshot of your completed work.\n" +
                       "  3. Then submit it as you normally would.\n\n" +
                       "This way your parents can see what you handed in.",
                ForeColor = GuardianTheme.TextSecondary,
                Font = new Font("Segoe UI", 10),
                Location = new Point(24, 92),
                Size = new Size(424, 170)
            };
            form.Controls.Add(bodyLabel);

            var okButton = GuardianTheme.CreatePrimaryButton("Got it", 160);
            okButton.Location = new Point(288, 266);
            okButton.Height = 40;
            okButton.Click += (s, e) => form.Close();
            form.Controls.Add(okButton);
            form.AcceptButton = okButton;

            form.ShowDialog();
        }
    }
}
