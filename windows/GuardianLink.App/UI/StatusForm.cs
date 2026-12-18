using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using GuardianLink.App.Monitoring;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.UI
{
    public class StatusForm : Form
    {
        public StatusForm()
        {
            Text = "GuardianLink Status";
            Width = 540;
            Height = 620;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            GuardianTheme.ApplyToForm(this);
            Paint += (_, e) => GuardianTheme.PaintGradientBackground(this, e, GuardianTheme.SurfaceDark, Color.FromArgb(20, 24, 50));
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            BuildUI();
        }

        private void BuildUI()
        {
            Controls.Clear();

            var (warnings, oneHourCount, until, longLock, _, _) = ViolationEngine.GetState();
            var activeSchedule = ScheduleRepository.GetAll().Find(s => s.IsActiveNow(DateTime.Now));
            var foregroundApp = ProcessMonitor.CurrentForegroundApp ?? "Unknown";
            bool restricted = ViolationEngine.IsCurrentlyRestricted();

            int y = 20;

            var shield = new Label { Text = "GuardianLink", Font = GuardianTheme.HeadingLarge, ForeColor = GuardianTheme.TextPrimary, AutoSize = true, Location = new Point(24, y), BackColor = Color.Transparent };
            Controls.Add(shield);
            y += 40;

            var subtitle = new Label { Text = "Protection Status", Font = GuardianTheme.Body, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(24, y), BackColor = Color.Transparent };
            Controls.Add(subtitle);
            y += 30;

            var div1 = GuardianTheme.CreateDivider(460);
            div1.Location = new Point(24, y);
            Controls.Add(div1);
            y += 20;

            string modeName;
            Color modeColor;
            if (activeSchedule != null)
            {
                modeName = activeSchedule.Name + " Mode Active";
                modeColor = activeSchedule.Name == "School" ? GuardianTheme.Primary : GuardianTheme.StatusWarning;
            }
            else
            {
                modeName = "Normal Mode";
                modeColor = GuardianTheme.StatusOnline;
            }

            var modeCard = new ModernCardPanel
            {
                Location = new Point(24, y),
                Size = new Size(460, 64),
                CornerRadius = GuardianTheme.CardCornerRadius,
                BackColor = GuardianTheme.SurfaceCard
            };
            var modeLabel = new Label { Text = modeName, Font = GuardianTheme.HeadingSmall, ForeColor = modeColor, AutoSize = true, Location = new Point(16, 12), BackColor = Color.Transparent };
            var modeDesc = new Label
            {
                Text = activeSchedule != null
                    ? $"Restricted: {(activeSchedule.BlockGames ? "Games " : "")}{(activeSchedule.BlockVideo ? "Video " : "")}{(activeSchedule.BlockSocial ? "Social" : "")}"
                    : "All systems active and monitoring",
                Font = GuardianTheme.BodySmall,
                ForeColor = GuardianTheme.TextSecondary,
                AutoSize = true,
                Location = new Point(16, 36),
                BackColor = Color.Transparent
            };
            modeCard.Controls.Add(modeLabel);
            modeCard.Controls.Add(modeDesc);
            Controls.Add(modeCard);
            y += 80;

            int statY = y;
            int statW = 148;
            int statH = 80;

            var warnCard = new ModernCardPanel { Location = new Point(24, statY), Size = new Size(statW, statH), CornerRadius = 14 };
            var warnVal = new Label { Text = $"{warnings}/3", Font = new Font("Segoe UI", 20, FontStyle.Bold), ForeColor = warnings > 0 ? GuardianTheme.StatusWarning : GuardianTheme.TextPrimary, AutoSize = true, Location = new Point(14, 10), BackColor = Color.Transparent };
            var warnLbl = new Label { Text = "Warnings", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(14, 50), BackColor = Color.Transparent };
            warnCard.Controls.Add(warnVal); warnCard.Controls.Add(warnLbl);

            var restrictCard = new ModernCardPanel { Location = new Point(24 + statW + 8, statY), Size = new Size(statW, statH), CornerRadius = 14 };
            var restrictVal = new Label { Text = restricted ? "Yes" : "No", Font = new Font("Segoe UI", 20, FontStyle.Bold), ForeColor = restricted ? GuardianTheme.StatusOffline : GuardianTheme.StatusOnline, AutoSize = true, Location = new Point(14, 10), BackColor = Color.Transparent };
            var restrictLbl = new Label { Text = "Restricted", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(14, 50), BackColor = Color.Transparent };
            restrictCard.Controls.Add(restrictVal); restrictCard.Controls.Add(restrictLbl);

            var appCard = new ModernCardPanel { Location = new Point(24 + (statW + 8) * 2, statY), Size = new Size(statW, statH), CornerRadius = 14 };
            var appVal = new Label { Text = foregroundApp.Length > 12 ? foregroundApp[..12] + ".." : foregroundApp, Font = new Font("Segoe UI", 12, FontStyle.Bold), ForeColor = GuardianTheme.TextPrimary, AutoSize = true, Location = new Point(12, 14), BackColor = Color.Transparent };
            var appLbl = new Label { Text = "Active App", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(12, 50), BackColor = Color.Transparent };
            appCard.Controls.Add(appVal); appCard.Controls.Add(appLbl);

            Controls.Add(warnCard); Controls.Add(restrictCard); Controls.Add(appCard);
            y += 96;

            if (restricted)
            {
                var warnBanner = new ModernCardPanel
                {
                    Location = new Point(24, y),
                    Size = new Size(460, 56),
                    CornerRadius = 16,
                    BorderColor = GuardianTheme.StatusWarning
                };
                string restrictionMsg = longLock
                    ? "24-hour lock active. A parent must unlock from the Android app."
                    : $"Restricted until: {(until.HasValue ? until.Value.ToLocalTime().ToString("t") : "unknown")}";
                var warnBannerText = new Label { Text = restrictionMsg, Font = GuardianTheme.Body, ForeColor = GuardianTheme.StatusWarning, AutoSize = true, Location = new Point(16, 16), BackColor = Color.Transparent };
                warnBanner.Controls.Add(warnBannerText);
                Controls.Add(warnBanner);
                y += 68;
            }

            var div2 = GuardianTheme.CreateDivider(460);
            div2.Location = new Point(24, y);
            Controls.Add(div2);
            y += 16;

            var infoText = new Label
            {
                Text = "This computer is managed by GuardianLink.\nRight-click the tray icon for controls.\nAsk a parent if you have questions.",
                Font = GuardianTheme.BodySmall,
                ForeColor = GuardianTheme.TextSecondary,
                AutoSize = true,
                Location = new Point(24, y),
                MaximumSize = new Size(480, 60),
                BackColor = Color.Transparent
            };
            Controls.Add(infoText);
            y += 72;

            var closeBtn = GuardianTheme.CreatePrimaryButton("OK", 120);
            closeBtn.Location = new Point(384, y);
            closeBtn.Click += (_, _) => Close();
            Controls.Add(closeBtn);

            ActiveControl = closeBtn;
        }
    }
}

