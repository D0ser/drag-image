using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DragImageHelper
{
    internal static class Program
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public uint GradientColor;
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 0x0002;
        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        private const int MAX_MESSAGE_BYTES = 40 * 1024 * 1024;

        private static readonly object WriteLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static Stream StdIn;
        private static Stream StdOut;
        private static ShelfForm Shelf;

        [STAThread]
        private static void Main()
        {
            ServicePointManager.SecurityProtocol =
                SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;

            Json.MaxJsonLength = MAX_MESSAGE_BYTES;
            StdIn = Console.OpenStandardInput();
            StdOut = Console.OpenStandardOutput();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Shelf = new ShelfForm();
            IntPtr ensureHandle = Shelf.Handle;
            if (ensureHandle == IntPtr.Zero)
            {
                return;
            }

            Thread readerThread = new Thread(ReadLoop);
            readerThread.IsBackground = true;
            readerThread.Start();

            Application.Run();
        }

        private static void ReadLoop()
        {
            try
            {
                byte[] lenBuf = new byte[4];
                while (true)
                {
                    if (!ReadExact(StdIn, lenBuf, 0, 4))
                    {
                        break;
                    }

                    int msgLen = BitConverter.ToInt32(lenBuf, 0);
                    if (msgLen <= 0 || msgLen > MAX_MESSAGE_BYTES)
                    {
                        break;
                    }

                    byte[] payloadBuf = new byte[msgLen];
                    if (!ReadExact(StdIn, payloadBuf, 0, msgLen))
                    {
                        break;
                    }

                    string rawJson = Encoding.UTF8.GetString(payloadBuf);
                    HandleMessage(rawJson);
                }
            }
            catch (Exception)
            {
                // Exit cleanly on broken pipe or EOF
            }
            finally
            {
                try
                {
                    if (Shelf != null && !Shelf.IsDisposed && Shelf.IsHandleCreated)
                    {
                        Shelf.BeginInvoke(new MethodInvoker(Application.Exit));
                    }
                    else
                    {
                        Application.Exit();
                    }
                }
                catch (Exception)
                {
                    Application.Exit();
                }
            }
        }

        private static bool ReadExact(Stream stream, byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, offset + totalRead, count - totalRead);
                if (read <= 0)
                {
                    return false;
                }
                totalRead += read;
            }
            return true;
        }

        private static void SendResponse(Dictionary<string, object> payload)
        {
            string json = Json.Serialize(payload);
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            byte[] lenBytes = BitConverter.GetBytes(utf8.Length);

            lock (WriteLock)
            {
                StdOut.Write(lenBytes, 0, 4);
                StdOut.Write(utf8, 0, utf8.Length);
                StdOut.Flush();
            }
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            object val;
            if (dict != null && dict.TryGetValue(key, out val) && val != null)
            {
                return val.ToString();
            }
            return string.Empty;
        }

        private static bool GetBool(Dictionary<string, object> dict, string key, bool defaultVal)
        {
            object val;
            if (dict != null && dict.TryGetValue(key, out val) && val != null)
            {
                if (val is bool)
                {
                    return (bool)val;
                }
                bool parsed;
                if (bool.TryParse(val.ToString(), out parsed))
                {
                    return parsed;
                }
            }
            return defaultVal;
        }

        private static int? GetNullableInt(Dictionary<string, object> dict, string key)
        {
            object val;
            if (dict != null && dict.TryGetValue(key, out val) && val != null)
            {
                int parsed;
                if (int.TryParse(val.ToString(), out parsed))
                {
                    return parsed;
                }
            }
            return null;
        }

        private static void HandleMessage(string rawJson)
        {
            string reqId = string.Empty;
            try
            {
                Dictionary<string, object> msg = Json.Deserialize<Dictionary<string, object>>(rawJson);
                reqId = GetString(msg, "id");
                string msgType = GetString(msg, "type");

                if (msgType == "PING")
                {
                    Dictionary<string, object> pong = new Dictionary<string, object>();
                    pong["ok"] = true;
                    pong["type"] = "PONG";
                    pong["id"] = reqId;
                    pong["version"] = "2.0.0";
                    SendResponse(pong);
                    return;
                }

                if (msgType == "STAGE_FILE")
                {
                    string filename = GetString(msg, "filename");
                    string base64 = GetString(msg, "base64");
                    bool addToShelf = GetBool(msg, "addToShelf", true);
                    bool showShelf = GetBool(msg, "showShelf", false);
                    int? x = GetNullableInt(msg, "x");
                    int? y = GetNullableInt(msg, "y");

                    string stagedPath = StageFileToTemp(filename, Convert.FromBase64String(base64));

                    if (addToShelf || showShelf)
                    {
                        Shelf.BeginInvoke(new MethodInvoker(delegate
                        {
                            if (addToShelf)
                            {
                                Shelf.AddFile(stagedPath);
                            }
                            if (showShelf)
                            {
                                Shelf.ShowShelfAt(x, y);
                            }
                        }));
                    }

                    Dictionary<string, object> staged = new Dictionary<string, object>();
                    staged["ok"] = true;
                    staged["type"] = "STAGED";
                    staged["id"] = reqId;
                    staged["path"] = stagedPath;
                    SendResponse(staged);
                    return;
                }

                if (msgType == "SHOW_SHELF")
                {
                    int? x = GetNullableInt(msg, "x");
                    int? y = GetNullableInt(msg, "y");
                    Shelf.BeginInvoke(new MethodInvoker(delegate
                    {
                        Shelf.ShowShelfAt(x, y);
                    }));
                    Dictionary<string, object> shown = new Dictionary<string, object>();
                    shown["ok"] = true;
                    shown["type"] = "SHELF_SHOWN";
                    shown["id"] = reqId;
                    SendResponse(shown);
                    return;
                }

                if (msgType == "HIDE_SHELF")
                {
                    Shelf.BeginInvoke(new MethodInvoker(delegate
                    {
                        Shelf.Hide();
                    }));
                    Dictionary<string, object> hidden = new Dictionary<string, object>();
                    hidden["ok"] = true;
                    hidden["type"] = "SHELF_HIDDEN";
                    hidden["id"] = reqId;
                    SendResponse(hidden);
                    return;
                }

                if (msgType == "TOGGLE_SHELF")
                {
                    int? x = GetNullableInt(msg, "x");
                    int? y = GetNullableInt(msg, "y");
                    Shelf.BeginInvoke(new MethodInvoker(delegate
                    {
                        if (Shelf.Visible)
                        {
                            Shelf.Hide();
                        }
                        else
                        {
                            Shelf.ShowShelfAt(x, y);
                        }
                    }));
                    Dictionary<string, object> toggled = new Dictionary<string, object>();
                    toggled["ok"] = true;
                    toggled["type"] = "SHELF_TOGGLED";
                    toggled["id"] = reqId;
                    SendResponse(toggled);
                    return;
                }

                if (msgType == "CLEAR_SHELF")
                {
                    Shelf.BeginInvoke(new MethodInvoker(delegate
                    {
                        Shelf.ClearItems();
                    }));
                    Dictionary<string, object> cleared = new Dictionary<string, object>();
                    cleared["ok"] = true;
                    cleared["type"] = "SHELF_CLEARED";
                    cleared["id"] = reqId;
                    SendResponse(cleared);
                    return;
                }

                Dictionary<string, object> unknown = new Dictionary<string, object>();
                unknown["ok"] = false;
                unknown["id"] = reqId;
                unknown["error"] = "unknown_type";
                SendResponse(unknown);
            }
            catch (Exception ex)
            {
                Dictionary<string, object> err = new Dictionary<string, object>();
                err["ok"] = false;
                err["id"] = reqId;
                err["error"] = ex.Message;
                SendResponse(err);
            }
        }

        internal static string StageFileToTemp(string filename, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                throw new ArgumentException("Archivo vacío");
            }

            string rootDir = Path.Combine(Path.GetTempPath(), "DragImage");
            Directory.CreateDirectory(rootDir);
            CleanupOldTempFolders(rootDir);

            string safeName = SanitizeFilename(filename);
            string subDir = Path.Combine(rootDir, Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(subDir);

            string fullPath = Path.Combine(subDir, safeName);
            File.WriteAllBytes(fullPath, bytes);
            return fullPath;
        }

        internal static string SanitizeFilename(string filename)
        {
            string raw = string.IsNullOrEmpty(filename) ? "imagen.png" : filename;
            int lastSlash = raw.LastIndexOfAny(new char[] { '/', '\\' });
            string name = lastSlash >= 0 ? raw.Substring(lastSlash + 1) : raw;
            if (string.IsNullOrEmpty(name))
            {
                name = "imagen.png";
            }
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (ch == invalid[j])
                    {
                        bad = true;
                        break;
                    }
                }
                sb.Append(bad ? '_' : ch);
            }
            string cleaned = sb.ToString().Trim();
            if (string.IsNullOrEmpty(cleaned) || cleaned == "." || cleaned == "..")
            {
                return "imagen.png";
            }
            return cleaned;
        }

        private static void CleanupOldTempFolders(string rootDir)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddMinutes(-60);
                string[] dirs = Directory.GetDirectories(rootDir);
                for (int i = 0; i < dirs.Length; i++)
                {
                    try
                    {
                        DirectoryInfo info = new DirectoryInfo(dirs[i]);
                        if (info.LastWriteTimeUtc < cutoff)
                        {
                            info.Delete(true);
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore locked files
                    }
                }
            }
            catch (Exception)
            {
                // Non-fatal cleanup error
            }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
            if (d <= 0.5f)
            {
                path.AddRectangle(rect);
                return path;
            }
            path.AddArc(rect.X, rect.Y, d, d, 180f, 90f);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270f, 90f);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        private static void DrawDiagonalGlassBorder(Graphics g, GraphicsPath path, RectangleF rect, int alphaStart, int alphaMid, int alphaEnd)
        {
            using (LinearGradientBrush rimBrush = new LinearGradientBrush(
                rect,
                Color.FromArgb(alphaStart, 255, 255, 255),
                Color.FromArgb(alphaEnd, 255, 255, 255),
                45f))
            {
                ColorBlend cb = new ColorBlend(3);
                cb.Positions = new float[] { 0f, 0.48f, 1f };
                cb.Colors = new Color[]
                {
                    Color.FromArgb(alphaStart, 255, 255, 255),
                    Color.FromArgb(alphaMid, 255, 255, 255),
                    Color.FromArgb(alphaEnd, 255, 255, 255)
                };
                rimBrush.InterpolationColors = cb;
                using (Pen rimPen = new Pen(rimBrush, 1f))
                {
                    g.DrawPath(rimPen, path);
                }
            }
        }

        // --- Liquid Glass Custom Controls (GDI+ AntiAliasGridFit over Live Acrylic) ---

        private sealed class GlassPillButton : Control
        {
            private bool _hovered;
            private bool _pressed;

            public bool IsAccent;
            public bool IsDanger;
            public bool IsCircular;

            public GlassPillButton()
            {
                this.SetStyle(
                    ControlStyles.SupportsTransparentBackColor |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer,
                    true
                );
                this.BackColor = Color.Transparent;
                this.Font = new Font("Segoe UI", 8.25f, FontStyle.Bold);
                this.Cursor = Cursors.Hand;
                this.TabStop = false;
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                _hovered = true;
                this.Invalidate();
                base.OnMouseEnter(e);
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                _hovered = false;
                _pressed = false;
                this.Invalidate();
                base.OnMouseLeave(e);
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    _pressed = true;
                    this.Invalidate();
                }
                base.OnMouseDown(e);
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                _pressed = false;
                this.Invalidate();
                base.OnMouseUp(e);
            }

            protected override void OnEnabledChanged(EventArgs e)
            {
                this.Invalidate();
                base.OnEnabledChanged(e);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                RectangleF rect = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
                float radius = IsCircular ? Math.Min(rect.Width, rect.Height) / 2f : Math.Min(rect.Height / 2f, 13f);

                Color topColor;
                Color bottomColor;
                Color textColor;
                int rimStart = 125;
                int rimMid = 28;
                int rimEnd = 68;

                if (!this.Enabled)
                {
                    topColor = Color.FromArgb(20, 255, 255, 255);
                    bottomColor = Color.FromArgb(10, 255, 255, 255);
                    textColor = Color.FromArgb(140, 148, 163, 184);
                    rimStart = 36;
                    rimMid = 12;
                    rimEnd = 22;
                }
                else if (IsDanger)
                {
                    topColor = _pressed
                        ? Color.FromArgb(190, 255, 69, 58)
                        : (_hovered ? Color.FromArgb(155, 255, 69, 58) : Color.FromArgb(38, 255, 255, 255));
                    bottomColor = _hovered ? Color.FromArgb(115, 215, 45, 38) : Color.FromArgb(16, 255, 255, 255);
                    textColor = _hovered ? Color.White : Color.FromArgb(245, 245, 247);
                    if (_hovered)
                    {
                        rimStart = 180;
                        rimMid = 70;
                        rimEnd = 110;
                    }
                }
                else if (IsAccent)
                {
                    // Restrained Apple iOS System Blue (#0A84FF) liquid glass pill
                    topColor = _pressed
                        ? Color.FromArgb(230, 0, 110, 230)
                        : (_hovered ? Color.FromArgb(230, 32, 148, 255) : Color.FromArgb(200, 10, 132, 255));
                    bottomColor = _hovered ? Color.FromArgb(200, 10, 115, 235) : Color.FromArgb(175, 0, 102, 214);
                    textColor = Color.White;
                    rimStart = 195;
                    rimMid = 65;
                    rimEnd = 125;
                }
                else
                {
                    topColor = _pressed
                        ? Color.FromArgb(72, 255, 255, 255)
                        : (_hovered ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(32, 255, 255, 255));
                    bottomColor = _hovered ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(14, 255, 255, 255);
                    textColor = Color.FromArgb(248, 250, 252);
                }

                using (GraphicsPath path = CreateRoundedRect(rect, radius))
                {
                    using (LinearGradientBrush bg = new LinearGradientBrush(rect, topColor, bottomColor, 90f))
                    {
                        g.FillPath(bg, path);
                    }
                    DrawDiagonalGlassBorder(g, path, rect, rimStart, rimMid, rimEnd);
                }

                if (this.Enabled)
                {
                    using (Pen glossPen = new Pen(Color.FromArgb(105, 255, 255, 255), 1f))
                    {
                        g.DrawLine(glossPen, rect.Left + 5f, rect.Top + 1f, rect.Right - 5f, rect.Top + 1f);
                    }
                }

                using (Brush tb = new SolidBrush(textColor))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    RectangleF textRect = new RectangleF(0f, -0.5f, this.Width, this.Height);
                    g.DrawString(this.Text, this.Font, tb, textRect, sf);
                }
            }
        }

        private sealed class GlassHeaderPanel : Panel
        {
            public string CountText = "0";

            public GlassHeaderPanel()
            {
                this.SetStyle(
                    ControlStyles.SupportsTransparentBackColor |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer,
                    true
                );
                this.BackColor = Color.Transparent;
                this.Dock = DockStyle.Top;
                this.Height = 46;
                this.Cursor = Cursors.SizeAll;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // Optical pearl-glass logo tile
                RectangleF iconRect = new RectangleF(13f, 12f, 22f, 22f);
                using (GraphicsPath iconPath = CreateRoundedRect(iconRect, 6.5f))
                {
                    using (LinearGradientBrush iconBg = new LinearGradientBrush(
                        iconRect,
                        Color.FromArgb(225, 45, 155, 255),
                        Color.FromArgb(225, 88, 86, 214),
                        135f))
                    {
                        g.FillPath(iconBg, iconPath);
                    }
                    DrawDiagonalGlassBorder(g, iconPath, iconRect, 185, 50, 110);
                }

                using (Pen glyph = new Pen(Color.White, 1.5f))
                {
                    glyph.StartCap = LineCap.Round;
                    glyph.EndCap = LineCap.Round;
                    g.DrawRectangle(glyph, 18.2f, 17f, 9.2f, 7.6f);
                    g.DrawLine(glyph, 25f, 23.2f, 29.2f, 27.4f);
                }

                // Crisp title
                using (Font titleFont = new Font("Segoe UI", 10f, FontStyle.Bold))
                using (Brush titleBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
                {
                    g.DrawString("DragImage", titleFont, titleBrush, 41f, 13.5f);
                }

                // Count pill badge
                RectangleF pillRect = new RectangleF(121f, 13.5f, 28f, 19f);
                using (GraphicsPath pillPath = CreateRoundedRect(pillRect, 9.5f))
                {
                    using (Brush pillBg = new SolidBrush(Color.FromArgb(34, 255, 255, 255)))
                    {
                        g.FillPath(pillBg, pillPath);
                    }
                    using (Pen pillBorder = new Pen(Color.FromArgb(65, 255, 255, 255), 1f))
                    {
                        g.DrawPath(pillBorder, pillPath);
                    }
                }

                using (Font countFont = new Font("Segoe UI", 8f, FontStyle.Bold))
                using (Brush countBrush = new SolidBrush(Color.FromArgb(226, 232, 240)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(CountText, countFont, countBrush, pillRect, sf);
                }
            }
        }

        private sealed class GlassFooterPanel : Panel
        {
            public string StatusText = "Arrastra cualquier miniatura a tu editor favorito";

            public GlassFooterPanel()
            {
                this.SetStyle(
                    ControlStyles.SupportsTransparentBackColor |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer,
                    true
                );
                this.BackColor = Color.Transparent;
                this.Dock = DockStyle.Bottom;
                this.Height = 27;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                using (Pen div = new Pen(Color.FromArgb(32, 255, 255, 255), 1f))
                {
                    g.DrawLine(div, 14, 0, this.Width - 14, 0);
                }

                using (Font f = new Font("Segoe UI", 8f, FontStyle.Regular))
                using (Brush b = new SolidBrush(Color.FromArgb(215, 212, 224, 238)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    sf.FormatFlags = StringFormatFlags.NoWrap;
                    g.DrawString(StatusText, f, b, new RectangleF(10f, 1f, this.Width - 20f, this.Height - 2f), sf);
                }
            }
        }

        private sealed class EmptyDropZone : Control
        {
            public bool DragHover;

            public EmptyDropZone()
            {
                this.SetStyle(
                    ControlStyles.SupportsTransparentBackColor |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer,
                    true
                );
                this.BackColor = Color.Transparent;
                this.AllowDrop = true;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                RectangleF rect = new RectangleF(4f, 4f, this.Width - 9f, this.Height - 9f);
                using (GraphicsPath path = CreateRoundedRect(rect, 16f))
                {
                    Color fillTop = DragHover ? Color.FromArgb(60, 10, 132, 255) : Color.FromArgb(22, 255, 255, 255);
                    Color fillBot = DragHover ? Color.FromArgb(28, 10, 132, 255) : Color.FromArgb(10, 255, 255, 255);
                    using (LinearGradientBrush fill = new LinearGradientBrush(rect, fillTop, fillBot, 90f))
                    {
                        g.FillPath(fill, path);
                    }

                    using (Pen dashPen = new Pen(
                        DragHover ? Color.FromArgb(200, 120, 195, 255) : Color.FromArgb(85, 255, 255, 255),
                        1.25f))
                    {
                        dashPen.DashStyle = DashStyle.Dash;
                        g.DrawPath(dashPen, path);
                    }
                }

                float cx = this.Width / 2f;
                float cy = (this.Height / 2f) - 24f;
                RectangleF badge = new RectangleF(cx - 19f, cy - 19f, 38f, 38f);
                using (GraphicsPath badgePath = CreateRoundedRect(badge, 12f))
                {
                    using (LinearGradientBrush bFill = new LinearGradientBrush(
                        badge,
                        Color.FromArgb(56, 255, 255, 255),
                        Color.FromArgb(20, 255, 255, 255),
                        135f))
                    {
                        g.FillPath(bFill, badgePath);
                    }
                    DrawDiagonalGlassBorder(g, badgePath, badge, 175, 45, 95);
                }

                using (Pen iconPen = new Pen(Color.FromArgb(245, 248, 252), 1.75f))
                {
                    iconPen.StartCap = LineCap.Round;
                    iconPen.EndCap = LineCap.Round;
                    iconPen.LineJoin = LineJoin.Round;

                    g.DrawLine(iconPen, cx, cy - 8f, cx, cy + 4f);
                    g.DrawLines(iconPen, new PointF[]
                    {
                        new PointF(cx - 5f, cy - 1f),
                        new PointF(cx, cy + 4f),
                        new PointF(cx + 5f, cy - 1f)
                    });
                    g.DrawLines(iconPen, new PointF[]
                    {
                        new PointF(cx - 9f, cy + 5f),
                        new PointF(cx - 9f, cy + 9f),
                        new PointF(cx + 9f, cy + 9f),
                        new PointF(cx + 9f, cy + 5f)
                    });
                }

                using (Font titleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
                using (Font subFont = new Font("Segoe UI", 8.25f, FontStyle.Regular))
                using (Brush titleBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
                using (Brush subBrush = new SolidBrush(Color.FromArgb(215, 200, 212, 228)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    g.DrawString("Suelta imágenes aquí", titleFont, titleBrush, new RectangleF(10f, cy + 27f, this.Width - 20f, 22f), sf);
                    g.DrawString("o usa Alt+Clic / clic derecho en Chrome", subFont, subBrush, new RectangleF(10f, cy + 48f, this.Width - 20f, 20f), sf);
                }
            }
        }

        private sealed class GlassCard : Panel
        {
            private bool _hovered;
            public string FileName = string.Empty;

            public GlassCard()
            {
                this.SetStyle(
                    ControlStyles.SupportsTransparentBackColor |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer,
                    true
                );
                this.BackColor = Color.Transparent;
                this.Size = new Size(100, 116);
                this.Margin = new Padding(4);
                this.Cursor = Cursors.Hand;
            }

            public void SetHovered(bool hovered)
            {
                if (_hovered != hovered)
                {
                    _hovered = hovered;
                    this.Invalidate();
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                RectangleF rect = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
                using (GraphicsPath cardPath = CreateRoundedRect(rect, 14f))
                {
                    Color topFill = _hovered ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(30, 255, 255, 255);
                    Color botFill = _hovered ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(14, 255, 255, 255);
                    using (LinearGradientBrush bg = new LinearGradientBrush(rect, topFill, botFill, 90f))
                    {
                        g.FillPath(bg, cardPath);
                    }
                    DrawDiagonalGlassBorder(
                        g,
                        cardPath,
                        rect,
                        _hovered ? 185 : 135,
                        _hovered ? 48 : 26,
                        _hovered ? 105 : 64
                    );
                }

                // Inner dark glass well for thumbnail
                RectangleF wellRect = new RectangleF(6f, 6f, this.Width - 13f, 76f);
                using (GraphicsPath wellPath = CreateRoundedRect(wellRect, 10f))
                {
                    using (Brush wellBrush = new SolidBrush(Color.FromArgb(200, 10, 12, 18)))
                    {
                        g.FillPath(wellBrush, wellPath);
                    }
                    using (Pen wellBorder = new Pen(Color.FromArgb(38, 255, 255, 255), 1f))
                    {
                        g.DrawPath(wellBorder, wellPath);
                    }
                }

                // GDI+ rendered filename (never alpha-punched over DWM acrylic)
                using (Font nameFont = new Font("Segoe UI", 7.75f, FontStyle.Regular))
                using (Brush nameBrush = new SolidBrush(Color.FromArgb(240, 244, 250)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    sf.FormatFlags = StringFormatFlags.NoWrap;
                    g.DrawString(FileName, nameFont, nameBrush, new RectangleF(6f, 86f, this.Width - 12f, 24f), sf);
                }
            }
        }

        // --- Always-On-Top Live-Acrylic Liquid Glass Floating Shelf ---

        private sealed class ShelfItem
        {
            public string FilePath;
            public GlassCard CardPanel;
        }

        private sealed class ShelfForm : Form
        {
            [DllImport("dwmapi.dll")]
            private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

            private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
            private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
            private const int DWMWCP_ROUND = 2;

            private readonly List<ShelfItem> _items = new List<ShelfItem>();
            private readonly GlassHeaderPanel _header;
            private readonly GlassPillButton _dragAllBtn;
            private readonly GlassPillButton _clearBtn;
            private readonly GlassPillButton _closeBtn;
            private readonly FlowLayoutPanel _flow;
            private readonly EmptyDropZone _emptyZone;
            private readonly GlassFooterPanel _footer;

            private bool _dragAllDown;
            private Point _dragAllStart;

            public ShelfForm()
            {
                this.Text = "DragImage Estante";
                this.FormBorderStyle = FormBorderStyle.None;
                this.ShowInTaskbar = false;
                this.TopMost = true;
                this.StartPosition = FormStartPosition.Manual;
                this.Size = new Size(356, 286);
                this.DoubleBuffered = true;
                this.BackColor = Color.Black;
                this.Padding = new Padding(1);
                this.AllowDrop = true;

                _header = new GlassHeaderPanel();

                _dragAllBtn = new GlassPillButton();
                _dragAllBtn.Text = "Todos";
                _dragAllBtn.IsAccent = true;
                _dragAllBtn.Location = new Point(168, 11);
                _dragAllBtn.Size = new Size(64, 24);
                _dragAllBtn.MouseDown += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left && _items.Count > 0)
                    {
                        _dragAllDown = true;
                        _dragAllStart = e.Location;
                    }
                };
                _dragAllBtn.MouseMove += delegate(object s, MouseEventArgs e)
                {
                    if (_dragAllDown && e.Button == MouseButtons.Left)
                    {
                        if (Math.Abs(e.X - _dragAllStart.X) > 4 || Math.Abs(e.Y - _dragAllStart.Y) > 4)
                        {
                            _dragAllDown = false;
                            StartDragAll();
                        }
                    }
                };
                _dragAllBtn.MouseUp += delegate
                {
                    _dragAllDown = false;
                };

                _clearBtn = new GlassPillButton();
                _clearBtn.Text = "Limpiar";
                _clearBtn.Location = new Point(238, 11);
                _clearBtn.Size = new Size(68, 24);
                _clearBtn.Click += delegate { ClearItems(); };

                _closeBtn = new GlassPillButton();
                _closeBtn.Text = "×";
                _closeBtn.IsDanger = true;
                _closeBtn.IsCircular = true;
                _closeBtn.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
                _closeBtn.Location = new Point(314, 11);
                _closeBtn.Size = new Size(24, 24);
                _closeBtn.Click += delegate { this.Hide(); };

                _header.Controls.Add(_dragAllBtn);
                _header.Controls.Add(_clearBtn);
                _header.Controls.Add(_closeBtn);

                // Native lag-free Win32 window drag on header
                _header.MouseDown += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left)
                    {
                        ReleaseCapture();
                        SendMessage(this.Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
                    }
                };

                _footer = new GlassFooterPanel();

                _flow = new FlowLayoutPanel();
                _flow.Dock = DockStyle.Fill;
                _flow.BackColor = Color.Transparent;
                _flow.AutoScroll = true;
                _flow.Padding = new Padding(10, 4, 10, 6);
                _flow.AllowDrop = true;

                _emptyZone = new EmptyDropZone();
                _emptyZone.Size = new Size(328, 192);
                _flow.Controls.Add(_emptyZone);

                this.Controls.Add(_flow);
                this.Controls.Add(_footer);
                this.Controls.Add(_header);

                WireDropTarget(this);
                WireDropTarget(_flow);
                WireDropTarget(_emptyZone);

                this.FormClosing += delegate(object s, FormClosingEventArgs e)
                {
                    if (e.CloseReason == CloseReason.UserClosing)
                    {
                        e.Cancel = true;
                        this.Hide();
                    }
                };

                UpdateChrome();
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW
                    return cp;
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                try
                {
                    int dark = 1;
                    DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                    int round = DWMWCP_ROUND;
                    DwmSetWindowAttribute(this.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                }
                catch (Exception)
                {
                    // Ignore on older Windows versions
                }

                EnableLiveAcrylicBlur();
            }

            private void EnableLiveAcrylicBlur()
            {
                try
                {
                    AccentPolicy accent = new AccentPolicy();
                    accent.AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND;
                    accent.AccentFlags = 2;
                    // 0xAABBGGRR -> ~52% translucent cool obsidian glass tint
                    accent.GradientColor = 0x85201A16;

                    int accentStructSize = Marshal.SizeOf(accent);
                    IntPtr accentPtr = Marshal.AllocHGlobal(accentStructSize);
                    try
                    {
                        Marshal.StructureToPtr(accent, accentPtr, false);
                        WindowCompositionAttributeData data = new WindowCompositionAttributeData();
                        data.Attribute = WCA_ACCENT_POLICY;
                        data.SizeOfData = accentStructSize;
                        data.Data = accentPtr;
                        SetWindowCompositionAttribute(this.Handle, ref data);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(accentPtr);
                    }
                }
                catch (Exception)
                {
                    // Non-fatal fallback
                }
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                // Clear with alpha=0 black so live Windows Acrylic blur shines cleanly through
                e.Graphics.Clear(Color.Black);

                // Subtle convex top dome reflection over the live blur
                Rectangle sheenRect = new Rectangle(0, 0, this.Width, 42);
                using (LinearGradientBrush sheen = new LinearGradientBrush(
                    sheenRect,
                    Color.FromArgb(34, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255),
                    90f))
                {
                    e.Graphics.FillRectangle(sheen, sheenRect);
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                RectangleF outer = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
                using (GraphicsPath borderPath = CreateRoundedRect(outer, 10f))
                {
                    DrawDiagonalGlassBorder(g, borderPath, outer, 160, 32, 90);
                }

                using (Pen topSpecular = new Pen(Color.FromArgb(115, 255, 255, 255), 1f))
                {
                    g.DrawLine(topSpecular, 10, 1, this.Width - 11, 1);
                }
                using (Pen headerDivider = new Pen(Color.FromArgb(32, 255, 255, 255), 1f))
                {
                    g.DrawLine(headerDivider, 14, 46, this.Width - 14, 46);
                }
            }

            private void WireDropTarget(Control ctrl)
            {
                ctrl.DragEnter += delegate(object s, DragEventArgs e)
                {
                    if (e.Data.GetDataPresent(DataFormats.FileDrop) ||
                        e.Data.GetDataPresent(DataFormats.Html) ||
                        e.Data.GetDataPresent(DataFormats.UnicodeText) ||
                        e.Data.GetDataPresent(DataFormats.Text))
                    {
                        e.Effect = DragDropEffects.Copy;
                        _emptyZone.DragHover = true;
                        _emptyZone.Invalidate();
                    }
                    else
                    {
                        e.Effect = DragDropEffects.None;
                    }
                };

                ctrl.DragLeave += delegate
                {
                    _emptyZone.DragHover = false;
                    _emptyZone.Invalidate();
                };

                ctrl.DragDrop += delegate(object s, DragEventArgs e)
                {
                    _emptyZone.DragHover = false;
                    _emptyZone.Invalidate();
                    HandleIncomingDrop(e.Data);
                };
            }

            public void SetStatusText(string text)
            {
                if (!string.IsNullOrEmpty(text))
                {
                    _footer.StatusText = text;
                    _footer.Invalidate();
                }
            }

            public void ShowShelfAt(int? x, int? y)
            {
                Rectangle area = Screen.PrimaryScreen.WorkingArea;
                int targetX;
                int targetY;

                if (x.HasValue && y.HasValue)
                {
                    Screen scr = Screen.FromPoint(new Point(x.Value, y.Value));
                    area = scr.WorkingArea;
                    targetX = x.Value + 18;
                    targetY = y.Value - (this.Height / 2);
                }
                else if (this.Visible)
                {
                    targetX = this.Left;
                    targetY = this.Top;
                }
                else
                {
                    Point cursor = Cursor.Position;
                    Screen scr = Screen.FromPoint(cursor);
                    area = scr.WorkingArea;
                    targetX = area.Right - this.Width - 24;
                    targetY = area.Bottom - this.Height - 24;
                }

                targetX = Math.Max(area.Left + 8, Math.Min(area.Right - this.Width - 8, targetX));
                targetY = Math.Max(area.Top + 8, Math.Min(area.Bottom - this.Height - 8, targetY));
                this.Location = new Point(targetX, targetY);

                if (!this.Visible)
                {
                    this.Show();
                }
                this.TopMost = true;
                this.BringToFront();
            }

            public void AddFile(string filePath)
            {
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                {
                    return;
                }

                for (int i = 0; i < _items.Count; i++)
                {
                    if (string.Equals(_items[i].FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                if (_emptyZone.Parent == _flow)
                {
                    _flow.Controls.Remove(_emptyZone);
                }

                GlassCard card = new GlassCard();
                card.FileName = Path.GetFileName(filePath);

                PictureBox pic = new PictureBox();
                pic.Location = new Point(9, 9);
                pic.Size = new Size(82, 70);
                pic.SizeMode = PictureBoxSizeMode.Zoom;
                pic.BackColor = Color.Transparent;
                pic.Image = LoadThumbnail(filePath);
                pic.Cursor = Cursors.Hand;

                GlassPillButton removeBtn = new GlassPillButton();
                removeBtn.Text = "×";
                removeBtn.IsDanger = true;
                removeBtn.IsCircular = true;
                removeBtn.Size = new Size(20, 20);
                removeBtn.Location = new Point(76, 4);
                removeBtn.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);

                ShelfItem item = new ShelfItem();
                item.FilePath = filePath;
                item.CardPanel = card;

                removeBtn.Click += delegate
                {
                    RemoveItem(item);
                };

                WireCardHoverAndDrag(card, card, item);
                WireCardHoverAndDrag(pic, card, item);

                card.Controls.Add(removeBtn);
                card.Controls.Add(pic);
                removeBtn.BringToFront();

                _items.Add(item);
                _flow.Controls.Add(card);
                _flow.ScrollControlIntoView(card);
                UpdateChrome();
            }

            private static void WireCardHoverAndDrag(Control ctrl, GlassCard card, ShelfItem item)
            {
                bool down = false;
                Point downPt = Point.Empty;

                ctrl.MouseEnter += delegate { card.SetHovered(true); };
                ctrl.MouseLeave += delegate { card.SetHovered(false); };

                ctrl.MouseDown += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left)
                    {
                        down = true;
                        downPt = e.Location;
                    }
                };
                ctrl.MouseMove += delegate(object s, MouseEventArgs e)
                {
                    if (down && e.Button == MouseButtons.Left)
                    {
                        if (Math.Abs(e.X - downPt.X) > 4 || Math.Abs(e.Y - downPt.Y) > 4)
                        {
                            down = false;
                            if (File.Exists(item.FilePath))
                            {
                                DataObject data = new DataObject(
                                    DataFormats.FileDrop,
                                    new string[] { item.FilePath }
                                );
                                ctrl.DoDragDrop(data, DragDropEffects.Copy);
                            }
                        }
                    }
                };
                ctrl.MouseUp += delegate
                {
                    down = false;
                };
            }

            private void StartDragAll()
            {
                List<string> paths = new List<string>();
                for (int i = 0; i < _items.Count; i++)
                {
                    if (File.Exists(_items[i].FilePath))
                    {
                        paths.Add(_items[i].FilePath);
                    }
                }
                if (paths.Count == 0) return;
                DataObject data = new DataObject(DataFormats.FileDrop, paths.ToArray());
                _dragAllBtn.DoDragDrop(data, DragDropEffects.Copy);
            }

            private void RemoveItem(ShelfItem item)
            {
                _items.Remove(item);
                _flow.Controls.Remove(item.CardPanel);
                DisposeCardImages(item.CardPanel);
                item.CardPanel.Dispose();
                if (_items.Count == 0 && _emptyZone.Parent != _flow)
                {
                    _flow.Controls.Add(_emptyZone);
                }
                UpdateChrome();
            }

            public void ClearItems()
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    _flow.Controls.Remove(_items[i].CardPanel);
                    DisposeCardImages(_items[i].CardPanel);
                    _items[i].CardPanel.Dispose();
                }
                _items.Clear();
                if (_emptyZone.Parent != _flow)
                {
                    _flow.Controls.Add(_emptyZone);
                }
                UpdateChrome();
            }

            private static void DisposeCardImages(Panel card)
            {
                for (int i = 0; i < card.Controls.Count; i++)
                {
                    PictureBox pb = card.Controls[i] as PictureBox;
                    if (pb != null && pb.Image != null)
                    {
                        pb.Image.Dispose();
                        pb.Image = null;
                    }
                }
            }

            private void UpdateChrome()
            {
                _header.CountText = _items.Count.ToString();
                _header.Invalidate();
                _dragAllBtn.Enabled = _items.Count > 0;
                _clearBtn.Enabled = _items.Count > 0;
            }

            private static Image LoadThumbnail(string filePath)
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(filePath);
                    using (MemoryStream ms = new MemoryStream(bytes))
                    using (Image img = Image.FromStream(ms))
                    {
                        return new Bitmap(img);
                    }
                }
                catch (Exception)
                {
                    Bitmap fallback = new Bitmap(82, 70);
                    using (Graphics g = Graphics.FromImage(fallback))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.Clear(Color.FromArgb(14, 17, 26));
                        string ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
                        if (string.IsNullOrEmpty(ext)) ext = "IMG";
                        using (Font f = new Font("Segoe UI", 11f, FontStyle.Bold))
                        using (Brush b = new SolidBrush(Color.FromArgb(140, 200, 255)))
                        using (StringFormat sf = new StringFormat())
                        {
                            sf.Alignment = StringAlignment.Center;
                            sf.LineAlignment = StringAlignment.Center;
                            g.DrawString(ext, f, b, new RectangleF(0, 0, 82, 70), sf);
                        }
                    }
                    return fallback;
                }
            }

            private void HandleIncomingDrop(IDataObject data)
            {
                if (data == null) return;

                if (data.GetDataPresent(DataFormats.FileDrop))
                {
                    string[] files = data.GetData(DataFormats.FileDrop) as string[];
                    if (files != null)
                    {
                        for (int i = 0; i < files.Length; i++)
                        {
                            AddFile(files[i]);
                        }
                    }
                    return;
                }

                string url = ExtractDroppedUrl(data);
                if (string.IsNullOrEmpty(url))
                {
                    return;
                }

                SetStatusText("Descargando imagen al estante...");
                Thread worker = new Thread(delegate()
                {
                    try
                    {
                        string staged = DownloadUrlToTemp(url);
                        this.BeginInvoke(new MethodInvoker(delegate
                        {
                            AddFile(staged);
                            SetStatusText("Arrastra cualquier miniatura a tu editor favorito");
                        }));
                    }
                    catch (Exception)
                    {
                        this.BeginInvoke(new MethodInvoker(delegate
                        {
                            SetStatusText("No se pudo descargar; usa Alt+Clic en Chrome");
                        }));
                    }
                });
                worker.IsBackground = true;
                worker.Start();
            }

            private static string ExtractDroppedUrl(IDataObject data)
            {
                if (data.GetDataPresent(DataFormats.Html))
                {
                    string html = data.GetData(DataFormats.Html) as string;
                    if (!string.IsNullOrEmpty(html))
                    {
                        Match m = Regex.Match(
                            html,
                            "<img[^>]+src\\s*=\\s*[\"']([^\"']+)[\"']",
                            RegexOptions.IgnoreCase
                        );
                        if (m.Success)
                        {
                            return m.Groups[1].Value;
                        }
                    }
                }

                string text = null;
                if (data.GetDataPresent(DataFormats.UnicodeText))
                {
                    text = data.GetData(DataFormats.UnicodeText) as string;
                }
                else if (data.GetDataPresent(DataFormats.Text))
                {
                    text = data.GetData(DataFormats.Text) as string;
                }

                if (!string.IsNullOrEmpty(text))
                {
                    string trimmed = text.Trim();
                    if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    {
                        return trimmed;
                    }
                }
                return null;
            }

            private static string DownloadUrlToTemp(string url)
            {
                if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = url.IndexOf(',');
                    if (comma > 0)
                    {
                        string meta = url.Substring(5, comma - 5).ToLowerInvariant();
                        string ext = "png";
                        if (meta.IndexOf("jpeg") >= 0 || meta.IndexOf("jpg") >= 0) ext = "jpg";
                        else if (meta.IndexOf("gif") >= 0) ext = "gif";
                        else if (meta.IndexOf("webp") >= 0) ext = "webp";
                        else if (meta.IndexOf("svg") >= 0) ext = "svg";
                        byte[] raw = Convert.FromBase64String(url.Substring(comma + 1));
                        return StageFileToTemp("imagen." + ext, raw);
                    }
                }

                using (WebClient wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0");
                    byte[] bytes = wc.DownloadData(url);
                    string ext = DetectExtFromBytes(bytes);
                    string name = "imagen." + ext;
                    try
                    {
                        Uri u = new Uri(url);
                        string seg = Path.GetFileName(u.AbsolutePath);
                        if (!string.IsNullOrEmpty(seg))
                        {
                            string baseName = Path.GetFileNameWithoutExtension(seg);
                            if (!string.IsNullOrEmpty(baseName))
                            {
                                name = baseName + "." + ext;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Keep fallback name
                    }
                    return StageFileToTemp(name, bytes);
                }
            }

            private static string DetectExtFromBytes(byte[] bytes)
            {
                if (bytes != null && bytes.Length >= 12)
                {
                    if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "png";
                    if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "jpg";
                    if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38) return "gif";
                    if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                        bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return "webp";
                }
                return "png";
            }
        }
    }
}
