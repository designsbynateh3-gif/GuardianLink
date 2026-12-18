using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using GuardianLink.App.Security;
using GuardianLink.App.Policy;

namespace GuardianLink.App.UI
{
    public class SetupWizardForm : Form
    {
        private readonly TextBox _pass1;
        private readonly TextBox _pass2;
        private readonly Label _passError;
        private readonly DateTimePicker _schoolStart = new() { Format = DateTimePickerFormat.Time, ShowUpDown = true, Width = 120 };
        private readonly DateTimePicker _schoolEnd = new() { Format = DateTimePickerFormat.Time, ShowUpDown = true, Width = 120 };
        private readonly DateTimePicker _bedStart = new() { Format = DateTimePickerFormat.Time, ShowUpDown = true, Width = 120 };
        private readonly DateTimePicker _bedEnd = new() { Format = DateTimePickerFormat.Time, ShowUpDown = true, Width = 120 };
        private readonly CheckBox _blockGames = new() { Text = "Block games", Checked = true };
        private readonly CheckBox _blockVideo = new() { Text = "Block videos", Checked = true };
        private readonly CheckBox _blockSocial = new() { Text = "Block social media", Checked = true };

        public SetupWizardForm()
        {
            Text = "Welcome to GuardianLink — Premium Setup";
            Width = 580;
            Height = 720;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            GuardianTheme.ApplyToForm(this);

            try { Icon = new Icon(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app_icon.ico")); } catch { }
            // fallback: use shield icon
            if (Icon == null) Icon = SystemIcons.Shield;

            _schoolStart.Value = DateTime.Today.AddHours(8);
            _schoolEnd.Value = DateTime.Today.AddHours(15);
            _bedStart.Value = DateTime.Today.AddHours(22);
            _bedEnd.Value = DateTime.Today.AddHours(7);

            _pass1 = CreateStyledPasswordBox();
            _pass2 = CreateStyledPasswordBox();
            _passError = new Label { ForeColor = GuardianTheme.StatusOffline, Font = GuardianTheme.Caption, AutoSize = true, Visible = false, Location = new Point(24, 0) };

            BuildUI();
        }

        private static TextBox CreateStyledPasswordBox()
        {
            var tb = new TextBox
            {
                PasswordChar = '•',
                Width = 260,
                Height = 36,
                BackColor = GuardianTheme.SurfaceInput,
                ForeColor = GuardianTheme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = GuardianTheme.BodyLarge,
                Margin = new Padding(0, 4, 0, 4)
            };
            return tb;
        }

        private void BuildUI()
        {
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = GuardianTheme.SurfaceDark, Padding = new Padding(0) };
            Controls.Add(scroll);

            int y = 0;

            // Hero header with gradient
            var hero = new Panel { Location = new Point(0, y), Size = new Size(580, 110), BackColor = GuardianTheme.SurfaceDark };
            hero.Paint += (s, e) =>
            {
                var rect = new Rectangle(0, 0, hero.Width, hero.Height);
                using var brush = new LinearGradientBrush(rect, GuardianTheme.GradientStart, GuardianTheme.GradientEnd, 135f);
                GuardianTheme.ConfigureHighQualityGraphics(e.Graphics);
                e.Graphics.FillRectangle(brush, rect);
            };
            var heroTitle = new Label { Text = "Welcome to GuardianLink", Font = GuardianTheme.HeadingLarge, ForeColor = Color.White, AutoSize = true, Location = new Point(24, 22), BackColor = Color.Transparent };
            var heroSub = new Label { Text = "Premium protection  •  Local only  •  No cloud required", Font = GuardianTheme.Caption, ForeColor = Color.FromArgb(220, 255, 255, 255), AutoSize = true, Location = new Point(24, 52), BackColor = Color.Transparent };
            var heroBadge = GuardianTheme.CreateBadge("PREMIUM", Color.FromArgb(60, 255, 255, 255), Color.White);
            heroBadge.Location = new Point(24, 74);
            heroBadge.BackColor = Color.FromArgb(40, 255, 255, 255);
            hero.Controls.Add(heroTitle);
            hero.Controls.Add(heroSub);
            hero.Controls.Add(heroBadge);
            // shield accent on right
            var shieldLbl = new Label { Text = "🛡", Font = new Font("Segoe UI", 36), ForeColor = Color.FromArgb(60, 255, 255, 255), AutoSize = true, Location = new Point(480, 24), BackColor = Color.Transparent };
            hero.Controls.Add(shieldLbl);
            scroll.Controls.Add(hero);
            y += 122;

            // Progress dots
            var dots = new Panel { Location = new Point(24, y), Size = new Size(532, 18), BackColor = GuardianTheme.SurfaceDark };
            var dot1 = CreateDot(true); dot1.Location = new Point(242, 4);
            var dot2 = CreateDot(false); dot2.Location = new Point(264, 4);
            var dot3 = CreateDot(false); dot3.Location = new Point(286, 4);
            var stepLbl = new Label { Text = "Step 1 of 1  —  Initial setup", Font = GuardianTheme.Caption, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(312, 2) };
            dots.Controls.Add(dot1); dots.Controls.Add(dot2); dots.Controls.Add(dot3); dots.Controls.Add(stepLbl);
            scroll.Controls.Add(dots);
            y += 28;

            // Card container
            var card = new ModernCardPanel { Location = new Point(24, y), Size = new Size(532, 480), BackColor = GuardianTheme.SurfaceCard, Padding = new Padding(20), CornerRadius = 20, BorderColor = GuardianTheme.Divider };
            scroll.Controls.Add(card);

            int cy = 20;

            // Section: Password
            var secPass = GuardianTheme.CreateSectionHeader("Parent password  —  required to change settings or uninstall");
            secPass.Location = new Point(24, cy); card.Controls.Add(secPass); cy += 32;

            var lblPass1 = new Label { Text = "Password", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(24, cy + 8) };
            _pass1.Location = new Point(130, cy); card.Controls.Add(lblPass1); card.Controls.Add(_pass1); cy += 46;
            var lblPass2 = new Label { Text = "Confirm", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(24, cy + 8) };
            _pass2.Location = new Point(130, cy); card.Controls.Add(lblPass2); card.Controls.Add(_pass2); cy += 46;
            _passError.Location = new Point(130, cy); card.Controls.Add(_passError); cy += 24;

            var hint = new Label { Text = "At least 6 characters. Never stored in plain text — only a secure hash.", Font = GuardianTheme.Caption, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(24, cy) };
            card.Controls.Add(hint); cy += 28;
            card.Controls.Add(new Panel { BackColor = GuardianTheme.Divider, Location = new Point(24, cy), Size = new Size(484, 1) }); cy += 20;

            // Section: School hours
            var secSchool = GuardianTheme.CreateSectionHeader("School hours  —  Mon–Fri, games / video / social restricted");
            secSchool.Location = new Point(24, cy); card.Controls.Add(secSchool); cy += 32;
            var rowSchool = CreateTimeRow("Start", _schoolStart, "End", _schoolEnd);
            rowSchool.Location = new Point(24, cy); card.Controls.Add(rowSchool); cy += 44;

            // Section: Bedtime
            var secBed = GuardianTheme.CreateSectionHeader("Bedtime  —  Every day, games / video / social restricted");
            secBed.Location = new Point(24, cy); card.Controls.Add(secBed); cy += 32;
            var rowBed = CreateTimeRow("Start", _bedStart, "End", _bedEnd);
            rowBed.Location = new Point(24, cy); card.Controls.Add(rowBed); cy += 44;

            // Checkboxes row
            StyleCheckBox(_blockGames); _blockGames.Location = new Point(24, cy);
            StyleCheckBox(_blockVideo); _blockVideo.Location = new Point(180, cy);
            StyleCheckBox(_blockSocial); _blockSocial.Location = new Point(330, cy);
            card.Controls.Add(_blockGames); card.Controls.Add(_blockVideo); card.Controls.Add(_blockSocial);
            cy += 36;

            // Primary CTA
            var finishButton = GuardianTheme.CreatePrimaryButton("Start Protecting This Computer  →", 484, 52);
            finishButton.Location = new Point(24, cy);
            finishButton.Font = GuardianTheme.ButtonFontLarge;
            finishButton.Click += FinishButton_Click;
            card.Controls.Add(finishButton);
            cy += 62;

            var trustLbl = new Label { Text = "🔒  End-to-end encrypted  •  Local SQLite  •  No subscription", Font = GuardianTheme.Caption, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(120, cy) };
            card.Controls.Add(trustLbl);
        }

        private static Panel CreateDot(bool active)
        {
            var p = new Panel { Size = new Size(10, 10), BackColor = active ? GuardianTheme.Primary : GuardianTheme.Divider };
            p.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var brush = new SolidBrush(p.BackColor);
                e.Graphics.FillEllipse(brush, 0, 0, 10, 10);
            };
            return p;
        }

        private static Panel CreateTimeRow(string lbl1, Control c1, string lbl2, Control c2)
        {
            var row = new Panel { Size = new Size(484, 36), BackColor = GuardianTheme.SurfaceCard };
            var l1 = new Label { Text = lbl1, Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(0, 10) };
            c1.Location = new Point(40, 4);
            var l2 = new Label { Text = lbl2, Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(210, 10) };
            c2.Location = new Point(240, 4);
            StylePicker((DateTimePicker)c1);
            StylePicker((DateTimePicker)c2);
            row.Controls.Add(l1); row.Controls.Add(c1); row.Controls.Add(l2); row.Controls.Add(c2);
            return row;
        }

        private static void StylePicker(DateTimePicker p)
        {
            p.BackColor = GuardianTheme.SurfaceInput;
            p.ForeColor = GuardianTheme.TextPrimary;
            p.Font = GuardianTheme.Body;
            p.CalendarMonthBackground = GuardianTheme.SurfaceInput;
        }

        private static void StyleCheckBox(CheckBox cb)
        {
            cb.Font = GuardianTheme.BodySmall;
            cb.ForeColor = GuardianTheme.TextSecondary;
            cb.AutoSize = true;
            cb.FlatStyle = FlatStyle.Flat;
        }

        private void FinishButton_Click(object? sender, EventArgs e)
        {
            _passError.Visible = false;
            if (_pass1.Text.Length < 6)
            {
                _passError.Text = "Choose a password at least 6 characters long.";
                _passError.Visible = true;
                return;
            }
            if (_pass1.Text != _pass2.Text)
            {
                _passError.Text = "Passwords do not match.";
                _passError.Visible = true;
                return;
            }
            PasswordManager.SetPassword(_pass1.Text);
            ScheduleRepository.CreateDefaultSchoolAndBedtime(
                _schoolStart.Value.TimeOfDay, _schoolEnd.Value.TimeOfDay,
                _bedStart.Value.TimeOfDay, _bedEnd.Value.TimeOfDay,
                _blockGames.Checked, _blockVideo.Checked, _blockSocial.Checked);
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
