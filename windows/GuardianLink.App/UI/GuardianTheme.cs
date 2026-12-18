using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace GuardianLink.App.UI
{
    public static class GuardianTheme
    {
        // ─── Core Surfaces ───
        public static readonly Color SurfaceDark = Color.FromArgb(15, 17, 35);
        public static readonly Color SurfaceCard = Color.FromArgb(26, 29, 53);
        public static readonly Color SurfaceElevated = Color.FromArgb(35, 39, 72);
        public static readonly Color SurfaceInput = Color.FromArgb(42, 46, 82);
        public static readonly Color SurfaceHighlight = Color.FromArgb(48, 54, 98);
        public static readonly Color ShadowDeep = Color.FromArgb(90, 0, 0, 20);
        public static readonly Color OverlayScrim = Color.FromArgb(160, 15, 17, 35);

        // Brand
        public static readonly Color Primary = Color.FromArgb(91, 111, 230);
        public static readonly Color PrimaryDark = Color.FromArgb(61, 79, 194);
        public static readonly Color PrimaryLight = Color.FromArgb(139, 154, 255);
        public static readonly Color PrimaryGlow = Color.FromArgb(40, 91, 111, 230);
        public static readonly Color Accent = Color.FromArgb(0, 214, 143);
        public static readonly Color AccentDark = Color.FromArgb(0, 179, 119);
        public static readonly Color AccentGlow = Color.FromArgb(32, 0, 214, 143);

        // Text
        public static readonly Color TextPrimary = Color.FromArgb(240, 242, 255);
        public static readonly Color TextSecondary = Color.FromArgb(155, 163, 199);
        public static readonly Color TextHint = Color.FromArgb(140, 148, 185);
        public static readonly Color TextOnGradient = Color.White;

        // Status
        public static readonly Color StatusOnline = Color.FromArgb(0, 214, 143);
        public static readonly Color StatusOffline = Color.FromArgb(255, 107, 107);
        public static readonly Color StatusWarning = Color.FromArgb(255, 190, 79);
        public static readonly Color StatusRestricted = Color.FromArgb(255, 123, 84);
        public static readonly Color SuccessGlow = Color.FromArgb(28, 0, 214, 143);
        public static readonly Color WarningAmber = Color.FromArgb(255, 190, 79);
        public static readonly Color DangerSoft = Color.FromArgb(255, 107, 107);

        public static readonly Color Divider = Color.FromArgb(42, 46, 82);
        public static readonly Color DividerSoft = Color.FromArgb(30, 42, 46, 82);
        public static readonly Color ButtonDanger = Color.FromArgb(255, 107, 107);

        // ─── Gradients ───
        public static readonly Color GradientStart = Color.FromArgb(91, 111, 230);
        public static readonly Color GradientMid = Color.FromArgb(123, 95, 224);
        public static readonly Color GradientEnd = Color.FromArgb(139, 92, 246);

        // ─── Fonts ───
        public static readonly Font HeadingXLarge = new("Segoe UI", 22, FontStyle.Bold);
        public static readonly Font HeadingLarge = new("Segoe UI", 20, FontStyle.Bold);
        public static readonly Font HeadingMedium = new("Segoe UI", 16, FontStyle.Bold);
        public static readonly Font HeadingSmall = new("Segoe UI", 13, FontStyle.Bold);
        public static readonly Font BodyLarge = new("Segoe UI", 12);
        public static readonly Font Body = new("Segoe UI", 10);
        public static readonly Font BodySmall = new("Segoe UI", 9);
        public static readonly Font Caption = new("Segoe UI", 8);
        public static readonly Font CaptionBold = new("Segoe UI", 8, FontStyle.Bold);
        public static readonly Font ButtonFont = new("Segoe UI Semibold", 10);
        public static readonly Font ButtonFontLarge = new("Segoe UI Semibold", 11);
        public static readonly Font MonoSmall = new("Consolas", 8);

        // ─── Sizes ───
        public const int CornerRadius = 14;
        public const int CardCornerRadius = 20;
        public const int HeroCornerRadius = 24;
        public const int ButtonHeight = 44;
        public const int ButtonHeightLarge = 52;
        public const int InputHeight = 44;
        public const int CardPadding = 24;
        public const int PagePadding = 24;

        // ─── Form Helper ───
        // ─── Graphics & Rendering Helpers ───
        public static void ConfigureHighQualityGraphics(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        }

        public static void EnableDoubleBuffering(Control ctrl)
        {
            try
            {
                typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    ?.SetValue(ctrl, true, null);
            }
            catch { }

            foreach (Control child in ctrl.Controls)
            {
                EnableDoubleBuffering(child);
            }
        }

        public static void ApplyToForm(Form form)
        {
            form.BackColor = SurfaceDark;
            form.ForeColor = TextPrimary;
            form.Font = Body;
            EnableDoubleBuffering(form);
        }

        // ─── Card Panels (Anti-Aliased Owner Draw) ───
        public static Panel CreateCardPanel(int cornerRadius = CardCornerRadius)
        {
            return new ModernCardPanel { CornerRadius = cornerRadius, BackColor = SurfaceCard };
        }

        public static Panel CreateGradientCard(int cornerRadius = CardCornerRadius)
        {
            return new ModernCardPanel
            {
                CornerRadius = cornerRadius,
                IsGradient = true,
                GradientStartColor = GradientStart,
                GradientEndColor = GradientEnd
            };
        }

        // ─── Buttons ───
        public static Button CreatePrimaryButton(string text, int width = 260, int height = ButtonHeight)
        {
            return new ModernButton
            {
                Text = text, Width = width, Height = height,
                NormalBackColor = Primary, HoverBackColor = PrimaryDark, PressedBackColor = Color.FromArgb(45, 60, 160),
                NormalForeColor = TextOnGradient, CornerRadius = CornerRadius, Font = ButtonFont
            };
        }

        public static Button CreateAccentButton(string text, int width = 260)
        {
            return new ModernButton
            {
                Text = text, Width = width, Height = ButtonHeight,
                NormalBackColor = Accent, HoverBackColor = AccentDark, PressedBackColor = Color.FromArgb(0, 150, 100),
                NormalForeColor = Color.White, CornerRadius = CornerRadius, Font = ButtonFont
            };
        }

        public static Button CreateSurfaceButton(string text, int width = 200)
        {
            return new ModernButton
            {
                Text = text, Width = width, Height = ButtonHeight,
                NormalBackColor = SurfaceElevated, HoverBackColor = SurfaceHighlight, PressedBackColor = Color.FromArgb(28, 31, 58),
                NormalForeColor = TextPrimary, CornerRadius = CornerRadius, Font = ButtonFont, BorderColor = DividerSoft
            };
        }

        public static Button CreateGhostButton(string text, int width = 200)
        {
            return new ModernButton
            {
                Text = text, Width = width, Height = ButtonHeight,
                NormalBackColor = Color.Transparent, HoverBackColor = PrimaryGlow, PressedBackColor = Color.FromArgb(60, 91, 111, 230),
                NormalForeColor = PrimaryLight, CornerRadius = CornerRadius, Font = ButtonFont, BorderColor = Primary
            };
        }

        public static Button CreateDangerButton(string text, int width = 200)
        {
            return new ModernButton
            {
                Text = text, Width = width, Height = ButtonHeight,
                NormalBackColor = ButtonDanger, HoverBackColor = Color.FromArgb(220, 80, 80), PressedBackColor = Color.FromArgb(180, 60, 60),
                NormalForeColor = Color.White, CornerRadius = CornerRadius, Font = ButtonFont
            };
        }

        // ─── Inputs & Labels ───
        public static TextBox CreateInput(int width = 300, bool isPassword = false)
        {
            return new TextBox
            {
                Width = width, Height = InputHeight,
                BackColor = SurfaceInput, ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle, Font = BodyLarge,
                PasswordChar = isPassword ? '•' : '\0'
            };
        }

        public static Label CreateSectionHeader(string text)
        {
            return new Label
            {
                Text = text.ToUpperInvariant(), AutoSize = true,
                Font = new Font("Segoe UI Semibold", 9), ForeColor = TextSecondary,
                Margin = new Padding(0, 16, 0, 8)
            };
        }

        public static Label CreateHeading(string text, Font? font = null)
        {
            return new Label
            {
                Text = text, AutoSize = true, Font = font ?? HeadingLarge,
                ForeColor = TextPrimary, Margin = new Padding(0, 8, 0, 4)
            };
        }

        public static Label CreateBody(string text, Color? color = null)
        {
            return new Label
            {
                Text = text, AutoSize = true, Font = Body,
                ForeColor = color ?? TextSecondary, Margin = new Padding(0, 4, 0, 4)
            };
        }

        public static Label CreateBadge(string text, Color bg, Color fg)
        {
            var lbl = new Label
            {
                Text = "  " + text + "  ", AutoSize = true,
                Font = CaptionBold, ForeColor = fg, BackColor = bg,
                Padding = new Padding(8, 4, 8, 4), Margin = new Padding(0, 0, 0, 0)
            };
            AddRoundedRegion(lbl, 8);
            return lbl;
        }

        public static Panel CreateDivider(int width = 400)
        {
            return new Panel { Width = width, Height = 1, BackColor = Divider, Margin = new Padding(0, 12, 0, 12) };
        }

        // ─── Graphics Helpers ───
        public static void PaintGradientBackground(object? sender, PaintEventArgs e, Color startColor, Color endColor, int radius = CardCornerRadius)
        {
            if (sender is not Control ctrl) return;
            var rect = new Rectangle(0, 0, ctrl.Width, ctrl.Height);
            using var path = RoundedRect(rect, radius);
            using var brush = new LinearGradientBrush(rect, startColor, endColor, 135f);
            ConfigureHighQualityGraphics(e.Graphics);
            e.Graphics.FillPath(brush, path);
        }

        public static void AddRoundedRegion(Control ctrl, int radius)
        {
            ctrl.HandleCreated += (_, _) =>
            {
                if (ctrl.Width <= 0 || ctrl.Height <= 0) return;
                using var path = RoundedRect(new Rectangle(0, 0, ctrl.Width, ctrl.Height), radius);
                ctrl.Region = new Region(path);
            };
            ctrl.SizeChanged += (_, _) =>
            {
                if (ctrl.Width <= 0 || ctrl.Height <= 0) return;
                using var path = RoundedRect(new Rectangle(0, 0, ctrl.Width, ctrl.Height), radius);
                ctrl.Region = new Region(path);
            };
        }

        public static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            if (bounds.Width <= 0 || bounds.Height <= 0) return path;
            if (d <= 0)
            {
                path.AddRectangle(bounds);
                return path;
            }
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    // ─── Modern Anti-Aliased Card Panel Control ───
    public class ModernCardPanel : Panel
    {
        public int CornerRadius { get; set; } = GuardianTheme.CardCornerRadius;
        public bool IsGradient { get; set; } = false;
        public Color GradientStartColor { get; set; } = GuardianTheme.GradientStart;
        public Color GradientEndColor { get; set; } = GuardianTheme.GradientEnd;
        public Color BorderColor { get; set; } = GuardianTheme.DividerSoft;
        public int BorderWidth { get; set; } = 1;

        public ModernCardPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = GuardianTheme.SurfaceCard;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            GuardianTheme.ConfigureHighQualityGraphics(e.Graphics);
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (rect.Width <= 0 || rect.Height <= 0) return;

            using var path = GuardianTheme.RoundedRect(rect, CornerRadius);

            if (IsGradient)
            {
                using var brush = new LinearGradientBrush(rect, GradientStartColor, GradientEndColor, 135f);
                e.Graphics.FillPath(brush, path);
            }
            else
            {
                using var brush = new SolidBrush(BackColor);
                e.Graphics.FillPath(brush, path);
            }

            // Glass/border stroke
            if (BorderWidth > 0 && BorderColor != Color.Transparent)
            {
                using var pen = new Pen(BorderColor, BorderWidth);
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    // ─── Modern Anti-Aliased Owner-Drawn Button Control ───
    public class ModernButton : Button
    {
        public int CornerRadius { get; set; } = GuardianTheme.CornerRadius;
        public Color NormalBackColor { get; set; } = GuardianTheme.Primary;
        public Color HoverBackColor { get; set; } = GuardianTheme.PrimaryDark;
        public Color PressedBackColor { get; set; } = Color.FromArgb(45, 60, 160);
        public Color NormalForeColor { get; set; } = GuardianTheme.TextOnGradient;
        public Color BorderColor { get; set; } = Color.Transparent;

        private bool _isHovered;
        private bool _isPressed;

        public ModernButton()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            Font = GuardianTheme.ButtonFont;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _isHovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _isHovered = false;
            _isPressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _isPressed = true;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _isPressed = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            GuardianTheme.ConfigureHighQualityGraphics(e.Graphics);
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (rect.Width <= 0 || rect.Height <= 0) return;

            Color bg = _isPressed ? PressedBackColor : (_isHovered ? HoverBackColor : NormalBackColor);

            // Parent background clear
            if (Parent != null)
            {
                using var pBrush = new SolidBrush(Parent.BackColor);
                e.Graphics.FillRectangle(pBrush, ClientRectangle);
            }

            using var path = GuardianTheme.RoundedRect(rect, CornerRadius);

            if (bg != Color.Transparent)
            {
                using var brush = new SolidBrush(bg);
                e.Graphics.FillPath(brush, path);
            }

            // Draw border stroke if defined or on hover/focus
            Color stroke = BorderColor != Color.Transparent ? BorderColor : (_isHovered ? Color.FromArgb(60, 255, 255, 255) : Color.Transparent);
            if (stroke != Color.Transparent)
            {
                using var pen = new Pen(stroke, 1f);
                e.Graphics.DrawPath(pen, path);
            }

            // Draw text
            TextRenderer.DrawText(
                e.Graphics,
                Text,
                Font,
                rect,
                NormalForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }
}

