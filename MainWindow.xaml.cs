using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace TickerReader
{
    public partial class MainWindow : Window
    {
        private static readonly JsonSerializerOptions JOpt = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private readonly string _webDir;
        private readonly string _statePath;
        private AppState _state = new AppState();
        private string _currentPath;
        private IntPtr _hwnd;
        private DispatcherTimer _dragTimer;
        private POINT _dragStartCursor;
        private RECT _dragStartRect;
        private bool _follow = true;
        private bool _autoLoadTried;

        private IntPtr _pinHwnd = IntPtr.Zero;
        private int _pinOffsetX;
        private int _pinOffsetY;
        private bool _pinHidden;
        private bool _pinSuspend;
        private bool _pinPosValid;
        private RECT _lastPinRect;
        private bool _pinWasTopmost;
        private DispatcherTimer _pinTimer;
        private DispatcherTimer _pinCountdown;
        private DateTime _pinPickDeadline;

        public MainWindow()
        {
            InitializeComponent();
            _webDir = Path.Combine(AppContext.BaseDirectory, "web");
            _statePath = Path.Combine(AppContext.BaseDirectory, "state.json");
            Web.DefaultBackgroundColor = System.Drawing.Color.White;

            LoadState();
            _follow = _state.Follow;
            ApplyGeometry();

            Loaded += OnLoaded;
            Closing += OnClosing;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppContext.BaseDirectory, ".wv2"));
            await Web.EnsureCoreWebView2Async(env);

            var core = Web.CoreWebView2;
            _hwnd = new WindowInteropHelper(this).Handle;

            RegisterHotKey(_hwnd, HOTKEY_ID, MOD_CONTROL | MOD_ALT, VK_P);
            var hwndSource = HwndSource.FromHwnd(_hwnd);
            if (hwndSource != null) hwndSource.AddHook(WndProc);
            core.SetVirtualHostNameToFolderMapping("app.local", _webDir, CoreWebView2HostResourceAccessKind.Allow);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.WebMessageReceived += OnWebMessage;
            core.NavigationCompleted += async (s, a) =>
            {
                Topmost = _state.Topmost;
                await core.ExecuteScriptAsync($"window.__setTopmost && window.__setTopmost({(_state.Topmost ? "true" : "false")});");
                await core.ExecuteScriptAsync($"window.__setFollow && window.__setFollow({(_follow ? "true" : "false")});");
                await core.ExecuteScriptAsync($"window.__setAutoOpen && window.__setAutoOpen({(_state.AutoOpenLast ? "true" : "false")});");
                TryAutoLoadLast();
            };

            Topmost = _state.Topmost;
            Web.Source = new Uri("https://app.local/index.html?v=pin1");
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;
                var t = root.GetProperty("t").GetString();
                switch (t)
                {
                    case "drag":
                        NativeWindowDrag();
                        RecomputePinOffset();
                        break;
                    case "pinpick":
                        StartPinPick();
                        break;
                    case "open":
                        OpenFile();
                        break;
                    case "exit":
                        Close();
                        break;
                    case "topmost":
                        _state.Topmost = root.GetProperty("v").GetBoolean();
                        Topmost = _state.Topmost;
                        SaveState();
                        break;
                    case "follow":
                        _follow = root.GetProperty("v").GetBoolean();
                        _state.Follow = _follow;
                        if (!_follow) ApplyBackground(255, 255, 255);
                        SaveState();
                        break;
                    case "autoopen":
                        _state.AutoOpenLast = root.GetProperty("v").GetBoolean();
                        SaveState();
                        break;
                    case "state":
                        SaveFileState(root.GetProperty("data"));
                        break;
                }
            }
            catch { }
        }

        private void TryAutoLoadLast()
        {
            if (_autoLoadTried) return;
            _autoLoadTried = true;
            if (!_state.AutoOpenLast || _currentPath != null) return;
            var last = GetLastBookPath();
            if (last != null) LoadBook(last);
        }

        private string GetLastBookPath()
        {
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (var kv in _state.Files)
            {
                if (kv.Value == null || kv.Value.LastOpened == null) continue;
                if (kv.Value.LastOpened.Value > bestTime && File.Exists(kv.Key))
                {
                    bestTime = kv.Value.LastOpened.Value;
                    best = kv.Key;
                }
            }
            return best;
        }

        private void SampleBackground()
        {
            if (!_follow || _hwnd == IntPtr.Zero) return;
            if (WindowState == WindowState.Minimized) return;

            GetWindowRect(_hwnd, out var r);
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return;

            long sr = 0, sg = 0, sb = 0, n = 0;
            int pad = 3, step = 10;
            try
            {
                for (int x = r.Left; x <= r.Right; x += step)
                {
                    SamplePoint(dc, x, r.Top - pad, ref sr, ref sg, ref sb, ref n);
                    SamplePoint(dc, x, r.Bottom + pad, ref sr, ref sg, ref sb, ref n);
                }
                for (int y = r.Top; y <= r.Bottom; y += step)
                {
                    SamplePoint(dc, r.Left - pad, y, ref sr, ref sg, ref sb, ref n);
                    SamplePoint(dc, r.Right + pad, y, ref sr, ref sg, ref sb, ref n);
                }
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }

            if (n == 0) return;
            ApplyBackground((int)(sr / n), (int)(sg / n), (int)(sb / n));
        }

        private static void SamplePoint(IntPtr dc, int x, int y, ref long sr, ref long sg, ref long sb, ref long n)
        {
            uint c = GetPixel(dc, x, y);
            if (c == 0xFFFFFFFF) return;
            sr += c & 0xFF;
            sg += (c >> 8) & 0xFF;
            sb += (c >> 16) & 0xFF;
            n++;
        }

        private void ApplyBackground(int r, int g, int b)
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)r, (byte)g, (byte)b));
            brush.Freeze();
            Background = brush;
            if (RootGrid != null) RootGrid.Background = brush;
            if (Web != null) Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(r, g, b);

            double lum = 0.299 * r + 0.587 * g + 0.114 * b;
            string fg = lum < 120 ? "#f2f2f2" : "#222222";
            string hex = "#" + r.ToString("X2") + g.ToString("X2") + b.ToString("X2");
            try
            {
                _ = Web?.CoreWebView2?.ExecuteScriptAsync(
                    "document.documentElement.style.setProperty('--bg','" + hex + "');" +
                    "document.documentElement.style.setProperty('--fg','" + fg + "');");
            }
            catch { }
        }

        private void NativeWindowDrag()
        {
            if (_hwnd == IntPtr.Zero) return;
            bool wasPinned = _pinHwnd != IntPtr.Zero;
            if (wasPinned) _pinSuspend = true;
            try
            {
                ReleaseCapture();
                SendMessage(_hwnd, 0xA1 /*WM_NCLBUTTONDOWN*/, (IntPtr)2 /*HTCAPTION*/, IntPtr.Zero);
            }
            catch { }
            finally
            {
                if (wasPinned) _pinSuspend = false;
            }
        }

        private void StartWindowDrag()
        {
            if (_hwnd == IntPtr.Zero) return;
            if (!GetCursorPos(out _dragStartCursor)) return;
            GetWindowRect(_hwnd, out _dragStartRect);

            if (_dragTimer == null)
            {
                _dragTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _dragTimer.Tick += DragTick;
            }
            _dragTimer.Start();
        }

        private void DragTick(object sender, EventArgs e)
        {
            if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                _dragTimer.Stop();
                return;
            }
            if (!GetCursorPos(out var p)) return;
            int dx = p.X - _dragStartCursor.X;
            int dy = p.Y - _dragStartCursor.Y;
            SetWindowPos(_hwnd, IntPtr.Zero,
                _dragStartRect.Left + dx, _dragStartRect.Top + dy,
                0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        // ---------------- 钉住目标窗口（owned window 悬浮跟随） ----------------
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
            {
                TogglePinForeground();
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void TogglePinForeground()
        {
            if (_pinHwnd != IntPtr.Zero) { Unpin(); return; }
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _hwnd) return;
            PinTo(fg);
        }

        private void StartPinPick()
        {
            if (_pinHwnd != IntPtr.Zero) { Unpin(); return; }
            if (_pinCountdown != null) _pinCountdown.Stop();
            _pinPickDeadline = DateTime.Now.AddSeconds(5);
            SetPinPrompt("请点一下目标窗口…");
            if (_pinCountdown == null)
            {
                _pinCountdown = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                _pinCountdown.Tick += PinPickTick;
            }
            _pinCountdown.Start();
        }

        private void PinPickTick(object sender, EventArgs e)
        {
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != _hwnd && IsWindow(fg))
            {
                _pinCountdown.Stop();
                PinTo(fg);
                return;
            }
            if (DateTime.Now > _pinPickDeadline)
            {
                _pinCountdown.Stop();
                SetPinState(false);
            }
        }

        private void PinTo(IntPtr target)
        {
            if (target == IntPtr.Zero || target == _hwnd || !IsWindow(target)) return;

            GetWindowRect(_hwnd, out var self);
            GetWindowRect(target, out var tr);
            _pinOffsetX = self.Left - tr.Left;
            _pinOffsetY = self.Top - tr.Top;

            _pinHwnd = target;
            _pinWasTopmost = Topmost;
            _pinHidden = false;
            _pinSuspend = false;
            _pinPosValid = false;
            Topmost = false;
            SetWindowPos(_hwnd, IntPtr.Zero, self.Left, self.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

            if (_pinTimer == null)
            {
                _pinTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _pinTimer.Tick += PinFollowTick;
            }
            _pinTimer.Start();
            SetPinState(true);
        }

        private void Unpin()
        {
            if (_pinTimer != null) _pinTimer.Stop();
            if (_pinCountdown != null) _pinCountdown.Stop();
            if (_pinHidden)
            {
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                _pinHidden = false;
            }
            _pinHwnd = IntPtr.Zero;
            _pinPosValid = false;
            Topmost = _pinWasTopmost;
            SetPinState(false);
        }

        private void PinFollowTick(object sender, EventArgs e)
        {
            if (_pinHwnd == IntPtr.Zero) { if (_pinTimer != null) _pinTimer.Stop(); return; }
            if (_pinSuspend) return;
            if (!IsWindow(_pinHwnd)) { Unpin(); return; }

            if (IsIconic(_pinHwnd))
            {
                if (!_pinHidden) { ShowWindow(_hwnd, SW_HIDE); _pinHidden = true; }
                return;
            }
            if (_pinHidden) { ShowWindow(_hwnd, SW_SHOWNOACTIVATE); _pinHidden = false; _pinPosValid = false; }

            GetWindowRect(_pinHwnd, out var r);
            if (!_pinPosValid || r.Left != _lastPinRect.Left || r.Top != _lastPinRect.Top)
            {
                _lastPinRect = r;
                _pinPosValid = true;
                SetWindowPos(_hwnd, IntPtr.Zero,
                    r.Left + _pinOffsetX, r.Top + _pinOffsetY,
                    0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }

            // 目标在前台 → 临时置顶压住它；切到别的程序 → 取消置顶，不压别人
            bool active = IsTargetActive(_pinHwnd);
            if (Topmost != active) Topmost = active;
        }

        private static bool IsTargetActive(IntPtr target)
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            if (fg == target) return true;
            if (GetAncestor(fg, GA_ROOT) == target) return true;
            if (GetWindow(fg, GW_OWNER) == target) return true;
            return false;
        }

        private void RecomputePinOffset()
        {
            if (_pinHwnd == IntPtr.Zero) return;
            GetWindowRect(_hwnd, out var self);
            GetWindowRect(_pinHwnd, out var tr);
            _pinOffsetX = self.Left - tr.Left;
            _pinOffsetY = self.Top - tr.Top;
            _pinPosValid = false;
        }

        private void SetPinState(bool pinned)
        {
            try
            {
                _ = Web?.CoreWebView2?.ExecuteScriptAsync(
                    $"window.__setPinState && window.__setPinState({(pinned ? "true" : "false")});");
            }
            catch { }
        }

        private void SetPinPrompt(string text)
        {
            try
            {
                _ = Web?.CoreWebView2?.ExecuteScriptAsync(
                    "window.__setPinPrompt && window.__setPinPrompt(" + JsonSerializer.Serialize(text) + ");");
            }
            catch { }
        }

        private static void SetOwner(IntPtr hwnd, IntPtr owner)
        {
            SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, owner);
        }

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr hdc, int x, int y);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int GWLP_HWNDPARENT = -8;
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID = 1;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint VK_P = 0x50;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint GA_ROOT = 2;
        private const uint GW_OWNER = 4;

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)] private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        {
            return IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        private void OpenFile()
        {
            var dlg = new OpenFileDialog
            {
                Title = "打开电子书",
                Filter = "电子书 (*.txt;*.epub)|*.txt;*.epub|文本 (*.txt)|*.txt|EPUB (*.epub)|*.epub|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) == true)
                LoadBook(dlg.FileName);
        }

        private void LoadBook(string path)
        {
            try
            {
                Book book = path.EndsWith(".epub", StringComparison.OrdinalIgnoreCase)
                    ? EpubParser.Parse(path)
                    : TxtParser.Parse(path);

                book.Meta.Path = path;
                if (string.IsNullOrEmpty(book.Meta.Title))
                    book.Meta.Title = Path.GetFileNameWithoutExtension(path);

                if (!_state.Files.TryGetValue(path, out var fs))
                {
                    fs = new FileState();
                    _state.Files[path] = fs;
                }
                book.Resume = new Resume
                {
                    Progress = fs.Progress,
                    Speed = fs.Speed,
                    FontSize = fs.FontSize,
                    LastChapterId = fs.LastChapterId
                };

                _currentPath = path;
                string json = JsonSerializer.Serialize(book, JOpt);
                _ = Web.CoreWebView2.ExecuteScriptAsync($"window.__loadBook({json});");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开文件：\n" + ex.Message, "打开失败");
            }
        }

        private void SaveFileState(JsonElement data)
        {
            try
            {
                string path = data.TryGetProperty("path", out var p) ? p.GetString() : null;
                if (string.IsNullOrEmpty(path)) path = _currentPath;
                if (string.IsNullOrEmpty(path)) return;

                if (!_state.Files.TryGetValue(path, out var fs))
                {
                    fs = new FileState();
                    _state.Files[path] = fs;
                }
                if (data.TryGetProperty("progress", out var pr) && pr.ValueKind == JsonValueKind.Number) fs.Progress = pr.GetDouble();
                if (data.TryGetProperty("speed", out var sp) && sp.ValueKind == JsonValueKind.Number) fs.Speed = sp.GetInt32();
                if (data.TryGetProperty("fontSize", out var fo) && fo.ValueKind == JsonValueKind.Number) fs.FontSize = fo.GetInt32();
                if (data.TryGetProperty("lastChapterId", out var lc) && lc.ValueKind == JsonValueKind.String) fs.LastChapterId = lc.GetString();
                fs.LastOpened = DateTime.Now;
                SaveState();
            }
            catch { }
        }

        // ---------- 状态持久化 ----------

        private void LoadState()
        {
            try
            {
                if (File.Exists(_statePath))
                {
                    var json = File.ReadAllText(_statePath, Encoding.UTF8);
                    _state = JsonSerializer.Deserialize<AppState>(json, JOpt) ?? new AppState();
                }
            }
            catch { _state = new AppState(); }
        }

        private void SaveState()
        {
            try
            {
                _state.Window = new WindowGeom
                {
                    X = Left,
                    Y = Top,
                    Width = Width,
                    Height = Height
                };
                File.WriteAllText(_statePath, JsonSerializer.Serialize(_state, JOpt), Encoding.UTF8);
            }
            catch { }
        }

        private void ApplyGeometry()
        {
            var g = _state.Window;
            if (g == null) { CenterOnScreen(); return; }

            Width = Math.Max(MinWidth, g.Width);
            Height = Math.Max(MinHeight, g.Height);
            Left = g.X;
            Top = g.Y;

            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vRight = vLeft + SystemParameters.VirtualScreenWidth;
            var vBottom = vTop + SystemParameters.VirtualScreenHeight;
            if (Left < vLeft - 20 || Top < vTop - 20 || Left > vRight - 60 || Top > vBottom - 60)
                CenterOnScreen();
        }

        private void CenterOnScreen()
        {
            var wa = SystemParameters.WorkArea;
            Left = (wa.Width - Width) / 2 + wa.Left;
            Top = (wa.Height - Height) / 2 + wa.Top;
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_pinTimer != null) _pinTimer.Stop();
            if (_pinCountdown != null) _pinCountdown.Stop();
            if (_hwnd != IntPtr.Zero)
            {
                UnregisterHotKey(_hwnd, HOTKEY_ID);
                _pinHwnd = IntPtr.Zero;
            }
            SaveState();
        }
    }

    // ================= 数据模型 =================

    public class AppState
    {
        public WindowGeom Window { get; set; }
        public bool Topmost { get; set; } = true;
        public bool Follow { get; set; } = true;
        public bool AutoOpenLast { get; set; } = true;
        public string Theme { get; set; } = "sepia";
        public Dictionary<string, FileState> Files { get; set; } = new Dictionary<string, FileState>();
    }

    public class WindowGeom
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; } = 420;
        public double Height { get; set; } = 620;
    }

    public class FileState
    {
        public double Progress { get; set; }
        public int Speed { get; set; } = 30;
        public int FontSize { get; set; } = 13;
        public string LastChapterId { get; set; }
        public DateTime? LastOpened { get; set; }
    }

    public class Book
    {
        public Meta Meta { get; set; } = new Meta();
        public List<Chapter> Chapters { get; set; } = new List<Chapter>();
        public List<TocItem> Toc { get; set; } = new List<TocItem>();
        public Resume Resume { get; set; } = new Resume();
    }

    public class Meta
    {
        public string Title { get; set; }
        public string Type { get; set; }
        public string Path { get; set; }
    }

    public class Chapter
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Src { get; set; }
        public string Html { get; set; }
    }

    public class TocItem
    {
        public string Title { get; set; }
        public string Target { get; set; }
        public int Level { get; set; }
    }

    public class Resume
    {
        public double Progress { get; set; }
        public int Speed { get; set; } = 30;
        public int FontSize { get; set; } = 13;
        public string LastChapterId { get; set; }
    }

    // ================= 工具 =================

    internal static class TextUtil
    {
        public static string Esc(string s)
        {
            if (s == null) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        public static string ReadTextSmart(string path)
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

            var strictUtf8 = new UTF8Encoding(false, true);
            try { return strictUtf8.GetString(bytes); } catch { }

            foreach (var name in new[] { "GB18030", "GBK" })
            {
                try { return Encoding.GetEncoding(name).GetString(bytes); } catch { }
            }
            return Encoding.UTF8.GetString(bytes);
        }
    }

    // ================= TXT =================

    internal static class TxtParser
    {
        private static readonly Regex HeadRe = new Regex(
            @"^\s*(第[一二三四五六七八九十百千零〇两0-9]+[章节卷回篇部集]|序章|序言|楔子|引子|后记|尾声|番外|(Chapter|CHAPTER)\s+[0-9IVXLCDM]+|[0-9]{1,4}\s*[\.、．]\s*\S)",
            RegexOptions.Compiled);

        public static Book Parse(string path)
        {
            string text = TextUtil.ReadTextSmart(path)
                .Replace("\r\n", "\n").Replace("\r", "\n");
            var lines = text.Split('\n');

            var heads = new List<int>();
            for (int i = 0; i < lines.Length; i++)
            {
                var l = lines[i].Trim();
                if (l.Length > 0 && l.Length <= 40 && HeadRe.IsMatch(l))
                    heads.Add(i);
            }

            var book = new Book();
            book.Meta.Type = "txt";
            book.Meta.Title = Path.GetFileNameWithoutExtension(path);

            if (heads.Count >= 2)
            {
                for (int k = 0; k < heads.Count; k++)
                {
                    int start = heads[k];
                    int end = (k + 1 < heads.Count) ? heads[k + 1] : lines.Length;
                    string title = lines[start].Trim();
                    string body = string.Join("\n", lines.Skip(start + 1).Take(end - start - 1));
                    var ch = new Chapter
                    {
                        Id = "ch" + k,
                        Title = title,
                        Html = BodyToHtml(title, body)
                    };
                    book.Chapters.Add(ch);
                    book.Toc.Add(new TocItem { Title = title, Target = ch.Id, Level = 0 });
                }
            }
            else
            {
                string plain = text.Trim();
                int frag = 3000, idx = 0, n = 1;
                while (idx < plain.Length)
                {
                    string part = plain.Substring(idx, Math.Min(frag, plain.Length - idx));
                    var ch = new Chapter
                    {
                        Id = "frag" + n,
                        Title = "片段 " + n,
                        Html = BodyToHtml("", part)
                    };
                    book.Chapters.Add(ch);
                    book.Toc.Add(new TocItem { Title = "片段 " + n, Target = ch.Id, Level = 0 });
                    idx += frag;
                    n++;
                }
            }
            return book;
        }

        private static string BodyToHtml(string title, string body)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(title))
                sb.Append("<h2>").Append(TextUtil.Esc(title)).Append("</h2>");

            foreach (var p in body.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var t = p.Trim();
                if (t.Length == 0) continue;
                sb.Append("<p>").Append(TextUtil.Esc(t).Replace("\n", "<br>")).Append("</p>");
            }
            return sb.ToString();
        }
    }

    // ================= EPUB =================

    internal static class EpubParser
    {
        public static Book Parse(string path)
        {
            var book = new Book();
            book.Meta.Type = "epub";
            book.Meta.Title = Path.GetFileNameWithoutExtension(path);

            using var zip = ZipFile.OpenRead(path);

            string container = ReadEntry(zip, "META-INF/container.xml");
            if (container == null) throw new Exception("不是有效的 EPUB（缺少 container.xml）");

            var cx = XDocument.Parse(container);
            string opfPath = cx.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "rootfile")?
                .Attribute("full-path")?.Value;
            if (string.IsNullOrEmpty(opfPath)) throw new Exception("缺少 OPF 清单");

            string opfContent = ReadEntry(zip, opfPath);
            if (opfContent == null) throw new Exception("无法读取 OPF");

            var opf = XDocument.Parse(opfContent);
            string opfDir = GetDir(opfPath);

            var manifest = new Dictionary<string, ManifestItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in opf.Descendants().Where(e => e.Name.LocalName == "item"))
            {
                var id = it.Attribute("id")?.Value;
                var href = it.Attribute("href")?.Value;
                if (id == null || href == null) continue;
                manifest[id] = new ManifestItem
                {
                    Href = href,
                    Media = it.Attribute("media-type")?.Value ?? "",
                    Props = it.Attribute("properties")?.Value ?? ""
                };
            }

            var spineIds = opf.Descendants()
                .Where(e => e.Name.LocalName == "itemref")
                .Select(e => e.Attribute("idref")?.Value)
                .Where(x => !string.IsNullOrEmpty(x))
                .ToList();

            var hrefToChapter = new Dictionary<string, Chapter>(StringComparer.OrdinalIgnoreCase);
            int idx = 0;
            foreach (var sid in spineIds)
            {
                if (!manifest.TryGetValue(sid, out var mi)) continue;
                if (!mi.Media.Contains("html", StringComparison.OrdinalIgnoreCase)) continue;

                string full = CleanPath(CombineZip(opfDir, mi.Href));
                string content = ReadEntry(zip, full);
                if (content == null) continue;

                idx++;
                var ch = new Chapter
                {
                    Id = "ch" + idx,
                    Title = "",
                    Src = full,
                    Html = SanitizeHtml(content)
                };
                book.Chapters.Add(ch);
                hrefToChapter[full] = ch;
                hrefToChapter[mi.Href] = ch;
            }

            var rawToc = ParseToc(zip, manifest, opfDir);
            foreach (var t in rawToc)
            {
                if (t.Target != null && hrefToChapter.TryGetValue(t.Target, out var ch))
                {
                    t.Target = ch.Id;
                    book.Toc.Add(t);
                }
            }

            if (book.Toc.Count == 0)
            {
                for (int i = 0; i < book.Chapters.Count; i++)
                {
                    var ch = book.Chapters[i];
                    book.Toc.Add(new TocItem
                    {
                        Title = string.IsNullOrEmpty(ch.Title) ? ("章节 " + (i + 1)) : ch.Title,
                        Target = ch.Id,
                        Level = 0
                    });
                }
            }
            return book;
        }

        private static List<TocItem> ParseToc(ZipArchive zip, Dictionary<string, ManifestItem> manifest, string opfDir)
        {
            var result = new List<TocItem>();

            // EPUB3 nav
            var navItem = manifest.Values.FirstOrDefault(v => v.Props.Contains("nav"));
            if (navItem != null)
            {
                string navPath = CleanPath(CombineZip(opfDir, navItem.Href));
                string navContent = ReadEntry(zip, navPath);
                if (navContent != null)
                {
                    try
                    {
                        var navDoc = XDocument.Parse(navContent);
                        var navEl = navDoc.Descendants().FirstOrDefault(e =>
                                e.Name.LocalName == "nav" &&
                                e.Attributes().Any(a => a.Name.LocalName == "type" && a.Value.Contains("toc")))
                            ?? navDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "nav");

                        if (navEl != null)
                        {
                            string navDir = GetDir(navPath);
                            foreach (var a in navEl.Descendants().Where(e => e.Name.LocalName == "a"))
                            {
                                var href = a.Attribute("href")?.Value;
                                if (string.IsNullOrEmpty(href)) continue;
                                int hash = href.IndexOf('#');
                                string target = hash >= 0 ? href.Substring(0, hash) : href;
                                if (string.IsNullOrEmpty(target)) continue;
                                int level = a.Ancestors().Count(x => x.Name.LocalName == "ol");
                                result.Add(new TocItem
                                {
                                    Title = a.Value.Trim(),
                                    Target = CleanPath(CombineZip(navDir, target)),
                                    Level = level
                                });
                            }
                        }
                    }
                    catch { }
                }
                if (result.Count > 0) return result;
            }

            // EPUB2 ncx
            var ncxItem = manifest.Values.FirstOrDefault(v => v.Media.Contains("dtbncx", StringComparison.OrdinalIgnoreCase));
            if (ncxItem != null)
            {
                string ncxPath = CleanPath(CombineZip(opfDir, ncxItem.Href));
                string ncx = ReadEntry(zip, ncxPath);
                if (ncx != null)
                {
                    try
                    {
                        var doc = XDocument.Parse(ncx);
                        string ncxDir = GetDir(ncxPath);
                        var navMap = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "navMap");
                        if (navMap != null) WalkNcx(navMap, 0, ncxDir, result);
                    }
                    catch { }
                }
            }
            return result;
        }

        private static void WalkNcx(XElement parent, int level, string baseDir, List<TocItem> result)
        {
            foreach (var np in parent.Elements().Where(e => e.Name.LocalName == "navPoint"))
            {
                var label = np.Elements().FirstOrDefault(e => e.Name.LocalName == "navLabel")?
                    .Elements().FirstOrDefault(e => e.Name.LocalName == "text")?.Value;
                var src = np.Elements().FirstOrDefault(e => e.Name.LocalName == "content")?
                    .Attribute("src")?.Value;
                if (!string.IsNullOrEmpty(src))
                {
                    int hash = src.IndexOf('#');
                    string target = hash >= 0 ? src.Substring(0, hash) : src;
                    result.Add(new TocItem
                    {
                        Title = label?.Trim() ?? "",
                        Target = CleanPath(CombineZip(baseDir, target)),
                        Level = level
                    });
                }
                WalkNcx(np, level + 1, baseDir, result);
            }
        }

        private static string SanitizeHtml(string html)
        {
            html = Regex.Replace(html, @"<script[\s\S]*?</script>", "", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<style[\s\S]*?</style>", "", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<head[\s\S]*?</head>", "", RegexOptions.IgnoreCase);

            var body = Regex.Match(html, @"<body[^>]*>([\s\S]*)</body>", RegexOptions.IgnoreCase);
            if (body.Success) html = body.Groups[1].Value;

            html = Regex.Replace(html, @"<img[^>]*>", "", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<svg[\s\S]*?</svg>", "", RegexOptions.IgnoreCase);

            // 去除允许标签上的属性
            html = Regex.Replace(html,
                @"<(p|h[1-6]|blockquote|strong|em|br)(\s[^>]*)?>",
                "<$1>", RegexOptions.IgnoreCase);

            // 移除除允许标签外的所有标签（保留其文本内容）
            html = Regex.Replace(html,
                @"<(?!/?(p|h[1-6]|blockquote|strong|em|br)\b)[^>]+>",
                "", RegexOptions.IgnoreCase);

            // b/i 归一
            html = Regex.Replace(html, @"</?b>", m => m.Value.StartsWith("</") ? "</strong>" : "<strong>", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</?i>", m => m.Value.StartsWith("</") ? "</em>" : "<em>", RegexOptions.IgnoreCase);

            return html.Trim();
        }

        private class ManifestItem
        {
            public string Href { get; set; }
            public string Media { get; set; }
            public string Props { get; set; }
        }

        private static string ReadEntry(ZipArchive zip, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var e = zip.GetEntry(name)
                    ?? zip.Entries.FirstOrDefault(x => string.Equals(x.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (e == null) return null;
            using var s = e.Open();
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd();
        }

        private static string CombineZip(string baseDir, string href)
        {
            href = href.Replace('\\', '/');
            if (href.StartsWith("/")) href = href.TrimStart('/');
            if (string.IsNullOrEmpty(baseDir)) return href;
            return baseDir.TrimEnd('/') + "/" + href;
        }

        private static string CleanPath(string p)
        {
            p = p.Replace('\\', '/');
            var parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var stack = new List<string>();
            foreach (var part in parts)
            {
                if (part == ".") continue;
                if (part == "..")
                {
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                stack.Add(part);
            }
            return string.Join("/", stack);
        }

        private static string GetDir(string path)
        {
            int i = path.LastIndexOf('/');
            return i < 0 ? "" : path.Substring(0, i);
        }
    }
}
