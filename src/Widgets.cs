// 크롬(라이트 테마)과 비슷한 화면 부품: 탭 줄, 둥근 버튼, 둥근 주소창

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

namespace YDBrowser
{
    static class Ui
    {
        public static readonly float Scale = GetScale();
        public static readonly Font Font = new Font("Malgun Gothic", 9f);
        public static Color Sub { get { return T("#5f6368"); } }   // 설명 글

        public static bool Dark;   // 어두운 화면 (MainForm.ApplyTheme 이 정한다)
        static readonly Dictionary<string, string> DarkOf = new Dictionary<string, string>
        {
            { "#ffffff", "#35363a" }, { "#202124", "#e8eaed" }, { "#5f6368", "#bdc1c6" }, { "#dadce0", "#5f6368" }, { "#dee1e6", "#202124" }, { "#eceff3", "#2b2c30" },
            { "#cfd2d7", "#5f6368" }, { "#e8eaed", "#4a4b50" }, { "#f1f3f4", "#202124" }, { "#c4c7cc", "#6b6f74" }, { "#3c4043", "#e8eaed" }, { "#9aa0a6", "#80868b" },
            { "#2c3e50", "#bdc1c6" }, { "#1a73e8", "#8ab4f8" },
        };

        // 밝은 화면의 색을 받아 지금 화면에 맞는 색을 준다
        public static Color T(string light)
        {
            string dark;
            return Hex(Dark && DarkOf.TryGetValue(light, out dark) ? dark : light);
        }

        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] public static extern int SetWindowTheme(IntPtr h, string app, string ids);

        // 대화 상자 안의 입력칸·목록·단추를 어둡게 (글자색과 바탕은 창에서 물려받는다)
        public static void Darken(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                var b = c as Button;
                var combo = c as ComboBox;
                if (b != null)
                {
                    b.FlatStyle = FlatStyle.Flat;
                    b.BackColor = T("#e8eaed");
                    b.FlatAppearance.BorderColor = T("#c4c7cc");
                }
                if (combo != null) combo.FlatStyle = FlatStyle.Flat;
                if (c is TextBox) ((TextBox)c).BorderStyle = BorderStyle.FixedSingle;
                if (combo != null || c is TextBox || c is ListBox)
                {
                    c.BackColor = T("#f1f3f4");
                    c.ForeColor = T("#202124");
                    SetWindowTheme(c.Handle, "DarkMode_Explorer", null);   // 스크롤 막대. 예전 Windows 에서는 밝은 채로 남는다
                }
                if (c is Panel && ((Panel)c).AutoScroll) SetWindowTheme(c.Handle, "DarkMode_Explorer", null);
                Darken(c);
            }
        }

        static float GetScale()
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
        }

        public static int S(int px) { return (int)Math.Round(px * Scale); }

        // 풍선 도움말도 별도 창이라 캡처 방지를 따로 적용한다 (탭 제목·북마크 주소가 보이므로)
        public static ToolTip NewTip()
        {
            var t = new ToolTip();
            t.Popup += (s, e) => Native.ProtectWindow((IntPtr)TipHandle.GetValue(t, null));
            return t;
        }
        static readonly PropertyInfo TipHandle = typeof(ToolTip).GetProperty("Handle", BindingFlags.Instance | BindingFlags.NonPublic);   // 공개된 방법이 없음

        public static Color Hex(string h) { return ColorTranslator.FromHtml(h); }

        public static GraphicsPath Round(Rectangle r, int radius, bool topOnly = false)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            if (topOnly)
            {
                p.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
            }
            else
            {
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            }
            p.CloseFigure();
            return p;
        }
    }

    // 어두운 화면의 메뉴
    class DarkMenu : ToolStripProfessionalRenderer
    {
        public DarkMenu() : base(new Colors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item.Enabled) base.OnRenderItemText(e);
            else TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, Ui.T("#9aa0a6"), e.TextFormat);   // 원래는 시스템의 회색이라 어두운 바탕에서 안 읽힌다
        }

        class Colors : ProfessionalColorTable
        {
            static readonly Color Back = Ui.Hex("#35363a"), Hot = Ui.Hex("#4a4b50"), Edge = Ui.Hex("#5f6368"), Check = Ui.Hex("#8ab4f8");
            public override Color ToolStripDropDownBackground { get { return Back; } }
            public override Color ImageMarginGradientBegin { get { return Back; } }
            public override Color ImageMarginGradientMiddle { get { return Back; } }
            public override Color ImageMarginGradientEnd { get { return Back; } }
            public override Color MenuBorder { get { return Edge; } }
            public override Color MenuItemBorder { get { return Hot; } }
            public override Color MenuItemSelected { get { return Hot; } }
            public override Color MenuItemSelectedGradientBegin { get { return Hot; } }
            public override Color MenuItemSelectedGradientEnd { get { return Hot; } }
            public override Color SeparatorDark { get { return Edge; } }
            public override Color SeparatorLight { get { return Back; } }
            public override Color CheckBackground { get { return Check; } }   // 체크 그림이 검은색이라 밝은 바탕
            public override Color CheckSelectedBackground { get { return Check; } }
            public override Color CheckPressedBackground { get { return Check; } }
            public override Color ButtonSelectedBorder { get { return Check; } }
        }
    }

    // 글자 하나짜리 둥근 버튼 (← → ⟳ ⋮ ☆ 등). Round=false 면 둥근 사각형(북마크바)
    class IconButton : Control
    {
        bool hover, down;
        public bool Round = true;
        public string Fore = "#5f6368";   // 밝은 화면의 색
        readonly ToolTip tip = Ui.NewTip();

        public IconButton(string text, string tooltip, int size, float fontPt)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Text = text;
            Font = new Font("Segoe UI Symbol", fontPt);
            Size = new Size(Ui.S(size), Ui.S(size));
            BackColor = Color.Transparent;
            Cursor = Cursors.Default;
            Tip = tooltip;
        }

        public string Tip { set { tip.SetToolTip(this, value); } }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = e.Button == MouseButtons.Left; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (Enabled && (hover || down))
                using (var b = new SolidBrush(Ui.T(down ? "#dadce0" : "#e8eaed")))
                {
                    if (Round) g.FillEllipse(b, r);
                    else using (var p = Ui.Round(r, Ui.S(4))) g.FillPath(b, p);
                }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Ui.T(Enabled ? Fore : "#c4c7cc"),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    // 새 탭 화면의 큰 단추: 색 동그라미 안의 첫 글자와 이름
    class Tile : Button
    {
        static readonly string[] Marks = { "#1967d2", "#b3261e", "#137333", "#8430ce", "#a8480a", "#00696e" };   // 흰 글자가 잘 읽히는 색
        readonly string sign;
        readonly Color mark;
        readonly Bitmap icon;
        bool hover;
        public Dictionary<string, object> Item;   // 내 바로가기 단추면 그 항목 (끌어 옮길 때 놓은 자리)

        public Tile(string title, string url, Bitmap icon)
        {
            this.icon = icon;
            bool add = url == "";
            Text = title;
            UseMnemonic = false;
            sign = add ? "+" : title == "" ? "?" : System.Globalization.StringInfo.GetNextTextElement(title).ToUpperInvariant();
            mark = add ? Ui.Hex("#5f6368") : Ui.Hex(Marks[Core.HostOf(url).Sum(c => c) % Marks.Length]);
            Size = new Size(Ui.S(124), Ui.S(108));
            Margin = new Padding(Ui.S(6));
            Font = Ui.Font;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void Dispose(bool disposing)
        {
            if (disposing && icon != null) icon.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int s = Ui.S(48), edge = Ui.S(2);
            var dot = new Rectangle((Width - s) / 2, Ui.S(16), s, s);
            using (var p = Ui.Round(new Rectangle(edge, edge, Width - edge * 2 - 1, Height - edge * 2 - 1), Ui.S(10)))
            {
                using (var b = new SolidBrush(Ui.T(hover ? "#e8eaed" : "#f1f3f4"))) g.FillPath(b, p);
                if (Focused) using (var pen = new Pen(Ui.T("#1a73e8"), edge)) g.DrawPath(pen, p);
            }
            using (var b = new SolidBrush(icon == null ? mark : Color.White)) g.FillEllipse(b, dot);   // 어두운 화면에서도 아이콘이 보이게 흰 바탕
            if (icon != null)
            {
                int side = Ui.S(28);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(icon, new Rectangle(dot.X + (s - side) / 2, dot.Y + (s - side) / 2, side, side));
            }
            else using (var f = new Font("Malgun Gothic", 16f, FontStyle.Bold))
                TextRenderer.DrawText(g, sign, f, dot, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(Ui.S(6), dot.Bottom + Ui.S(6), Width - Ui.S(12), Height - dot.Bottom - Ui.S(10)), Ui.T("#202124"),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    // 새 탭 화면: 단추를 한 줄에 여섯 개까지 가운데에 놓는다. 내용은 MainForm.FillStart 가 채운다
    class StartPage : FlowLayoutPanel
    {
        public readonly ToolTip Tip = Ui.NewTip();

        public StartPage() { AutoScroll = true; }

        protected override void OnLayout(LayoutEventArgs e)
        {
            int room = Width - SystemInformation.VerticalScrollBarWidth;   // 세로 막대가 나타나도 줄이 바뀌지 않게 늘 비워 둔다
            int w = Ui.S(124) + Ui.S(6) * 2, cols = Math.Max(1, Math.Min(6, room / w)), side = Math.Max(0, (room - cols * w) / 2);
            var pad = new Padding(side, Ui.S(28), side, Ui.S(12));
            if (Padding != pad) Padding = pad;
            foreach (var l in Controls.OfType<Label>()) l.MinimumSize = l.MaximumSize = new Size(cols * w - l.Margin.Horizontal, 0);   // 한 줄을 다 차지한다
            base.OnLayout(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Tip.Dispose();
            base.Dispose(disposing);
        }
    }

    // 크롬처럼 주소 줄 '위'에 놓이는 탭 줄. 그리기와 마우스 처리만 하고, 탭 목록은 창이 관리한다.
    class TabStrip : Control
    {
        public List<Tab> Tabs;
        public int Current = -1;
        int hover = -1, dragFrom = -1;
        bool hoverClose, hoverNew;
        readonly ToolTip tip = Ui.NewTip();
        string tipText = "";
        public event Action<int> Selected, CloseRequested;
        public event Action<int, int> Moved;
        public event Action NewRequested;
        public event Action<int, Point> MenuRequested;

        public TabStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Height = Ui.S(40);
            Font = Ui.Font;
        }

        // 고정 탭은 늘 맨 앞에 있고, 아이콘만 보이게 좁다
        public Rectangle TabRect(int i)
        {
            int p = Tabs.Count(t => t.Pinned), small = Ui.S(44);
            int w = Math.Max(small, Math.Min(Ui.S(220), (Width - Ui.S(16) - Ui.S(40) - p * small) / Math.Max(1, Tabs.Count - p)));
            return new Rectangle(Ui.S(8) + Math.Min(i, p) * small + Math.Max(0, i - p) * w, Ui.S(6), (i < p ? small : w) - Ui.S(2), Height - Ui.S(6));
        }

        Rectangle CloseRect(int i)
        {
            var r = TabRect(i);
            int s = Ui.S(18);
            return new Rectangle(r.Right - Ui.S(8) - s, r.Top + (r.Height - s) / 2, s, s);
        }

        Rectangle NewRect()
        {
            int x = Tabs.Count == 0 ? Ui.S(8) : TabRect(Tabs.Count - 1).Right + Ui.S(4);
            int s = Ui.S(28);
            return new Rectangle(x, Ui.S(6) + (Height - Ui.S(6) - s) / 2, s, s);
        }

        int HitTab(Point p)
        {
            for (int i = 0; i < Tabs.Count; i++) if (TabRect(i).Contains(p)) return i;
            return -1;
        }

        static string Sound(Tab t) { return t.Muted ? "🔇 " : t.Playing ? "🔊 " : ""; }

        bool ShowClose(int i) { return !Tabs[i].Pinned && (i == Current || i == hover || TabRect(i).Width >= Ui.S(90)); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Ui.T("#dee1e6"));
            for (int i = 0; i < Tabs.Count; i++)
            {
                var r = TabRect(i);
                var t = Tabs[i];
                bool dark = t.Private, shown = i == Current || (t.Mate != null && Tabs.IndexOf(t.Mate) == Current);   // 시크릿 탭은 어두운 색, 화면 분할의 옆 탭도 지금 탭처럼
                if (shown || i == hover || dark)
                    using (var b = new SolidBrush(!dark ? Ui.T(shown ? "#ffffff" : "#eceff3") : Ui.Dark ? Ui.Hex(shown ? "#6a4fa3" : i == hover ? "#5a4a80" : "#4a3f66") : Ui.Hex(shown ? "#3c4043" : i == hover ? "#6b6f74" : "#80868b")))
                    using (var p = Ui.Round(r, Ui.S(9), true)) g.FillPath(b, p);
                int x = r.X + Ui.S(10);
                if (t.Icon != null && (t.Pinned || r.Width >= Ui.S(60)))
                {
                    int s = Ui.S(16);
                    if (t.Pinned) x = r.X + (r.Width - s) / 2;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(t.Icon, new Rectangle(x, r.Top + (r.Height - s) / 2, s, s));
                    if (t.Pinned) using (var f = new Font("Segoe UI Symbol", 7f))   // 고정 탭은 글자 자리가 없어 아이콘 오른쪽 위에
                        TextRenderer.DrawText(g, Sound(t).Trim(), f, new Point(x + s - Ui.S(3), r.Top + Ui.S(1)), dark ? Color.White : Ui.T("#5f6368"), TextFormatFlags.NoPadding);
                    x += s + Ui.S(6);
                }
                int right = ShowClose(i) ? CloseRect(i).Left - Ui.S(2) : r.Right - Ui.S(6);
                if (!t.Pinned || t.Icon == null) TextRenderer.DrawText(g, Sound(t) + t.Title, Font, new Rectangle(x, r.Top, Math.Max(0, right - x), r.Height),
                    dark ? Color.White : Ui.T(i == Current ? "#202124" : t.Asleep ? "#9aa0a6" : "#5f6368"), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                if (ShowClose(i))
                {
                    var c = CloseRect(i);
                    if (i == hover && hoverClose)
                        using (var b = new SolidBrush(Ui.T("#cfd2d7"))) g.FillEllipse(b, c);
                    using (var f = new Font("Segoe UI Symbol", 7f))
                        TextRenderer.DrawText(g, "✕", f, c, dark && !(i == hover && hoverClose) ? Color.White : Ui.T("#5f6368"), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
            }
            var n = NewRect();
            if (hoverNew) using (var b = new SolidBrush(Ui.T("#cfd2d7"))) g.FillEllipse(b, n);
            using (var f = new Font("Segoe UI", 13f))
                TextRenderer.DrawText(g, "+", f, n, Ui.T("#5f6368"), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = HitTab(e.Location);
            bool hc = h >= 0 && ShowClose(h) && CloseRect(h).Contains(e.Location), hn = NewRect().Contains(e.Location);
            if (dragFrom >= 0 && e.Button == MouseButtons.Left && h >= 0 && h != dragFrom && dragFrom < Tabs.Count && Tabs[h].Pinned == Tabs[dragFrom].Pinned)
            {
                var m = Moved;   // 끌어서 순서 바꾸기 (고정 탭은 고정 탭끼리만)
                if (m != null) m(dragFrom, h);
                dragFrom = h;
            }
            if (h != hover || hc != hoverClose || hn != hoverNew)
            {
                hover = h; hoverClose = hc; hoverNew = hn;
                Invalidate();
            }
            string t = h >= 0 ? (hc ? "탭 닫기 (Ctrl+W)" : Tabs[h].Title + (Tabs[h].Private ? " (시크릿)" : "") + (Tabs[h].Muted ? " (음소거)" : Tabs[h].Playing ? " (소리 남)" : "") + (Tabs[h].Asleep ? " (재움)" : "")) : hn ? "새 탭 (Ctrl+T)" : "";
            if (t != tipText) { tipText = t; tip.SetToolTip(this, t); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = -1; hoverClose = hoverNew = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            int h = HitTab(e.Location);
            if (e.Button == MouseButtons.Left && h >= 0 && !(ShowClose(h) && CloseRect(h).Contains(e.Location)))
            {
                dragFrom = h;
                var s = Selected;
                if (s != null) s(h);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            dragFrom = -1;
            int h = HitTab(e.Location);
            if (e.Button == MouseButtons.Left)
            {
                if (h >= 0 && ShowClose(h) && CloseRect(h).Contains(e.Location)) { var c = CloseRequested; if (c != null) c(h); }
                else if (h < 0 && NewRect().Contains(e.Location)) { var n = NewRequested; if (n != null) n(); }
            }
            else if (e.Button == MouseButtons.Middle && h >= 0) { var c = CloseRequested; if (c != null) c(h); }   // 가운데 버튼으로 탭 닫기
            else if (e.Button == MouseButtons.Right && h >= 0) { var m = MenuRequested; if (m != null) m(h, PointToScreen(e.Location)); }
            base.OnMouseUp(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && HitTab(e.Location) < 0 && !NewRect().Contains(e.Location))
            {
                var n = NewRequested;   // 빈 곳을 두 번 누르면 새 탭 (크롬과 같음)
                if (n != null) n();
            }
            base.OnMouseDoubleClick(e);
        }
    }

    // 둥근 주소창: [연결 상태] [주소 입력] [북마크 별]. 포커스가 있으면 흰 바탕 + 파란 테두리
    class Omnibox : Control
    {
        public readonly TextBox Box;
        public readonly Label Sec;
        public readonly IconButton Star;
        readonly ToolTip tip = Ui.NewTip();
        bool focused;

        public Omnibox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = Ui.S(38);
            Sec = new Label { AutoSize = true, Font = new Font("Segoe UI Emoji", 10f), BackColor = Color.Transparent };
            Box = new TextBox { BorderStyle = BorderStyle.None, Font = new Font("Malgun Gothic", 10.5f) };
            Star = new IconButton("☆", "이 페이지를 북마크 (Ctrl+D)", 28, 12f);
            Controls.AddRange(new Control[] { Sec, Box, Star });
            Box.GotFocus += (s, e) => { focused = true; Restyle(); };
            Box.LostFocus += (s, e) => { focused = false; Restyle(); };
            Restyle();
        }

        public void SetSecurity(string icon, string tooltip)
        {
            Sec.Text = icon;
            tip.SetToolTip(Sec, tooltip);
            PerformLayout();
        }

        public void Restyle()
        {
            BackColor = Ui.T("#ffffff");
            Box.BackColor = Ui.T(focused ? "#ffffff" : "#f1f3f4");
            Box.ForeColor = Sec.ForeColor = Ui.T("#202124");
            Invalidate();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            if (Star == null) return;   // 생성자에서 Height 를 정할 때는 아직 부품이 없다
            int x = Ui.S(12);
            Sec.Location = new Point(x, (Height - Sec.Height) / 2);
            if (Sec.Text != "") x += Sec.Width + Ui.S(2);
            Star.Location = new Point(Width - Star.Width - Ui.S(6), (Height - Star.Height) / 2);
            Box.SetBounds(x, (Height - Box.Height) / 2, Math.Max(10, Star.Left - x - Ui.S(4)), Box.Height);
            base.OnLayout(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            var r = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var p = Ui.Round(r, r.Height / 2))
            {
                using (var b = new SolidBrush(Box.BackColor)) g.FillPath(b, p);
                if (focused) using (var pen = new Pen(Ui.T("#1a73e8"), Ui.S(2))) g.DrawPath(pen, p);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Box.Focus();
            base.OnMouseDown(e);
        }
    }
}
