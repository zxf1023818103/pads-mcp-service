using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace PadsMcp;

/// <summary>
/// Interactive desktop UI utilities running directly inside the user session (WinSta0\Default):
///   - Per-Monitor DPI-aware screenshot capture (PrintWindow + OpenGL CopyFromScreen fallback)
///   - Non-blocking cross-process-safe Win32 scraping of PADS modal dialogs (#32770), status bars,
///     and docked Output panes (WM_GETTEXT + LBS_HASSTRINGS-guarded LB_GETTEXT)
///   - Disk .err / .rep / .log / LogFiles\*.txt tail collector
/// </summary>
public static class InteractiveUiHelper
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int SW_RESTORE = 9;

    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private const uint LB_GETTEXT = 0x0189;
    private const uint LB_GETTEXTLEN = 0x018A;
    private const uint LB_GETCOUNT = 0x018B;
    private const int GWL_STYLE = -16;
    private const int LBS_OWNERDRAWFIXED = 0x0010;
    private const int LBS_OWNERDRAWVARIABLE = 0x0020;
    private const int LBS_HASSTRINGS = 0x0040;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private static int _dpiInit;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Math.Max(0, Right - Left);
        public int Height => Math.Max(0, Bottom - Top);
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    public static void EnsurePerMonitorDpi()
    {
        if (Interlocked.Exchange(ref _dpiInit, 1) != 0) return;
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); return; } catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    private static string GetClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0 || len > 4096) return "";
        var sb = new StringBuilder(len + 2);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetControlTextSafe(IntPtr hwnd, int maxChars)
    {
        if (SendMessageTimeoutW(hwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 400, out IntPtr lenPtr) == IntPtr.Zero)
            return "";
        int len = Math.Min(maxChars, Math.Max(0, lenPtr.ToInt32()));
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 2);
        if (SendMessageTimeoutW(hwnd, WM_GETTEXT, new IntPtr(len + 1), sb, SMTO_ABORTIFHUNG, 600, out _) == IntPtr.Zero)
            return "";
        return sb.ToString();
    }

    private static RECT GetExactRect(IntPtr hwnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) == 0
                && r.Width > 0 && r.Height > 0)
                return r;
        }
        catch { }
        GetWindowRect(hwnd, out RECT wr);
        return wr;
    }

    private sealed class WinEntry
    {
        public IntPtr Hwnd;
        public uint Pid;
        public string ProcName = "";
        public string ClassName = "";
        public string Title = "";
        public RECT Rect;
        public bool Visible;
        public bool IsDialog;
    }

    private static Dictionary<uint, string> FindPadsPids(string targetFilter)
    {
        var map = new Dictionary<uint, string>();
        var names = new List<string>();
        if (targetFilter is "layout" or "both" or "dialog") names.Add("powerpcb");
        if (targetFilter is "designer" or "both" or "dialog") names.Add("viewdraw");

        foreach (string pn in names)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(pn))
                {
                    map[(uint)p.Id] = pn;
                    p.Dispose();
                }
            }
            catch { }
        }
        return map;
    }

    private static List<WinEntry> EnumPadsTopWindows(string targetFilter)
    {
        var pidMap = FindPadsPids(targetFilter);
        var list = new List<WinEntry>();
        if (pidMap.Count == 0) return list;

        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pidMap.TryGetValue(pid, out string? pn)) return true;
            bool vis = IsWindowVisible(hwnd);
            string cls = GetClass(hwnd);
            string title = GetTitle(hwnd);
            RECT rc = GetExactRect(hwnd);
            if (!vis && cls != "#32770") return true;
            list.Add(new WinEntry
            {
                Hwnd = hwnd,
                Pid = pid,
                ProcName = pn,
                ClassName = cls,
                Title = title,
                Rect = rc,
                Visible = vis,
                IsDialog = cls == "#32770"
            });
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private static bool LooksBlankOrBlack(Bitmap bmp)
    {
        if (bmp.Width < 16 || bmp.Height < 16) return true;
        int x0 = bmp.Width / 6, x1 = bmp.Width * 5 / 6;
        int y0 = bmp.Height / 6, y1 = bmp.Height * 5 / 6;
        int stepX = Math.Max(1, (x1 - x0) / 14);
        int stepY = Math.Max(1, (y1 - y0) / 14);
        int total = 0, sameAsFirst = 0, dark = 0;
        Color first = bmp.GetPixel(x0, y0);
        for (int y = y0; y < y1; y += stepY)
        {
            for (int x = x0; x < x1; x += stepX)
            {
                Color c = bmp.GetPixel(x, y);
                total++;
                if (Math.Abs(c.R - first.R) <= 2 && Math.Abs(c.G - first.G) <= 2 && Math.Abs(c.B - first.B) <= 2)
                    sameAsFirst++;
                if (c.R <= 5 && c.G <= 5 && c.B <= 5) dark++;
            }
        }
        return total == 0 || sameAsFirst >= total * 0.97 || dark >= total * 0.97;
    }

    private static (int W, int H) GetPrintWindowLogicalSize(IntPtr hwnd, RECT physRect)
    {
        int w = physRect.Width;
        int h = physRect.Height;
        try
        {
            uint winDpi = GetDpiForWindow(hwnd);
            IntPtr hmon = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
            if (winDpi > 0 && hmon != IntPtr.Zero && GetDpiForMonitor(hmon, 0, out uint monDpiX, out uint monDpiY) == 0)
            {
                if (monDpiX > winDpi && monDpiY > winDpi)
                {
                    w = Math.Max(1, (int)Math.Round(physRect.Width * (double)winDpi / monDpiX));
                    h = Math.Max(1, (int)Math.Round(physRect.Height * (double)winDpi / monDpiY));
                }
            }
        }
        catch { }
        return (w, h);
    }

    private static Bitmap TrimUnpaintedAlphaBorders(Bitmap src)
    {
        // If PrintWindow left unpainted alpha=0 right/bottom padding (mixed-DPI quirk), crop tightly to painted pixels.
        if (src.Width < 32 || src.Height < 32) return src;
        if (src.GetPixel(src.Width - 2, src.Height - 2).A > 0) return src;
        if (src.GetPixel(4, 4).A == 0) return src;

        int maxX = 0, maxY = 0;
        // Scan coarse grid first, then refine exact edge
        for (int y = 0; y < src.Height; y += 8)
        {
            for (int x = src.Width - 1; x > maxX; x -= 8)
            {
                if (src.GetPixel(x, y).A > 0) { maxX = x; break; }
            }
        }
        for (int x = 0; x <= Math.Min(src.Width - 1, maxX + 8); x += 8)
        {
            for (int y = src.Height - 1; y > maxY; y -= 8)
            {
                if (src.GetPixel(x, y).A > 0) { maxY = y; break; }
            }
        }
        // Refine exact last painted column & row
        int endX = Math.Min(src.Width - 1, maxX + 8);
        while (endX > 0 && src.GetPixel(endX, Math.Min(src.Height - 1, maxY / 2)).A == 0) endX--;
        int endY = Math.Min(src.Height - 1, maxY + 8);
        while (endY > 0 && src.GetPixel(Math.Min(src.Width - 1, maxX / 2), endY).A == 0) endY--;

        int cropW = endX + 1;
        int cropH = endY + 1;
        if (cropW < 100 || cropH < 100 || (cropW >= src.Width - 4 && cropH >= src.Height - 4))
            return src;

        var cropped = new Bitmap(cropW, cropH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(cropped))
        {
            g.DrawImage(src, new Rectangle(0, 0, cropW, cropH), new Rectangle(0, 0, cropW, cropH), GraphicsUnit.Pixel);
        }
        src.Dispose();
        return cropped;
    }

    private static Bitmap CaptureWindowPrintWindow(IntPtr hwnd, RECT physRect)
    {
        var (w, h) = GetPrintWindowLogicalSize(hwnd, physRect);
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            IntPtr hdc = g.GetHdc();
            try
            {
                if (!PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT))
                    PrintWindow(hwnd, hdc, 0);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        return TrimUnpaintedAlphaBorders(bmp);
    }

    private static Bitmap CaptureScreenRect(int x, int y, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        return bmp;
    }

    private static Bitmap ResizeIfNeeded(Bitmap src, int maxWidth)
    {
        if (maxWidth <= 0 || src.Width <= maxWidth) return src;
        int newW = maxWidth;
        int newH = Math.Max(1, (int)Math.Round(src.Height * (double)maxWidth / src.Width));
        var dst = new Bitmap(newW, newH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawImage(src, 0, 0, newW, newH);
        }
        src.Dispose();
        return dst;
    }

    public sealed class CaptureResult
    {
        public bool Ok { get; init; }
        public string Summary { get; init; } = "";
        public string? SavedPath { get; init; }
        public byte[]? PngBytes { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int OrigWidth { get; init; }
        public int OrigHeight { get; init; }
        public string MethodUsed { get; init; } = "";
        public string Target { get; init; } = "";
        public long Hwnd { get; init; }
        public string WindowTitle { get; init; } = "";
        public List<string> DialogsDetected { get; init; } = new();
    }

    public static CaptureResult CaptureScreenshot(
        string target, string? outputPath, bool bringToFront, string method, int maxWidth)
    {
        EnsurePerMonitorDpi();
        target = (target ?? "layout").Trim().ToLowerInvariant();
        method = (method ?? "auto").Trim().ToLowerInvariant();

        string outPng = outputPath ?? "";
        if (string.IsNullOrWhiteSpace(outPng))
        {
            string capDir = @"C:\ProgramData\PadsMcp\captures";
            try { Directory.CreateDirectory(capDir); }
            catch
            {
                capDir = Path.Combine(Path.GetTempPath(), "PadsMcpCaptures");
                Directory.CreateDirectory(capDir);
            }
            outPng = Path.Combine(capDir, $"pads_{target}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        }
        else
        {
            string? dir = Path.GetDirectoryName(outPng);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }

        var allWins = EnumPadsTopWindows("both");
        var dialogTitles = new List<string>();
        foreach (var w in allWins)
            if (w.IsDialog && w.Visible) dialogTitles.Add($"{w.ProcName}: {w.Title}");

        Bitmap? bmp = null;
        string methodUsed;
        string winTitle;
        long hwndVal = 0;

        if (target == "screen")
        {
            int vx = GetSystemMetrics(76);
            int vy = GetSystemMetrics(77);
            int vw = GetSystemMetrics(78);
            int vh = GetSystemMetrics(79);
            if (vw <= 0 || vh <= 0) { vx = 0; vy = 0; vw = GetSystemMetrics(0); vh = GetSystemMetrics(1); }
            try
            {
                bmp = CaptureScreenRect(vx, vy, vw, vh);
            }
            catch (Exception ex)
            {
                return new CaptureResult
                {
                    Ok = false,
                    Target = target,
                    DialogsDetected = dialogTitles,
                    Summary = $"Desktop screen capture failed ({ex.Message}). Ensure PadsMcpService is running as a Windows Service targeting WinSta0\\Default and the user desktop is unlocked."
                };
            }
            methodUsed = "screen-virtual";
            winTitle = $"Desktop Screen ({vw}x{vh})";
        }
        else
        {
            var candidates = EnumPadsTopWindows(target == "dialog" ? "both" : target);
            WinEntry? chosen = null;

            if (target == "dialog")
            {
                foreach (var w in candidates)
                    if (w.IsDialog && w.Visible && w.Rect.Width > 30 && w.Rect.Height > 30) { chosen = w; break; }
            }
            else
            {
                long bestArea = -1;
                foreach (var w in candidates)
                {
                    if (w.IsDialog || !w.Visible) continue;
                    long area = (long)w.Rect.Width * w.Rect.Height;
                    if (area > bestArea && w.Rect.Width >= 200 && w.Rect.Height >= 150)
                    {
                        bestArea = area;
                        chosen = w;
                    }
                }
                if (chosen == null)
                {
                    foreach (var w in candidates)
                        if (!w.IsDialog && !string.IsNullOrEmpty(w.Title)) { chosen = w; break; }
                }
            }

            if (chosen == null)
            {
                return new CaptureResult
                {
                    Ok = false,
                    Target = target,
                    DialogsDetected = dialogTitles,
                    Summary = $"No visible window found for target='{target}' in active desktop session."
                };
            }

            hwndVal = chosen.Hwnd.ToInt64();
            winTitle = chosen.Title;

            if (bringToFront || IsIconic(chosen.Hwnd))
            {
                if (IsIconic(chosen.Hwnd)) ShowWindow(chosen.Hwnd, SW_RESTORE);
                SetForegroundWindow(chosen.Hwnd);
                Thread.Sleep(260);
            }

            RECT capRect = GetExactRect(chosen.Hwnd);
            if (capRect.Width <= 0 || capRect.Height <= 0)
            {
                return new CaptureResult
                {
                    Ok = false,
                    Target = target,
                    Hwnd = hwndVal,
                    WindowTitle = winTitle,
                    DialogsDetected = dialogTitles,
                    Summary = $"Window rect is empty for '{winTitle}'."
                };
            }

            if (method == "screen")
            {
                bmp = CaptureScreenRect(capRect.Left, capRect.Top, capRect.Width, capRect.Height);
                methodUsed = "screen-crop";
            }
            else if (method == "printwindow")
            {
                bmp = CaptureWindowPrintWindow(chosen.Hwnd, capRect);
                methodUsed = "printwindow";
            }
            else
            {
                bmp = CaptureWindowPrintWindow(chosen.Hwnd, capRect);
                methodUsed = "printwindow";
                if (LooksBlankOrBlack(bmp))
                {
                    try
                    {
                        if (!bringToFront) { SetForegroundWindow(chosen.Hwnd); Thread.Sleep(220); }
                        Bitmap scr = CaptureScreenRect(capRect.Left, capRect.Top, capRect.Width, capRect.Height);
                        bmp.Dispose();
                        bmp = scr;
                        methodUsed = "screen-crop-opengl-fallback";
                    }
                    catch
                    {
                        methodUsed = "printwindow-screen-fallback-unavailable";
                    }
                }
            }
        }

        int origW = bmp.Width, origH = bmp.Height;
        bmp = ResizeIfNeeded(bmp, maxWidth);
        int finalW = bmp.Width, finalH = bmp.Height;

        byte[] pngBytes;
        using (var ms = new MemoryStream())
        {
            bmp.Save(ms, ImageFormat.Png);
            pngBytes = ms.ToArray();
        }
        bmp.Dispose();
        File.WriteAllBytes(outPng, pngBytes);

        return new CaptureResult
        {
            Ok = true,
            Summary = $"Captured {target} ({finalW}x{finalH} via {methodUsed})",
            SavedPath = outPng,
            PngBytes = pngBytes,
            Width = finalW,
            Height = finalH,
            OrigWidth = origW,
            OrigHeight = origH,
            MethodUsed = methodUsed,
            Target = target,
            Hwnd = hwndVal,
            WindowTitle = winTitle,
            DialogsDetected = dialogTitles
        };
    }

    public static Dictionary<string, object> InspectPadsUi(string target, int tailLines)
    {
        EnsurePerMonitorDpi();
        target = (target ?? "both").Trim().ToLowerInvariant();
        tailLines = Math.Clamp(tailLines, 10, 500);

        var topWins = EnumPadsTopWindows(target);
        var dialogs = new List<Dictionary<string, object>>();
        var windows = new List<Dictionary<string, object>>();

        foreach (var w in topWins)
        {
            if (w.IsDialog)
            {
                var texts = new List<string>();
                var buttons = new List<string>();
                EnumChildWindows(w.Hwnd, (ch, _) =>
                {
                    string cls = GetClass(ch);
                    string txt = GetControlTextSafe(ch, 8192).Trim();
                    if (string.IsNullOrEmpty(txt)) return true;
                    if (cls.Equals("Button", StringComparison.OrdinalIgnoreCase)) buttons.Add(txt);
                    else texts.Add($"[{cls}] {txt}");
                    return true;
                }, IntPtr.Zero);

                dialogs.Add(new Dictionary<string, object>
                {
                    ["app"] = w.ProcName,
                    ["pid"] = w.Pid,
                    ["hwnd"] = w.Hwnd.ToInt64(),
                    ["visible"] = w.Visible,
                    ["title"] = w.Title,
                    ["messages"] = texts,
                    ["buttons"] = buttons
                });
                continue;
            }

            if (!w.Visible || (w.Rect.Width < 150 && w.Rect.Height < 100)) continue;

            var statusBars = new List<string>();
            var outputPanes = new List<Dictionary<string, object>>();

            EnumChildWindows(w.Hwnd, (ch, _) =>
            {
                string cls = GetClass(ch);
                string clsLow = cls.ToLowerInvariant();

                if (clsLow.Contains("statusbar"))
                {
                    // Safe cross-process-marshaled WM_GETTEXT only (never SB_GETTEXTW cross-process)
                    string sbTxt = GetControlTextSafe(ch, 1024).Trim();
                    if (!string.IsNullOrEmpty(sbTxt) && !statusBars.Contains(sbTxt))
                        statusBars.Add(sbTxt);
                    return true;
                }

                if (clsLow.Contains("richedit") || clsLow == "edit" || clsLow.Contains("scintilla"))
                {
                    string raw = GetControlTextSafe(ch, 131072);
                    if (string.IsNullOrEmpty(raw)) return true;
                    string[] lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    var nonEmpty = new List<string>();
                    foreach (string ln in lines)
                    {
                        string t = ln.TrimEnd();
                        if (t.Length > 0) nonEmpty.Add(t);
                    }
                    if (nonEmpty.Count >= 2 || (nonEmpty.Count == 1 && nonEmpty[0].Length >= 30))
                    {
                        int start = Math.Max(0, nonEmpty.Count - tailLines);
                        outputPanes.Add(new Dictionary<string, object>
                        {
                            ["className"] = cls,
                            ["visible"] = IsWindowVisible(ch),
                            ["totalLines"] = nonEmpty.Count,
                            ["lines"] = nonEmpty.GetRange(start, nonEmpty.Count - start)
                        });
                    }
                    return true;
                }

                if (clsLow == "listbox")
                {
                    int style = GetWindowLong32(ch, GWL_STYLE);
                    bool isOwnerDraw = (style & (LBS_OWNERDRAWFIXED | LBS_OWNERDRAWVARIABLE)) != 0;
                    bool hasStrings = (style & LBS_HASSTRINGS) != 0;
                    if (isOwnerDraw && !hasStrings) return true;

                    if (SendMessageTimeoutW(ch, LB_GETCOUNT, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 300, out IntPtr cntPtr) == IntPtr.Zero)
                        return true;
                    int cnt = cntPtr.ToInt32();
                    if (cnt <= 0 || cnt > 20000) return true;

                    int start = Math.Max(0, cnt - tailLines);
                    var items = new List<string>();
                    for (int li = start; li < cnt; li++)
                    {
                        if (SendMessageTimeoutW(ch, LB_GETTEXTLEN, new IntPtr(li), IntPtr.Zero, SMTO_ABORTIFHUNG, 200, out IntPtr lenP) == IntPtr.Zero)
                            continue;
                        int ll = lenP.ToInt32();
                        if (ll <= 0 || ll > 4096) continue;
                        var sb = new StringBuilder(ll + 2);
                        if (SendMessageTimeoutW(ch, LB_GETTEXT, new IntPtr(li), sb, SMTO_ABORTIFHUNG, 200, out _) != IntPtr.Zero)
                            items.Add(sb.ToString());
                    }
                    if (items.Count > 0)
                    {
                        outputPanes.Add(new Dictionary<string, object>
                        {
                            ["className"] = cls,
                            ["visible"] = IsWindowVisible(ch),
                            ["totalLines"] = cnt,
                            ["lines"] = items
                        });
                    }
                }
                return true;
            }, IntPtr.Zero);

            // Supplement Win32 scraping with Windows UI Automation for PADS custom BCGP StatusBar
            // and embedded MSHTML/RichEdit Output Window ("输出窗口" / "Output")
            ScrapeViaUiAutomation(w.Hwnd, statusBars, outputPanes, tailLines);

            windows.Add(new Dictionary<string, object>
            {
                ["app"] = w.ProcName,
                ["pid"] = w.Pid,
                ["hwnd"] = w.Hwnd.ToInt64(),
                ["title"] = w.Title,
                ["statusBars"] = statusBars,
                ["outputPanes"] = outputPanes
            });
        }

        return new Dictionary<string, object>
        {
            ["ok"] = true,
            ["summary"] = $"Inspected {windows.Count} PADS window(s), {dialogs.Count} modal dialog(s).",
            ["dialogs"] = dialogs,
            ["windows"] = windows
        };
    }

    private static void ScrapeViaUiAutomation(
        IntPtr topHwnd,
        List<string> statusBars,
        List<Dictionary<string, object>> outputPanes,
        int tailLines)
    {
        try
        {
            var root = AutomationElement.FromHandle(topHwnd);
            if (root == null) return;

            // 1. Status bar elements (BCGPStatusBar / standard StatusBar)
            try
            {
                var sbCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.StatusBar);
                var sbs = root.FindAll(TreeScope.Descendants, sbCond);
                foreach (AutomationElement sb in sbs)
                {
                    var parts = new List<string>();
                    var children = sb.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                    foreach (AutomationElement ch in children)
                    {
                        string? nm = ch.Current.Name;
                        if (!string.IsNullOrWhiteSpace(nm))
                        {
                            string t = nm.Trim();
                            if (!parts.Contains(t)) parts.Add(t);
                        }
                    }
                    if (parts.Count == 0 && !string.IsNullOrWhiteSpace(sb.Current.Name))
                        parts.Add(sb.Current.Name.Trim());
                    foreach (var p in parts)
                        if (!statusBars.Contains(p)) statusBars.Add(p);
                }
            }
            catch { }

            // 2. Embedded Document / TextPattern panes (PADS "输出窗口" / "Output" uses MSHTML Internet Explorer_Server)
            try
            {
                var docOrEdit = new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                var elems = root.FindAll(TreeScope.Descendants, docOrEdit);
                var seenTexts = new HashSet<string>(StringComparer.Ordinal);
                foreach (AutomationElement el in elems)
                {
                    string raw = "";
                    try
                    {
                        if (el.TryGetCurrentPattern(TextPattern.Pattern, out object tpObj) && tpObj is TextPattern tp)
                            raw = tp.DocumentRange.GetText(131072) ?? "";
                        else if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object vpObj) && vpObj is ValuePattern vp)
                            raw = vp.Current.Value ?? "";
                    }
                    catch { }

                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string[] lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    var nonEmpty = new List<string>();
                    foreach (string ln in lines)
                    {
                        string t = ln.Trim();
                        if (t.Length > 0) nonEmpty.Add(t);
                    }
                    if (nonEmpty.Count == 0) continue;
                    // Skip tiny single-word toolbar combobox edits unless it's a Document (Output Window)
                    bool isDoc = el.Current.ControlType == ControlType.Document;
                    if (!isDoc && nonEmpty.Count < 2 && nonEmpty[0].Length < 25) continue;

                    string sig = string.Join("\n", nonEmpty);
                    if (!seenTexts.Add(sig)) continue;

                    int start = Math.Max(0, nonEmpty.Count - tailLines);
                    outputPanes.Add(new Dictionary<string, object>
                    {
                        ["source"] = "UIAutomation",
                        ["controlType"] = el.Current.ControlType.ProgrammaticName,
                        ["className"] = el.Current.ClassName ?? "",
                        ["name"] = el.Current.Name ?? "",
                        ["visible"] = !el.Current.IsOffscreen,
                        ["totalLines"] = nonEmpty.Count,
                        ["lines"] = nonEmpty.GetRange(start, nonEmpty.Count - start)
                    });
                }
            }
            catch { }
        }
        catch { }
    }

    public static List<Dictionary<string, object>> CollectRecentLogFiles(string? projectDir, int tailLines)
    {
        var results = new List<Dictionary<string, object>>();
        var candidates = new List<FileInfo>();
        var searchDirs = new List<string>();

        if (!string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir))
        {
            searchDirs.Add(projectDir);
            string lf = Path.Combine(projectDir, "LogFiles");
            if (Directory.Exists(lf)) searchDirs.Add(lf);
        }

        string? wdir = Environment.GetEnvironmentVariable("WDIR_PADSVX_2_15");
        if (!string.IsNullOrWhiteSpace(wdir))
        {
            foreach (string d in wdir.Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (Directory.Exists(d)) searchDirs.Add(d);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] exts = { ".err", ".rep", ".log" };
        foreach (string dir in searchDirs)
        {
            try
            {
                foreach (string fp in Directory.GetFiles(dir))
                {
                    if (!seen.Add(fp)) continue;
                    string ext = Path.GetExtension(fp).ToLowerInvariant();
                    bool isLogTxt = ext == ".txt" && dir.EndsWith("LogFiles", StringComparison.OrdinalIgnoreCase);
                    if (Array.IndexOf(exts, ext) < 0 && !isLogTxt) continue;
                    var fi = new FileInfo(fp);
                    if (fi.Length > 0 && fi.Length <= 5 * 1024 * 1024)
                        candidates.Add(fi);
                }
            }
            catch { }
        }

        candidates.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        int limit = Math.Min(8, candidates.Count);
        for (int i = 0; i < limit; i++)
        {
            var fi = candidates[i];
            try
            {
                string[] allLines = File.ReadAllLines(fi.FullName);
                int start = Math.Max(0, allLines.Length - tailLines);
                var slice = new List<string>(allLines.Length - start);
                for (int k = start; k < allLines.Length; k++) slice.Add(allLines[k]);
                results.Add(new Dictionary<string, object>
                {
                    ["path"] = fi.FullName,
                    ["lastWriteTime"] = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["sizeBytes"] = fi.Length,
                    ["totalLines"] = allLines.Length,
                    ["tailLines"] = slice
                });
            }
            catch { }
        }
        return results;
    }
}
