using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace GuardianLink.App.UI
{
    public class PairingCodeForm : Form
    {
        private readonly string _code;
        private readonly string _ip;
        private readonly Label _countdownLabel;
        private readonly System.Windows.Forms.Timer _timer;
        private DateTime _expiresAt;

        public PairingCodeForm(string code)
        {
            _code = code;
            _ip = Security.QRPairingHelper.GetLocalIpAddress();
            _expiresAt = DateTime.UtcNow.AddMinutes(10);

            Text = "Pair Parent Phone — GuardianLink Premium";
            // Use ClientSize so the FixedDialog border + title bar don't eat into the usable area
            // and clip the QR at the bottom on higher-DPI displays.
            ClientSize = new Size(560, 640);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            GuardianTheme.ApplyToForm(this);
            DoubleBuffered = true;

            const int qrPx = 260;
            string qrPayload = Security.QRPairingHelper.BuildPayloadJson(code);
            Bitmap qrBmp = Security.QRPairingHelper.GenerateQRBitmap(qrPayload, qrPx, qrPx);

            // Hero header
            var hero = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = GuardianTheme.SurfaceDark };
            hero.Paint += (s, e) =>
            {
                using var brush = new LinearGradientBrush(new Rectangle(0, 0, hero.Width, hero.Height), GuardianTheme.GradientStart, GuardianTheme.GradientEnd, 135f);
                GuardianTheme.ConfigureHighQualityGraphics(e.Graphics);
                e.Graphics.FillRectangle(brush, new Rectangle(0, 0, hero.Width, hero.Height));
            };
            var heroTitle = new Label { Text = "Pair Your Phone", Font = GuardianTheme.HeadingMedium, ForeColor = Color.White, AutoSize = true, Location = new Point(20, 14), BackColor = Color.Transparent };
            var heroSub = new Label { Text = "Scan the QR code with GuardianLink Parent", Font = GuardianTheme.BodySmall, ForeColor = Color.FromArgb(220, 255, 255, 255), AutoSize = true, Location = new Point(20, 38), BackColor = Color.Transparent };
            var badge = GuardianTheme.CreateBadge("SECURE QR", Color.FromArgb(50, 255, 255, 255), Color.White);
            badge.Location = new Point(380, 22); badge.BackColor = Color.FromArgb(40, 255, 255, 255);
            hero.Controls.Add(heroTitle); hero.Controls.Add(heroSub); hero.Controls.Add(badge);
            Controls.Add(hero);

            // QR card (white, rounded)
            var card = new ModernCardPanel { Location = new Point(140, 80), Size = new Size(280, 280), BackColor = Color.White, Padding = new Padding(10), CornerRadius = 20, BorderColor = Color.FromArgb(30, 42, 46, 82) };
            var qrBox = new PictureBox
            {
                Image = qrBmp,
                Size = new Size(qrPx, qrPx),
                SizeMode = PictureBoxSizeMode.Zoom,
                Location = new Point(10, 10),
                BackColor = Color.White
            };
            card.Controls.Add(qrBox);
            Controls.Add(card);

            // Countdown
            _countdownLabel = new Label
            {
                Location = new Point(20, 372),
                Size = new Size(520, 20),
                TextAlign = ContentAlignment.TopCenter,
                Font = GuardianTheme.CaptionBold,
                ForeColor = GuardianTheme.StatusWarning,
                Text = "Expires in 10:00"
            };
            Controls.Add(_countdownLabel);
            _timer = new System.Windows.Forms.Timer { Interval = 1000 };
            _timer.Tick += (_, _) => UpdateCountdown();
            _timer.Start();

            // Info pills
            int pillY = 398;
            var pillIp = CreatePill($"Computer: {_ip}", GuardianTheme.SurfaceElevated);
            pillIp.Location = new Point(24, pillY);
            var pillCode = CreatePill($"Code: {_code}", GuardianTheme.Primary);
            pillCode.Location = new Point(290, pillY);
            Controls.Add(pillIp); Controls.Add(pillCode);

            var copyIpBtn = GuardianTheme.CreateGhostButton("Copy IP", 100);
            copyIpBtn.Location = new Point(24, pillY + 34); copyIpBtn.Height = 28;
            copyIpBtn.Click += (_, _) => Clipboard.SetText(_ip);
            var copyCodeBtn = GuardianTheme.CreateGhostButton("Copy Code", 110);
            copyCodeBtn.Location = new Point(290, pillY + 34); copyCodeBtn.Height = 28;
            copyCodeBtn.Click += (_, _) => Clipboard.SetText(_code);
            Controls.Add(copyIpBtn); Controls.Add(copyCodeBtn);

            // Divider + instructions
            var divider = GuardianTheme.CreateDivider(512);
            divider.Location = new Point(24, 466);
            Controls.Add(divider);

            var instr = new Label
            {
                Location = new Point(24, 484),
                Size = new Size(512, 40),
                TextAlign = ContentAlignment.TopCenter,
                Font = GuardianTheme.BodySmall,
                ForeColor = GuardianTheme.TextSecondary,
                Text = "Both devices must be on the same Wi-Fi. The code is single-use and encrypted."
            };
            Controls.Add(instr);

            var trust = new Label
            {
                Location = new Point(24, 528),
                Size = new Size(512, 16),
                TextAlign = ContentAlignment.TopCenter,
                Font = GuardianTheme.Caption,
                ForeColor = GuardianTheme.TextSecondary,
                Text = "End-to-end encrypted  •  Local network only  •  No cloud"
            };
            Controls.Add(trust);
        }

        private void UpdateCountdown()
        {
            var remaining = _expiresAt - DateTime.UtcNow;
            if (remaining.TotalSeconds <= 0)
            {
                _countdownLabel.Text = "Expired — close and generate a new code";
                _countdownLabel.ForeColor = GuardianTheme.StatusOffline;
                _timer.Stop();
                return;
            }
            _countdownLabel.Text = $"Expires in {remaining.Minutes:D1}:{remaining.Seconds:D2}";
            _countdownLabel.ForeColor = remaining.TotalMinutes < 2 ? GuardianTheme.StatusOffline : GuardianTheme.StatusWarning;
        }

        private static Label CreatePill(string text, Color bg)
        {
            var lbl = new Label
            {
                Text = "  " + text + "  ",
                Font = new Font("Consolas", 10, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = bg,
                AutoSize = true,
                Padding = new Padding(10, 6, 10, 6)
            };
            GuardianTheme.AddRoundedRegion(lbl, 10);
            return lbl;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }
}
