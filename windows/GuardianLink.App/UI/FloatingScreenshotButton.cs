using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using GuardianLink.App.Monitoring;
using GuardianLink.App.UI;

namespace GuardianLink.App.UI
{
    public class FloatingScreenshotButton : Form
    {
        private readonly ScreenshotService _screenshotService;

        public FloatingScreenshotButton(ScreenshotService screenshotService)
        {
            _screenshotService = screenshotService;

            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            ShowInTaskbar = false;
            Size = new Size(48, 48);
            StartPosition = FormStartPosition.Manual;
            BackColor = GuardianTheme.Primary;
            Opacity = 0.85;

            var screen = Screen.PrimaryScreen;
            if (screen != null)
            {
                Location = new Point(
                    screen.WorkingArea.Right - 60,
                    screen.WorkingArea.Bottom - 120);
            }

            var label = new Label
            {
                Text = "\uD83D\uDCF7",
                Font = new Font("Segoe UI Emoji", 16),
                ForeColor = Color.White,
                AutoSize = false,
                Size = new Size(48, 48),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand
            };
            label.Click += (_, _) => CaptureScreenshot();
            Controls.Add(label);

            label.MouseEnter += (_, _) => { Opacity = 1.0; };
            label.MouseLeave += (_, _) => { Opacity = 0.85; };

            HandleCreated += (_, _) =>
            {
                try
                {
                    using var path = GuardianTheme.RoundedRect(new Rectangle(0, 0, Width, Height), 24);
                    Region = new Region(path);
                }
                catch { }
            };
        }

        private void CaptureScreenshot()
        {
            try
            {
                ScreenshotService.CaptureStudent();

                var origColor = BackColor;
                BackColor = GuardianTheme.Accent;
                var t = new System.Windows.Forms.Timer { Interval = 300 };
                t.Tick += (_, _) =>
                {
                    BackColor = origColor;
                    t.Stop();
                    t.Dispose();
                };
                t.Start();
            }
            catch { }
        }
    }
}
