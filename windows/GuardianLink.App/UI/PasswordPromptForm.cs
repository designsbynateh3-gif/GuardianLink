using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace GuardianLink.App.UI
{
    public class PasswordPromptForm : Form
    {
        private readonly TextBox _input;
        private readonly Label _errorLabel;
        private readonly bool _numericInputOnly;
        private bool _filteringNumericInput;
        public string EnteredPassword => _input.Text;

        public PasswordPromptForm(string message, bool numericInputOnly = false)
        {
            Text = "GuardianLink — Premium Authorization";
            Width = 460;
            Height = 290;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            GuardianTheme.ApplyToForm(this);
            DoubleBuffered = true;
            _numericInputOnly = numericInputOnly;

            // Header bar
            var header = new Panel { Dock = DockStyle.Top, Height = 56, BackColor = GuardianTheme.SurfaceCard };
            header.Paint += (s, e) =>
            {
                var rect = new Rectangle(0, 0, header.Width, header.Height);
                using var brush = new LinearGradientBrush(rect, Color.FromArgb(35, 39, 72), Color.FromArgb(26, 29, 53), 90f);
                GuardianTheme.ConfigureHighQualityGraphics(e.Graphics);
                e.Graphics.FillRectangle(brush, rect);
            };
            var lockIcon = new Label { Text = "🔒", Font = new Font("Segoe UI", 18), ForeColor = GuardianTheme.PrimaryLight, AutoSize = true, Location = new Point(20, 14), BackColor = Color.Transparent };
            var headerTitle = new Label { Text = "Parent Authorization Required", Font = GuardianTheme.HeadingSmall, ForeColor = GuardianTheme.TextPrimary, AutoSize = true, Location = new Point(52, 12), BackColor = Color.Transparent };
            var headerSub = new Label { Text = "Premium protection — verify to continue", Font = GuardianTheme.Caption, ForeColor = GuardianTheme.TextSecondary, AutoSize = true, Location = new Point(52, 32), BackColor = Color.Transparent };
            header.Controls.Add(lockIcon); header.Controls.Add(headerTitle); header.Controls.Add(headerSub);
            Controls.Add(header);

            var msgLabel = new Label
            {
                Text = message,
                Location = new Point(20, 72),
                Size = new Size(400, 36),
                Font = GuardianTheme.Body,
                ForeColor = GuardianTheme.TextSecondary,
                BackColor = Color.Transparent
            };
            Controls.Add(msgLabel);

            _errorLabel = new Label
            {
                Text = "Incorrect password. Try again.",
                ForeColor = GuardianTheme.StatusOffline,
                Font = GuardianTheme.Caption,
                AutoSize = true,
                Location = new Point(20, 154),
                Visible = false
            };

            _input = new TextBox
            {
                PasswordChar = '•',
                Location = new Point(20, 112),
                Width = 400,
                Height = 36,
                BackColor = GuardianTheme.SurfaceInput,
                ForeColor = GuardianTheme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = GuardianTheme.BodyLarge
            };
            _input.TextChanged += (_, _) =>
            {
                if (_errorLabel != null) _errorLabel.Visible = false;
                if (!_numericInputOnly || _filteringNumericInput) return;

                string digits = FilterNumericInput(_input.Text);
                if (digits == _input.Text) return;
                int caret = Math.Min(_input.SelectionStart, digits.Length);
                _filteringNumericInput = true;
                _input.Text = digits;
                _input.SelectionStart = caret;
                _filteringNumericInput = false;
            };
            if (_numericInputOnly)
            {
                // The lock's global hook blocks keyboard shortcuts too. Remove the mouse context
                // menu as a second path to paste non-digit text into this existing password field.
                _input.ShortcutsEnabled = false;
                _input.ContextMenuStrip = new ContextMenuStrip();
                _input.KeyPress += (_, e) =>
                {
                    if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true;
                };
            }
            Controls.Add(_input);
            Controls.Add(_errorLabel);

            var btnCancel = GuardianTheme.CreateSurfaceButton("Cancel", 120);
            btnCancel.Location = new Point(180, 190);
            btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            var btnOk = GuardianTheme.CreatePrimaryButton("Confirm", 120);
            btnOk.Location = new Point(310, 190);
            btnOk.Click += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(_input.Text))
                {
                    _errorLabel.Text = "Enter your parent password.";
                    _errorLabel.Visible = true;
                    Shake();
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };

            Controls.Add(btnCancel);
            Controls.Add(btnOk);
            AcceptButton = btnOk;
            CancelButton = btnCancel;
            ActiveControl = _input;
        }

        internal static string FilterNumericInput(string value) =>
            new string((value ?? string.Empty).Where(c => c >= '0' && c <= '9').ToArray());

        private void Shake()
        {
            var orig = Location;
            var t = new System.Windows.Forms.Timer { Interval = 18 };
            int tick = 0;
            t.Tick += (_, _) =>
            {
                tick++;
                Location = new Point(orig.X + (tick % 2 == 0 ? 6 : -6), orig.Y);
                if (tick >= 6) { t.Stop(); Location = orig; t.Dispose(); }
            };
            t.Start();
        }

        public void ShowInlineError(string msg)
        {
            _errorLabel.Text = msg;
            _errorLabel.Visible = true;
            Shake();
        }
    }
}
