using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using GuardianLink.App.Filtering;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.UI
{
    /// <summary>
    /// Deeper Windows-side settings: live protection status (restrictions, game ban, bedtime),
    /// schedule editor (school + bedtime times, days and block flags), the website blocklist
    /// and the content-word list. Opened password-gated from the tray menu. Every save is
    /// immediate and reflected by the monitors within their cache window.
    /// </summary>
    public class SettingsForm : Form
    {
        private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
        private Label _statusSummary = new();

        public SettingsForm()
        {
            Text = "GuardianLink Settings";
            ClientSize = new Size(860, 660);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            GuardianTheme.ApplyToForm(this);
            BackColor = GuardianTheme.SurfaceDark;

            BuildTabs();
            Controls.Add(_tabs);
            Load += (_, _) => RefreshStatusTab();
        }

        private void BuildTabs()
        {
            _tabs.TabPages.Add(BuildProtectionTab());
            _tabs.TabPages.Add(BuildSchedulesTab());
            _tabs.TabPages.Add(BuildSitesTab());
            _tabs.TabPages.Add(BuildWordsTab());
        }

        // ── Tab 1: Protection status & parental controls ─────────────────────────────────────

        private TabPage BuildProtectionTab()
        {
            var page = new TabPage("Protection");
            page.BackColor = GuardianTheme.SurfaceDark;

            _statusSummary = new Label
            {
                Location = new Point(16, 16),
                Size = new Size(800, 150),
                Font = GuardianTheme.Body,
                ForeColor = GuardianTheme.TextSecondary,
                BackColor = Color.Transparent
            };
            page.Controls.Add(_statusSummary);

            var btnUnlock = GuardianTheme.CreatePrimaryButton("Unlock computer (full)", 220);
            btnUnlock.Location = new Point(16, 180);
            btnUnlock.Click += (_, _) => { ViolationEngine.ParentUnlock(); LockScreenManager.Hide(); RefreshStatusTab(); };
            page.Controls.Add(btnUnlock);

            var btnEndGameBan = GuardianTheme.CreatePrimaryButton("End game ban now", 220);
            btnEndGameBan.Location = new Point(252, 180);
            btnEndGameBan.Click += (_, _) => { ViolationEngine.ClearGameBan(); RefreshStatusTab(); };
            page.Controls.Add(btnEndGameBan);

            var btnClearWarnings = GuardianTheme.CreateGhostButton("Clear warnings", 220);
            btnClearWarnings.Location = new Point(16, 230);
            btnClearWarnings.Click += (_, _) => { ViolationEngine.ParentClearWarnings(); RefreshStatusTab(); };
            page.Controls.Add(btnClearWarnings);

            var btnBedPass = GuardianTheme.CreateGhostButton("Grant 30-min bedtime pass", 220);
            btnBedPass.Location = new Point(252, 230);
            btnBedPass.Click += (_, _) => { ViolationEngine.GrantBedtimePass(30); RefreshStatusTab(); };
            page.Controls.Add(btnBedPass);

            var btnRevokePass = GuardianTheme.CreateGhostButton("Revoke bedtime pass", 220);
            btnRevokePass.Location = new Point(488, 230);
            btnRevokePass.Click += (_, _) => { ViolationEngine.RevokeBedtimePass(); RefreshStatusTab(); };
            page.Controls.Add(btnRevokePass);

            // Bedtime internet suspension toggle (the full-screen lock already covers the screen;
            // this additionally drops outbound internet while the bedtime lockdown is active).
            var chkBedInternet = new CheckBox
            {
                Text = "Suspend internet during bedtime lockdown (firewall block, removed automatically in the morning)",
                Location = new Point(16, 286),
                AutoSize = true,
                Font = GuardianTheme.BodySmall,
                ForeColor = GuardianTheme.TextSecondary,
                BackColor = Color.Transparent,
                Checked = Database.GetSetting("BedtimeInternetBlockEnabled") != "0",
                FlatStyle = FlatStyle.Flat
            };
            chkBedInternet.CheckedChanged += (_, _) =>
                Database.SetSetting("BedtimeInternetBlockEnabled", chkBedInternet.Checked ? "1" : "0");
            page.Controls.Add(chkBedInternet);

            var note = new Label
            {
                Text = "Guidance: the game ban (2 hours) is the automatic consequence of mature content and restriction triggers.\n" +
                       "Ending it or unlocking early is a parent override — it does not reset the underlying violation history.\n" +
                       "If the internet stays blocked after an app crash, run (as admin): netsh advfirewall firewall delete rule name=\"GuardianLink Bedtime Block\"",
                Location = new Point(16, 320),
                Size = new Size(800, 56),
                Font = GuardianTheme.Caption,
                ForeColor = GuardianTheme.TextSecondary,
                BackColor = Color.Transparent
            };
            page.Controls.Add(note);
            return page;
        }

        private void RefreshStatusTab()
        {
            try
            {
                var (warnings, oneHourCount, until, longLock, pending, _) = ViolationEngine.GetState();
                var gameBan = ViolationEngine.GetGameBanUntil();
                var porn = ViolationEngine.GetPornRestrictionUntil();
                var pass = ViolationEngine.GetBedtimePassUntil();
                var now = DateTime.Now;

                string summary =
                    $"Warnings: {warnings}/3      One-hour restrictions: {oneHourCount}/3      Pending school timeout: {pending}h\n\n" +
                    (longLock ? "⚠ 24-hour lock is ACTIVE (parent unlock required)\n" : "") +
                    (porn.HasValue && porn.Value > DateTime.UtcNow ? $"⚠ Mature-content lock until {porn.Value.ToLocalTime():t}\n" : "") +
                    (gameBan.HasValue && gameBan.Value > DateTime.UtcNow ? $"🎮 Game ban (no games) until {gameBan.Value.ToLocalTime():t}\n" : "🎮 Game ban: none\n") +
                    (pass.HasValue && pass.Value > DateTime.UtcNow ? $"🌙 Bedtime pass until {pass.Value.ToLocalTime():t}\n" : "") +
                    (Policy.BedtimePolicy.IsBedtimeLockActive() ? "🌙 Bedtime lockdown is ACTIVE\n" : "") +
                    (until.HasValue && until.Value > DateTime.UtcNow ? $"Restricted until {until.Value.ToLocalTime():t}\n" : "");
                _statusSummary.Text = summary.Trim();
                _statusSummary.Text += $"\n\nLocal time: {now:ddd MMM d, HH:mm}";
            }
            catch { }
        }

        // ── Tab 2: Schedules ─────────────────────────────────────────────────────────────────

        private readonly Dictionary<int, ScheduleRow> _scheduleRows = new();

        private class ScheduleRow
        {
            public int Id;
            public TextBox NameBox = new();
            public DateTimePicker Start = new() { Format = DateTimePickerFormat.Time, ShowUpDown = true, Width = 100 };
            public DateTimePicker End = new() { Format = DateTimePickerFormat.Time, ShowUpDown = true, Width = 100 };
            public CheckBox Games = new() { Text = "Games", AutoSize = true };
            public CheckBox Video = new() { Text = "Video", AutoSize = true };
            public CheckBox Social = new() { Text = "Social", AutoSize = true };
            public CheckBox[] Days = Array.Empty<CheckBox>();
        }

        private TabPage BuildSchedulesTab()
        {
            var page = new TabPage("Schedules");
            page.BackColor = GuardianTheme.SurfaceDark;
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = GuardianTheme.SurfaceDark };
            page.Controls.Add(scroll);

            int y = 16;
            var header = new Label
            {
                Text = "School & Bedtime windows. Games / video / social are blocked while a window is active.\n" +
                       "Bedtime is a hard lockdown (full-screen lock + internet off) unless the parent grants extra time.",
                Location = new Point(16, y), Size = new Size(800, 40),
                Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary,
                BackColor = Color.Transparent
            };
            scroll.Controls.Add(header);
            y += 48;

            var schedules = ScheduleRepository.GetAll();
            if (schedules.Count == 0)
            {
                var none = new Label
                {
                    Text = "No schedules yet — run first-run setup or add one.",
                    Location = new Point(16, y), AutoSize = true,
                    Font = GuardianTheme.Body, ForeColor = GuardianTheme.TextPrimary
                };
                scroll.Controls.Add(none);
                return page;
            }

            int rowY = y;
            foreach (var s in schedules)
            {
                var row = new ScheduleRow { Id = s.Id };
                row.NameBox.Text = s.Name;
                row.NameBox.Width = 130;
                row.Start.Value = DateTime.Today.Add(s.Start);
                row.End.Value = DateTime.Today.Add(s.End);
                row.Games.Checked = s.BlockGames;
                row.Video.Checked = s.BlockVideo;
                row.Social.Checked = s.BlockSocial;
                row.Days = Enum.GetValues<DayOfWeek>().Select(d => new CheckBox
                {
                    Text = d.ToString().Substring(0, 2),
                    AutoSize = true,
                    Checked = s.Days.Contains(d),
                    Tag = d
                }).ToArray();

                var card = new ModernCardPanel
                {
                    Location = new Point(16, rowY),
                    Size = new Size(820, 150),
                    BackColor = GuardianTheme.SurfaceCard,
                    CornerRadius = 14
                };

                // Row 1: name + times + block flags
                int x = 14;
                row.NameBox.Location = new Point(x, 14); card.Controls.Add(row.NameBox); x += 150;
                var lblStart = new Label { Text = "Start", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(x, 22) };
                card.Controls.Add(lblStart); x += 40;
                row.Start.Location = new Point(x, 14); card.Controls.Add(row.Start); x += 112;
                var lblEnd = new Label { Text = "End", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(x, 22) };
                card.Controls.Add(lblEnd); x += 32;
                row.End.Location = new Point(x, 14); card.Controls.Add(row.End); x += 112;

                row.Games.Location = new Point(x + 8, 18); row.Video.Location = new Point(x + 92, 18); row.Social.Location = new Point(x + 180, 18);
                StyleCheck(row.Games); StyleCheck(row.Video); StyleCheck(row.Social);
                card.Controls.Add(row.Games); card.Controls.Add(row.Video); card.Controls.Add(row.Social);

                // Row 2: days + help + buttons
                var lblDays = new Label { Text = "Active days:", Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(14, 62) };
                card.Controls.Add(lblDays);
                int dx = 110;
                foreach (var day in row.Days)
                {
                    StyleCheck(day);
                    day.Location = new Point(dx, 60);
                    card.Controls.Add(day);
                    dx += 32;
                }
                var help = new Label
                {
                    Text = "window can cross midnight (e.g. 10 PM – 7 AM)",
                    Location = new Point(14, 92), AutoSize = true,
                    Font = GuardianTheme.Caption, ForeColor = GuardianTheme.TextSecondary,
                    BackColor = Color.Transparent
                };
                card.Controls.Add(help);

                var save = GuardianTheme.CreatePrimaryButton("Save", 100);
                save.Location = new Point(640, 58);
                save.Click += (_, _) => SaveScheduleRow(row);
                card.Controls.Add(save);

                var delete = GuardianTheme.CreateGhostButton("Delete", 100);
                delete.Location = new Point(640, 108);
                delete.Click += (_, _) => DeleteSchedule(row.Id);
                card.Controls.Add(delete);

                scroll.Controls.Add(card);
                _scheduleRows[s.Id] = row;
                rowY += 162;
            }

            var addBtn = GuardianTheme.CreateGhostButton("+ Add window", 150);
            addBtn.Location = new Point(16, rowY + 4);
            addBtn.Click += (_, _) => AddSchedule();
            scroll.Controls.Add(addBtn);
            return page;
        }

        private void StyleCheck(CheckBox cb)
        {
            cb.Font = GuardianTheme.BodySmall;
            cb.ForeColor = GuardianTheme.TextSecondary;
            cb.FlatStyle = FlatStyle.Flat;
        }

        private void SaveScheduleRow(ScheduleRow row)
        {
            if (string.IsNullOrWhiteSpace(row.NameBox.Text))
            {
                MessageBox.Show("Give the window a name (e.g. School or Bedtime).", "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var schedule = new Schedule
            {
                Id = row.Id,
                Name = row.NameBox.Text.Trim(),
                Start = row.Start.Value.TimeOfDay,
                End = row.End.Value.TimeOfDay,
                BlockGames = row.Games.Checked,
                BlockVideo = row.Video.Checked,
                BlockSocial = row.Social.Checked,
                BlockInternet = false,
                Days = row.Days.Where(d => d.Checked).Select(d => (DayOfWeek)d.Tag!).ToList()
            };
            if (schedule.Days.Count == 0)
            {
                MessageBox.Show("Pick at least one day.", "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ScheduleRepository.Save(schedule);
            ActivityLogger.Log("ParentAction", $"Updated schedule: {schedule.Name}");
            MessageBox.Show("Schedule saved.", "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void AddSchedule()
        {
            var schedule = new Schedule
            {
                Name = "New Window",
                Start = new TimeSpan(9, 0, 0),
                End = new TimeSpan(15, 0, 0),
                Days = new List<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday },
                BlockGames = true,
                BlockVideo = true,
                BlockSocial = true
            };
            ScheduleRepository.Save(schedule);
            _scheduleRows.Clear();
            _tabs.TabPages.RemoveAt(1);
            _tabs.TabPages.Insert(1, BuildSchedulesTab());
            _tabs.SelectedIndex = 1;
        }

        private void DeleteSchedule(int id)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM Schedules WHERE Id = $id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            catch { }
            _scheduleRows.Clear();
            _tabs.TabPages.RemoveAt(1);
            _tabs.TabPages.Insert(1, BuildSchedulesTab());
            _tabs.SelectedIndex = 1;
        }

        // ── Tab 3: Blocked sites ─────────────────────────────────────────────────────────────

        private ListBox _sitesList = new();
        private TextBox _newSite = new();

        private TabPage BuildSitesTab()
        {
            var page = new TabPage("Blocked sites");
            page.BackColor = GuardianTheme.SurfaceDark;

            var label = new Label
            {
                Text = "Domains blocked in the hosts file. Adult sites are auto-learned here when detected.",
                Location = new Point(16, 12), Size = new Size(800, 24),
                Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary,
                BackColor = Color.Transparent
            };
            page.Controls.Add(label);

            _sitesList = new ListBox
            {
                Location = new Point(16, 44),
                Size = new Size(560, 400),
                BackColor = GuardianTheme.SurfaceInput,
                ForeColor = GuardianTheme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false,
                Font = new Font("Consolas", 10)
            };
            page.Controls.Add(_sitesList);

            _newSite = new TextBox
            {
                Location = new Point(16, 456),
                Width = 320,
                Font = GuardianTheme.Body,
                BackColor = GuardianTheme.SurfaceInput,
                ForeColor = GuardianTheme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            page.Controls.Add(_newSite);

            var add = GuardianTheme.CreatePrimaryButton("Block site", 120);
            add.Location = new Point(344, 452);
            add.Click += (_, _) =>
            {
                var domain = _newSite.Text.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(domain)) return;

                // Report the real outcome: a saved-but-unenforced block is not a block.
                if (!HostsFileBlocker.AddDomain(domain, out var error))
                {
                    MessageBox.Show(this, error ?? "GuardianLink could not block that website.",
                        "GuardianLink - Website blocking", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _newSite.Clear();
                RefreshSitesList();
            };
            page.Controls.Add(add);

            var remove = GuardianTheme.CreateGhostButton("Unblock selected", 150);
            remove.Location = new Point(478, 452);
            remove.Click += (_, _) =>
            {
                if (_sitesList.SelectedItem is not string domain) return;

                // The list is rebuilt from the stored policy, which is only changed when the
                // hosts file was actually updated - so a failure here leaves the entry visible
                // instead of pretending the site was unblocked.
                if (!HostsFileBlocker.RemoveDomain(domain, out var error))
                {
                    MessageBox.Show(this, error ?? "GuardianLink could not unblock that website.",
                        "GuardianLink - Website blocking", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                RefreshSitesList();
            };
            page.Controls.Add(remove);

            RefreshSitesList();
            return page;
        }

        private void RefreshSitesList()
        {
            _sitesList.Items.Clear();
            foreach (var domain in HostsFileBlocker.GetBlockedDomains().OrderBy(d => d))
                _sitesList.Items.Add(domain);
        }

        // ── Tab 4: Content words ─────────────────────────────────────────────────────────────

        private ListBox _wordsList = new();
        private TextBox _newWord = new();
        private ComboBox _wordCategory = new();

        private TabPage BuildWordsTab()
        {
            var page = new TabPage("Content words");
            page.BackColor = GuardianTheme.SurfaceDark;

            var label = new Label
            {
                Text = "Words the local moderator flags. Adult = porn/mature (locks computer + 2h game ban).",
                Location = new Point(16, 12), Size = new Size(800, 24),
                Font = GuardianTheme.BodySmall, ForeColor = GuardianTheme.TextSecondary,
                BackColor = Color.Transparent
            };
            page.Controls.Add(label);

            _wordsList = new ListBox
            {
                Location = new Point(16, 44),
                Size = new Size(560, 400),
                BackColor = GuardianTheme.SurfaceInput,
                ForeColor = GuardianTheme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false,
                Font = new Font("Consolas", 10)
            };
            page.Controls.Add(_wordsList);

            _newWord = new TextBox
            {
                Location = new Point(16, 456),
                Width = 220,
                Font = GuardianTheme.Body,
                BackColor = GuardianTheme.SurfaceInput,
                ForeColor = GuardianTheme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            page.Controls.Add(_newWord);

            _wordCategory = new ComboBox
            {
                Location = new Point(244, 456),
                Width = 120,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = GuardianTheme.SurfaceInput,
                ForeColor = GuardianTheme.TextPrimary
            };
            _wordCategory.Items.AddRange(new object[] { "Adult", "Profanity", "Threats", "Violence", "Drugs", "Harassment", "Bullying", "Weapons" });
            _wordCategory.SelectedIndex = 0;
            page.Controls.Add(_wordCategory);

            var add = GuardianTheme.CreatePrimaryButton("Add word", 100);
            add.Location = new Point(372, 452);
            add.Click += (_, _) =>
            {
                var term = _newWord.Text.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(term)) return;
                ProfanityEngine.AddTerm(term, _wordCategory.SelectedItem?.ToString() ?? "Adult",
                    _wordCategory.SelectedItem?.ToString() == "Adult" ? ContentSeverity.Critical : ContentSeverity.Serious);
                _newWord.Clear();
                RefreshWordsList();
            };
            page.Controls.Add(add);

            var remove = GuardianTheme.CreateGhostButton("Remove selected", 150);
            remove.Location = new Point(484, 452);
            remove.Click += (_, _) =>
            {
                if (_wordsList.SelectedItem is not WordItem item) return;
                ProfanityEngine.RemoveTerm(item.Id);
                RefreshWordsList();
            };
            page.Controls.Add(remove);

            RefreshWordsList();
            return page;
        }

        private record WordItem(int Id, string Term, string Category, string Severity)
        {
            public override string ToString() => $"[{Category,-10}] {Term}  ({Severity})";
        }

        private void RefreshWordsList()
        {
            _wordsList.Items.Clear();
            foreach (var (id, term, category, severity) in ProfanityEngine.GetTerms())
                _wordsList.Items.Add(new WordItem(id, term, category, severity));
        }
    }
}
