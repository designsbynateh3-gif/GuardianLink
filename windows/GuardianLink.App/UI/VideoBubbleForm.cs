using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using GuardianLink.App.Network;

namespace GuardianLink.App.UI
{
    public class VideoBubbleForm : Form
    {
        private PictureBox _pictureBox;
        private Label _waitingLabel;
        private System.Windows.Forms.Timer _renderTimer;
        private Point _dragStart;
        private bool _hasFrame;

        public VideoBubbleForm()
        {
            Text = "GuardianLink Video Call";
            Size = new Size(320, 240);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            var wa = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(Cursor.Position);
            Location = new Point(wa.Width - 340, wa.Height - 260);
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.Black;

            _pictureBox = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Black
            };
            Controls.Add(_pictureBox);

            // Shown until the first real frame arrives, so the child sees the call is connecting
            // instead of a black box.
            _waitingLabel = new Label
            {
                Text = "📹  Video call connecting…",
                ForeColor = Color.FromArgb(200, 255, 255, 255),
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 10, FontStyle.Bold),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter
            };
            _pictureBox.Controls.Add(_waitingLabel);

            // Dragging behavior (also on the waiting label so the bubble is draggable before the
            // first frame arrives)
            _pictureBox.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) _dragStart = e.Location; };
            _pictureBox.MouseMove += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    Location = new Point(Left + e.X - _dragStart.X, Top + e.Y - _dragStart.Y);
                }
            };
            _waitingLabel.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) _dragStart = e.Location; };
            _waitingLabel.MouseMove += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    Location = new Point(Left + e.X - _dragStart.X, Top + e.Y - _dragStart.Y);
                }
            };

            // Overlay Close Button
            var btnClose = new Button
            {
                Text = "X",
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(180, 230, 50, 50),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(24, 24),
                Location = new Point(286, 10),
                Cursor = Cursors.Hand
            };
            btnClose.FlatAppearance.BorderSize = 0;
            btnClose.Click += (s, e) => Close();
            _pictureBox.Controls.Add(btnClose);

            _renderTimer = new System.Windows.Forms.Timer { Interval = 60 };
            _renderTimer.Tick += (s, e) => RenderFrame();
            _renderTimer.Start();
        }

        private void RenderFrame()
        {
            try
            {
                byte[]? frameData = VideoRelay.LastReceivedFrame;
                if (frameData != null && frameData.Length > 0)
                {
                    using (var ms = new MemoryStream(frameData))
                    {
                        var img = Image.FromStream(ms);
                        var oldImg = _pictureBox.Image;
                        _pictureBox.Image = img;
                        oldImg?.Dispose();
                        if (!_hasFrame)
                        {
                            _hasFrame = true;
                            _waitingLabel.Visible = false;
                        }
                    }
                }
            }
            catch
            {
                // A corrupt/undecodable frame is skipped; the next one will be tried on the next tick.
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // The call must stay visible above the full-screen lock (parent-initiated calls are
            // allowed to appear over a lock), so re-raise whenever shown.
            TopMost = true;
            BringToFront();
            Activate();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            _renderTimer.Stop();
            _renderTimer.Dispose();
        }
    }
}
