using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Microsoft.Win32;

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

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 0x0002;
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_TOGGLE_SHELF = 0x4449;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_NOREPEAT = 0x4000;
        private const uint VK_D = 0x44;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        private const int MAX_MESSAGE_BYTES = 40 * 1024 * 1024;

        private static readonly object WriteLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly BgWorkerManager BgWorker = new BgWorkerManager();
        private static string CurrentBgMode = "original";
        private static string CurrentEnhanceMode = "off";
        private static string CurrentWatermarkMode = "off";
        private static string CurrentOutputFormat = "png";
        private static string CurrentShortcut = "Ctrl+Alt+D";
        private static uint CurrentHotKeyMods = MOD_CONTROL | MOD_ALT;
        private static uint CurrentHotKeyVk = VK_D;
        private static string CurrentThemeMode = "auto";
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

#if DEBUG
            int[] chk = ViewRectToImageRect(new Rectangle(10, 10, 20, 10), new Rectangle(0, 0, 100, 50), new Size(400, 200));
            Debug.Assert(chk[0] == 40 && chk[1] == 40 && chk[2] == 80 && chk[3] == 40, "ViewRectToImageRect self-check");
#endif
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ApplicationExit += delegate
            {
                BgWorker.Shutdown();
            };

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
                BgWorker.Shutdown();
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

        internal static string NormalizeBgMode(string mode)
        {
            if (string.IsNullOrEmpty(mode))
            {
                return "original";
            }
            string clean = mode.Trim().ToLowerInvariant();
            if (clean == "white" || clean == "transparent")
            {
                return clean;
            }
            return "original";
        }

        internal static string NormalizeEnhanceMode(string mode)
        {
            if (string.IsNullOrEmpty(mode))
            {
                return "off";
            }
            string clean = mode.Trim().ToLowerInvariant();
            if (clean == "1x" || clean == "2x" || clean == "4x")
            {
                return clean;
            }
            return "off";
        }

        internal static string NormalizeWatermarkMode(string mode)
        {
            return (mode != null && mode.Trim().ToLowerInvariant() == "auto") ? "auto" : "off";
        }

        internal static string NormalizeOutputFormat(string format)
        {
            return (format != null && format.Trim().ToLowerInvariant() == "svg") ? "svg" : "png";
        }

        internal static string NormalizeThemeMode(string mode)
        {
            if (string.IsNullOrEmpty(mode))
            {
                return "auto";
            }
            string clean = mode.Trim().ToLowerInvariant();
            if (clean == "dark" || clean == "light")
            {
                return clean;
            }
            return "auto";
        }

        internal static bool ResolveIsLightTheme(string mode)
        {
            string norm = NormalizeThemeMode(mode);
            if (norm == "light")
            {
                return true;
            }
            if (norm == "dark")
            {
                return false;
            }
            try
            {
                object val = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme",
                    0);
                if (val != null)
                {
                    return Convert.ToInt32(val) == 1;
                }
            }
            catch (Exception)
            {
                // Default to dark theme if registry read fails
            }
            return false;
        }

        internal static bool IsLightTheme
        {
            get { return ResolveIsLightTheme(CurrentThemeMode); }
        }

        internal static Color GetThemeSurfaceColor()
        {
            return IsLightTheme
                ? Color.FromArgb(255, 243, 245, 250)
                : Color.FromArgb(255, 18, 20, 27);
        }

        private static void NotifyChromeBgModeChanged(string mode)
        {
            try
            {
                Dictionary<string, object> evt = new Dictionary<string, object>();
                evt["type"] = "BG_MODE_CHANGED";
                evt["bgMode"] = NormalizeBgMode(mode);
                SendResponse(evt);
            }
            catch (Exception)
            {
                // Ignore if stdout pipe is closed
            }
        }

        private static void NotifyChromeEnhanceModeChanged(string mode)
        {
            try
            {
                Dictionary<string, object> evt = new Dictionary<string, object>();
                evt["type"] = "ENHANCE_MODE_CHANGED";
                evt["enhanceMode"] = NormalizeEnhanceMode(mode);
                SendResponse(evt);
            }
            catch (Exception)
            {
                // Ignore if stdout pipe is closed
            }
        }

        private static void NotifyChromeWatermarkModeChanged(string mode)
        {
            try
            {
                Dictionary<string, object> evt = new Dictionary<string, object>();
                evt["type"] = "WATERMARK_MODE_CHANGED";
                evt["watermarkMode"] = NormalizeWatermarkMode(mode);
                SendResponse(evt);
            }
            catch (Exception)
            {
                // Ignore if stdout pipe is closed
            }
        }

        private static void NotifyChromeOutputFormatChanged(string format)
        {
            try
            {
                Dictionary<string, object> evt = new Dictionary<string, object>();
                evt["type"] = "OUTPUT_FORMAT_CHANGED";
                evt["outputFormat"] = NormalizeOutputFormat(format);
                SendResponse(evt);
            }
            catch (Exception)
            {
                // Ignore if stdout pipe is closed
            }
        }

        private static string GetBgWorkerScriptPath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bg_worker.py");
        }

        private static string FindPythonExecutable()
        {
            string envPy = Environment.GetEnvironmentVariable("DRAGIMAGE_PYTHON");
            if (!string.IsNullOrEmpty(envPy) && File.Exists(envPy))
            {
                return envPy;
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                string venvPy = Path.Combine(userProfile, ".dragimage\\venv\\Scripts\\python.exe");
                if (File.Exists(venvPy))
                {
                    return venvPy;
                }
            }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localApp))
            {
                string[] patterns = new string[]
                {
                    Path.Combine(localApp, "Python"),
                    Path.Combine(localApp, "Programs\\Python")
                };
                string[] dirMasks = new string[] { "pythoncore-*", "Python*" };
                for (int p = 0; p < patterns.Length; p++)
                {
                    if (Directory.Exists(patterns[p]))
                    {
                        try
                        {
                            string[] dirs = Directory.GetDirectories(patterns[p], dirMasks[p]);
                            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                            for (int i = dirs.Length - 1; i >= 0; i--)
                            {
                                string candidate = Path.Combine(dirs[i], "python.exe");
                                if (File.Exists(candidate))
                                {
                                    return candidate;
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // Ignore inaccessible folders
                        }
                    }
                }
            }

            try
            {
                string[] rootDirs = Directory.GetDirectories("C:\\", "Python*");
                Array.Sort(rootDirs, StringComparer.OrdinalIgnoreCase);
                for (int i = rootDirs.Length - 1; i >= 0; i--)
                {
                    string candidate = Path.Combine(rootDirs[i], "python.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception)
            {
                // Ignore inaccessible root dirs
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                string[] entries = pathEnv.Split(';');
                for (int i = 0; i < entries.Length; i++)
                {
                    string dir = entries[i].Trim().Trim('"');
                    if (string.IsNullOrEmpty(dir)) continue;
                    if (dir.IndexOf("\\WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    try
                    {
                        string candidate = Path.Combine(dir, "python.exe");
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore invalid PATH entry
                    }
                }
            }

            return null;
        }

        private static readonly object AiCheckLock = new object();
        private static string _cachedPyPath;
        private static bool _cachedDepsReady;
        private static DateTime _lastAiCheckUtc = DateTime.MinValue;

        internal static void InvalidateAiCache()
        {
            lock (AiCheckLock)
            {
                _cachedPyPath = null;
                _cachedDepsReady = false;
                _lastAiCheckUtc = DateTime.MinValue;
            }
        }

        internal static void CheckAiReadiness(bool forceRefresh, out bool pythonInstalled, out bool depsReady)
        {
            string py = FindPythonExecutable();
            string script = GetBgWorkerScriptPath();
            pythonInstalled = !string.IsNullOrEmpty(py);
            if (!pythonInstalled || !File.Exists(script))
            {
                depsReady = false;
                return;
            }

            lock (AiCheckLock)
            {
                if (!forceRefresh && string.Equals(_cachedPyPath, py, StringComparison.OrdinalIgnoreCase))
                {
                    if (_cachedDepsReady || (DateTime.UtcNow - _lastAiCheckUtc).TotalSeconds < 15.0)
                    {
                        depsReady = _cachedDepsReady;
                        return;
                    }
                }
            }

            bool ok = false;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = py;
                psi.Arguments = "\"" + script + "\" --check";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        p.WaitForExit(3000);
                        ok = p.HasExited && p.ExitCode == 0;
                        if (!p.HasExited)
                        {
                            try { p.Kill(); } catch (Exception) { }
                        }
                    }
                }
            }
            catch (Exception)
            {
                ok = false;
            }

            lock (AiCheckLock)
            {
                _cachedPyPath = py;
                _cachedDepsReady = ok;
                _lastAiCheckUtc = DateTime.UtcNow;
            }
            depsReady = ok;
        }

        internal static bool IsBgAvailable()
        {
            bool pyOk;
            bool depsOk;
            CheckAiReadiness(false, out pyOk, out depsOk);
            return depsOk;
        }

        private sealed class BgJob
        {
            public string Id;
            public string InputPath;
            public string OutputPath;
            public string Mode;
            public string EnhanceMode;
            public string WatermarkMode;
            public List<int[]> Regions;
            public string OutputFormat;
            // PNG preview the worker writes next to an SVG output
            public string PreviewPath;
            public string Engine;
            public volatile bool Cancelled;
            public DateTime StartedUtc;
            public Action OnStart;
            public Action<string, int> OnProgress;
            public Action<bool, string, string> OnComplete;
        }

        private sealed class BgWorkerManager
        {
            private readonly object _lock = new object();
            private readonly Queue<BgJob> _queue = new Queue<BgJob>();
            private Thread _thread;
            private bool _shuttingDown;
            private Process _proc;
            private StreamWriter _stdinWriter;
            private StreamReader _stdoutReader;
            private bool _modelReady;
            private double _avgSeconds = 3.0;
            private DateTime _lastActivityUtc = DateTime.UtcNow;

            public double EstimatedSeconds
            {
                get
                {
                    lock (_lock)
                    {
                        return _avgSeconds;
                    }
                }
            }

            public bool IsModelReady
            {
                get
                {
                    lock (_lock)
                    {
                        return _modelReady;
                    }
                }
            }

            public void Enqueue(BgJob job)
            {
                if (job == null) return;
                lock (_lock)
                {
                    if (_shuttingDown) return;
                    _queue.Enqueue(job);
                    if (_thread == null)
                    {
                        _thread = new Thread(WorkerLoop);
                        _thread.IsBackground = true;
                        _thread.Start();
                    }
                    Monitor.PulseAll(_lock);
                }
            }

            public void Shutdown()
            {
                lock (_lock)
                {
                    _shuttingDown = true;
                    while (_queue.Count > 0)
                    {
                        BgJob dropped = _queue.Dequeue();
                        dropped.Cancelled = true;
                    }
                    Monitor.PulseAll(_lock);
                }
                StopWorkerProcess();
            }

            private void WorkerLoop()
            {
                while (true)
                {
                    BgJob job = null;
                    lock (_lock)
                    {
                        while (_queue.Count == 0 && !_shuttingDown)
                        {
                            Monitor.Wait(_lock, 15000);
                            if (_queue.Count == 0 && !_shuttingDown && _proc != null)
                            {
                                if ((DateTime.UtcNow - _lastActivityUtc).TotalMinutes >= 5.0)
                                {
                                    StopWorkerProcess();
                                }
                            }
                        }
                        if (_shuttingDown)
                        {
                            break;
                        }
                        if (_queue.Count > 0)
                        {
                            job = _queue.Dequeue();
                        }
                    }

                    if (job == null || job.Cancelled)
                    {
                        continue;
                    }

                    ProcessOneJob(job);
                }

                StopWorkerProcess();
            }

            private bool EnsureWorkerStarted(BgJob job, out string errorMsg)
            {
                errorMsg = null;
                if (_proc != null && !_proc.HasExited && _stdinWriter != null && _stdoutReader != null)
                {
                    return true;
                }

                StopWorkerProcess();

                string pythonExe = FindPythonExecutable();
                string scriptPath = GetBgWorkerScriptPath();
                if (string.IsNullOrEmpty(pythonExe))
                {
                    errorMsg = "No se encontro Python instalado";
                    return false;
                }
                if (!File.Exists(scriptPath))
                {
                    errorMsg = "No se encontro bg_worker.py";
                    return false;
                }

                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = pythonExe;
                    psi.Arguments = "-u \"" + scriptPath + "\"";
                    psi.WorkingDirectory = Path.GetDirectoryName(scriptPath);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardInput = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.StandardOutputEncoding = Encoding.UTF8;
                    psi.StandardErrorEncoding = Encoding.UTF8;
                    psi.EnvironmentVariables["PYTHONUTF8"] = "1";
                    psi.EnvironmentVariables["ORT_LOGGING_LEVEL"] = "3";

                    Process proc = new Process();
                    proc.StartInfo = psi;
                    proc.ErrorDataReceived += delegate { /* Drain stderr so child never blocks */ };
                    proc.Start();
                    proc.BeginErrorReadLine();

                    _proc = proc;
                    _stdinWriter = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false));
                    _stdinWriter.AutoFlush = true;
                    _stdoutReader = proc.StandardOutput;
                    lock (_lock)
                    {
                        _modelReady = false;
                    }

                    if (job.OnProgress != null)
                    {
                        job.OnProgress("loading_model", 12);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    errorMsg = ex.Message;
                    StopWorkerProcess();
                    return false;
                }
            }

            private void ProcessOneJob(BgJob job)
            {
                if (job.OnStart != null)
                {
                    job.OnStart();
                }

                string startErr;
                if (!EnsureWorkerStarted(job, out startErr))
                {
                    if (job.OnComplete != null)
                    {
                        job.OnComplete(false, null, startErr);
                    }
                    return;
                }

                try
                {
                    Dictionary<string, object> req = new Dictionary<string, object>();
                    req["id"] = job.Id;
                    req["input"] = job.InputPath;
                    req["output"] = job.OutputPath;
                    req["mode"] = job.Mode;
                    req["enhance"] = string.IsNullOrEmpty(job.EnhanceMode) ? "off" : job.EnhanceMode;
                    req["watermark"] = NormalizeWatermarkMode(job.WatermarkMode);
                    req["regions"] = job.Regions ?? new List<int[]>();
                    req["format"] = NormalizeOutputFormat(job.OutputFormat);
                    string jsonLine = Json.Serialize(req);
                    _stdinWriter.WriteLine(jsonLine);
                    _lastActivityUtc = DateTime.UtcNow;

                    while (true)
                    {
                        string line = _stdoutReader.ReadLine();
                        if (line == null)
                        {
                            StopWorkerProcess();
                            if (job.OnComplete != null)
                            {
                                job.OnComplete(false, null, "El proceso de IA se cerro inesperadamente");
                            }
                            return;
                        }

                        if (string.IsNullOrEmpty(line.Trim()))
                        {
                            continue;
                        }

                        Dictionary<string, object> evt = null;
                        try
                        {
                            evt = Json.Deserialize<Dictionary<string, object>>(line);
                        }
                        catch (Exception)
                        {
                            continue;
                        }

                        string evtName = GetString(evt, "event");
                        if (evtName == "loading_model")
                        {
                            if (!job.Cancelled && job.OnProgress != null)
                            {
                                job.OnProgress("loading_model", 12);
                            }
                        }
                        else if (evtName == "ready")
                        {
                            lock (_lock)
                            {
                                _modelReady = true;
                            }
                            if (!job.Cancelled && job.OnProgress != null)
                            {
                                job.OnProgress("mask", 20);
                            }
                        }
                        else if (evtName == "progress")
                        {
                            if (GetString(evt, "id") == job.Id && !job.Cancelled && job.OnProgress != null)
                            {
                                int? pct = GetNullableInt(evt, "pct");
                                job.OnProgress(GetString(evt, "stage"), pct.HasValue ? pct.Value : 50);
                            }
                        }
                        else if (evtName == "done")
                        {
                            if (GetString(evt, "id") == job.Id)
                            {
                                bool ok = GetBool(evt, "ok", false);
                                string output = GetString(evt, "output");
                                string err = GetString(evt, "error");
                                job.PreviewPath = GetString(evt, "preview");
                                job.Engine = GetString(evt, "engine");
                                object elapsedObj;
                                if (ok && evt.TryGetValue("elapsed", out elapsedObj) && elapsedObj != null)
                                {
                                    try
                                    {
                                        double elapsed = Convert.ToDouble(elapsedObj);
                                        if (elapsed > 0.1)
                                        {
                                            lock (_lock)
                                            {
                                                _avgSeconds = (_avgSeconds * 0.6) + (elapsed * 0.4);
                                            }
                                        }
                                    }
                                    catch (Exception)
                                    {
                                        // Ignore invalid elapsed metric
                                    }
                                }
                                _lastActivityUtc = DateTime.UtcNow;
                                if (job.OnComplete != null)
                                {
                                    job.OnComplete(ok, output, err);
                                }
                                return;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    StopWorkerProcess();
                    if (job.OnComplete != null)
                    {
                        job.OnComplete(false, null, ex.Message);
                    }
                }
            }

            private void StopWorkerProcess()
            {
                try
                {
                    if (_stdinWriter != null)
                    {
                        try
                        {
                            _stdinWriter.WriteLine("{\"cmd\":\"quit\"}");
                        }
                        catch (Exception)
                        {
                            // Ignore pipe error
                        }
                        try { _stdinWriter.Close(); } catch (Exception) { }
                        _stdinWriter = null;
                    }
                    if (_stdoutReader != null)
                    {
                        try { _stdoutReader.Close(); } catch (Exception) { }
                        _stdoutReader = null;
                    }
                    if (_proc != null)
                    {
                        try
                        {
                            if (!_proc.HasExited)
                            {
                                if (!_proc.WaitForExit(900))
                                {
                                    _proc.Kill();
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // Ignore process cleanup error
                        }
                        try { _proc.Dispose(); } catch (Exception) { }
                        _proc = null;
                    }
                }
                finally
                {
                    lock (_lock)
                    {
                        _modelReady = false;
                    }
                }
            }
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
                    bool pyOk;
                    bool depsOk;
                    bool force = GetBool(msg, "forceCheck", false);
                    CheckAiReadiness(force, out pyOk, out depsOk);
                    Dictionary<string, object> pong = new Dictionary<string, object>();
                    pong["ok"] = true;
                    pong["type"] = "PONG";
                    pong["id"] = reqId;
                    pong["version"] = "2.0.0";
                    pong["bgMode"] = CurrentBgMode;
                    pong["enhanceMode"] = CurrentEnhanceMode;
                    pong["watermarkMode"] = CurrentWatermarkMode;
                    pong["outputFormat"] = CurrentOutputFormat;
                    pong["pythonInstalled"] = pyOk;
                    pong["bgAvailable"] = depsOk;
                    pong["hotKeyRegistered"] = (Shelf != null && Shelf.HotKeyRegistered);
                    pong["shortcut"] = CurrentShortcut;
                    pong["themeMode"] = CurrentThemeMode;
                    pong["effectiveTheme"] = IsLightTheme ? "light" : "dark";
                    SendResponse(pong);
                    return;
                }

                if (msgType == "INSTALL_AI_DEPS")
                {
                    InvalidateAiCache();
                    string scriptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "install-helper.ps1");
                    if (!File.Exists(scriptPath))
                    {
                        Dictionary<string, object> miss = new Dictionary<string, object>();
                        miss["ok"] = false;
                        miss["type"] = "AI_INSTALL_ERROR";
                        miss["id"] = reqId;
                        miss["error"] = "No se encontro install-helper.ps1";
                        SendResponse(miss);
                        return;
                    }
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo();
                        psi.FileName = "powershell.exe";
                        psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + scriptPath + "\" -AiOnly";
                        psi.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;
                        psi.UseShellExecute = true;
                        Process.Start(psi);

                        Dictionary<string, object> started = new Dictionary<string, object>();
                        started["ok"] = true;
                        started["type"] = "AI_INSTALL_STARTED";
                        started["id"] = reqId;
                        SendResponse(started);
                    }
                    catch (Exception ex)
                    {
                        Dictionary<string, object> fail = new Dictionary<string, object>();
                        fail["ok"] = false;
                        fail["type"] = "AI_INSTALL_ERROR";
                        fail["id"] = reqId;
                        fail["error"] = ex.Message;
                        SendResponse(fail);
                    }
                    return;
                }

                if (msgType == "SET_HOTKEY")
                {
                    int? modsOpt = GetNullableInt(msg, "mods");
                    int? vkOpt = GetNullableInt(msg, "vk");
                    string label = GetString(msg, "shortcut");
                    bool registered = false;
                    if (modsOpt.HasValue && vkOpt.HasValue && modsOpt.Value > 0 && vkOpt.Value > 0)
                    {
                        string nextLabel = string.IsNullOrEmpty(label) ? CurrentShortcut : label.Trim();
                        uint nextMods = (uint)modsOpt.Value & (MOD_ALT | MOD_CONTROL | MOD_SHIFT);
                        uint nextVk = (uint)vkOpt.Value;
                        if (Shelf != null && !Shelf.IsDisposed && Shelf.IsHandleCreated)
                        {
                            Shelf.Invoke(new MethodInvoker(delegate
                            {
                                registered = Shelf.SetHotKey(nextMods, nextVk, nextLabel);
                            }));
                        }
                        else
                        {
                            CurrentHotKeyMods = nextMods;
                            CurrentHotKeyVk = nextVk;
                            CurrentShortcut = nextLabel;
                        }
                    }
                    Dictionary<string, object> hkRes = new Dictionary<string, object>();
                    hkRes["ok"] = true;
                    hkRes["type"] = "HOTKEY_SET";
                    hkRes["id"] = reqId;
                    hkRes["shortcut"] = CurrentShortcut;
                    hkRes["registered"] = registered;
                    hkRes["conflict"] = !registered;
                    SendResponse(hkRes);
                    return;
                }

                if (msgType == "SET_THEME")
                {
                    string theme = NormalizeThemeMode(GetString(msg, "themeMode"));
                    CurrentThemeMode = theme;
                    if (Shelf != null && !Shelf.IsDisposed && Shelf.IsHandleCreated)
                    {
                        Shelf.Invoke(new MethodInvoker(delegate
                        {
                            Shelf.ApplyTheme();
                        }));
                    }
                    Dictionary<string, object> thRes = new Dictionary<string, object>();
                    thRes["ok"] = true;
                    thRes["type"] = "THEME_SET";
                    thRes["id"] = reqId;
                    thRes["themeMode"] = CurrentThemeMode;
                    thRes["effectiveTheme"] = IsLightTheme ? "light" : "dark";
                    SendResponse(thRes);
                    return;
                }

                if (msgType == "SET_BG_MODE")
                {
                    string mode = NormalizeBgMode(GetString(msg, "bgMode"));
                    CurrentBgMode = mode;
                    string reqEnh = GetString(msg, "enhanceMode");
                    if (!string.IsNullOrEmpty(reqEnh))
                    {
                        CurrentEnhanceMode = NormalizeEnhanceMode(reqEnh);
                    }
                    if (Shelf != null && !Shelf.IsDisposed && Shelf.IsHandleCreated)
                    {
                        Shelf.BeginInvoke(new MethodInvoker(delegate
                        {
                            Shelf.SetBgModeFromHost(mode);
                            if (!string.IsNullOrEmpty(reqEnh))
                            {
                                Shelf.SetEnhanceModeFromHost(CurrentEnhanceMode);
                            }
                        }));
                    }
                    Dictionary<string, object> modeRes = new Dictionary<string, object>();
                    modeRes["ok"] = true;
                    modeRes["type"] = "BG_MODE_SET";
                    modeRes["id"] = reqId;
                    modeRes["bgMode"] = mode;
                    modeRes["enhanceMode"] = CurrentEnhanceMode;
                    SendResponse(modeRes);
                    return;
                }

                if (msgType == "SET_ENHANCE_MODE")
                {
                    string enhance = NormalizeEnhanceMode(GetString(msg, "enhanceMode"));
                    CurrentEnhanceMode = enhance;
                    if (Shelf != null && !Shelf.IsDisposed && Shelf.IsHandleCreated)
                    {
                        Shelf.BeginInvoke(new MethodInvoker(delegate
                        {
                            Shelf.SetEnhanceModeFromHost(enhance);
                        }));
                    }
                    Dictionary<string, object> enhRes = new Dictionary<string, object>();
                    enhRes["ok"] = true;
                    enhRes["type"] = "ENHANCE_MODE_SET";
                    enhRes["id"] = reqId;
                    enhRes["enhanceMode"] = enhance;
                    SendResponse(enhRes);
                    return;
                }

                if (msgType == "SET_WATERMARK_MODE")
                {
                    string wm = NormalizeWatermarkMode(GetString(msg, "watermarkMode"));
                    CurrentWatermarkMode = wm;
                    if (Shelf != null && !Shelf.IsDisposed && Shelf.IsHandleCreated)
                    {
                        Shelf.BeginInvoke(new MethodInvoker(delegate
                        {
                            Shelf.SetWatermarkModeFromHost(wm);
                        }));
                    }
                    Dictionary<string, object> wmRes = new Dictionary<string, object>();
                    wmRes["ok"] = true;
                    wmRes["type"] = "WATERMARK_MODE_SET";
                    wmRes["id"] = reqId;
                    wmRes["watermarkMode"] = wm;
                    SendResponse(wmRes);
                    return;
                }

                if (msgType == "SET_OUTPUT_FORMAT")
                {
                    string fmt = NormalizeOutputFormat(GetString(msg, "outputFormat"));
                    CurrentOutputFormat = fmt;
                    if (Shelf != null && !Shelf.IsDisposed && Shelf.IsHandleCreated)
                    {
                        Shelf.BeginInvoke(new MethodInvoker(delegate
                        {
                            Shelf.SetOutputFormatFromHost(fmt);
                        }));
                    }
                    Dictionary<string, object> fmtRes = new Dictionary<string, object>();
                    fmtRes["ok"] = true;
                    fmtRes["type"] = "OUTPUT_FORMAT_SET";
                    fmtRes["id"] = reqId;
                    fmtRes["outputFormat"] = fmt;
                    SendResponse(fmtRes);
                    return;
                }

                if (msgType == "STAGE_FILE")
                {
                    string filename = GetString(msg, "filename");
                    string base64 = GetString(msg, "base64");
                    string reqMode = GetString(msg, "bgMode");
                    string reqEnhance = GetString(msg, "enhanceMode");
                    string effectiveMode = string.IsNullOrEmpty(reqMode) ? CurrentBgMode : NormalizeBgMode(reqMode);
                    string effectiveEnhance = string.IsNullOrEmpty(reqEnhance) ? CurrentEnhanceMode : NormalizeEnhanceMode(reqEnhance);
                    string reqWm = GetString(msg, "watermarkMode");
                    string reqFmt = GetString(msg, "outputFormat");
                    string effectiveWm = string.IsNullOrEmpty(reqWm) ? CurrentWatermarkMode : NormalizeWatermarkMode(reqWm);
                    string effectiveFmt = string.IsNullOrEmpty(reqFmt) ? CurrentOutputFormat : NormalizeOutputFormat(reqFmt);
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
                                Shelf.AddFile(stagedPath, effectiveMode, effectiveEnhance, effectiveWm, effectiveFmt);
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
                    staged["bgMode"] = effectiveMode;
                    staged["enhanceMode"] = effectiveEnhance;
                    staged["watermarkMode"] = effectiveWm;
                    staged["outputFormat"] = effectiveFmt;
                    staged["processing"] = (effectiveMode != "original" || effectiveEnhance != "off" || effectiveWm != "off" || effectiveFmt != "png") && IsBgAvailable();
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
                    bool newVisible = false;
                    Shelf.Invoke(new MethodInvoker(delegate
                    {
                        newVisible = Shelf.ToggleShelf(x, y);
                    }));
                    Dictionary<string, object> toggled = new Dictionary<string, object>();
                    toggled["ok"] = true;
                    toggled["type"] = "SHELF_TOGGLED";
                    toggled["id"] = reqId;
                    toggled["visible"] = newVisible;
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
            Color rimBase = IsLightTheme ? Color.FromArgb(15, 23, 42) : Color.White;
            if (IsLightTheme)
            {
                alphaStart = Math.Min(110, Math.Max(26, alphaStart / 2));
                alphaMid = Math.Min(55, Math.Max(16, alphaMid / 2));
                alphaEnd = Math.Min(85, Math.Max(22, alphaEnd / 2));
            }
            using (LinearGradientBrush rimBrush = new LinearGradientBrush(
                rect,
                Color.FromArgb(alphaStart, rimBase),
                Color.FromArgb(alphaEnd, rimBase),
                45f))
            {
                ColorBlend cb = new ColorBlend(3);
                cb.Positions = new float[] { 0f, 0.48f, 1f };
                cb.Colors = new Color[]
                {
                    Color.FromArgb(alphaStart, rimBase),
                    Color.FromArgb(alphaMid, rimBase),
                    Color.FromArgb(alphaEnd, rimBase)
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

                bool light = IsLightTheme;
                Color topColor;
                Color bottomColor;
                Color textColor;
                int rimStart = 125;
                int rimMid = 28;
                int rimEnd = 68;

                if (!this.Enabled)
                {
                    topColor = light ? Color.FromArgb(20, 15, 23, 42) : Color.FromArgb(20, 255, 255, 255);
                    bottomColor = light ? Color.FromArgb(10, 15, 23, 42) : Color.FromArgb(10, 255, 255, 255);
                    textColor = light ? Color.FromArgb(145, 71, 85, 105) : Color.FromArgb(140, 148, 163, 184);
                    rimStart = 36;
                    rimMid = 12;
                    rimEnd = 22;
                }
                else if (IsDanger)
                {
                    topColor = _pressed
                        ? Color.FromArgb(190, 255, 69, 58)
                        : (_hovered ? Color.FromArgb(155, 255, 69, 58) : (light ? Color.FromArgb(26, 15, 23, 42) : Color.FromArgb(38, 255, 255, 255)));
                    bottomColor = _hovered ? Color.FromArgb(115, 215, 45, 38) : (light ? Color.FromArgb(14, 15, 23, 42) : Color.FromArgb(16, 255, 255, 255));
                    textColor = _hovered ? Color.White : (light ? Color.FromArgb(30, 41, 59) : Color.FromArgb(245, 245, 247));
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
                        : (_hovered ? Color.FromArgb(230, 32, 148, 255) : Color.FromArgb(210, 10, 132, 255));
                    bottomColor = _hovered ? Color.FromArgb(205, 10, 115, 235) : Color.FromArgb(185, 0, 102, 214);
                    textColor = Color.White;
                    rimStart = 195;
                    rimMid = 65;
                    rimEnd = 125;
                }
                else
                {
                    if (light)
                    {
                        topColor = _pressed
                            ? Color.FromArgb(46, 15, 23, 42)
                            : (_hovered ? Color.FromArgb(32, 15, 23, 42) : Color.FromArgb(215, 255, 255, 255));
                        bottomColor = _hovered ? Color.FromArgb(20, 15, 23, 42) : Color.FromArgb(180, 241, 245, 249);
                        textColor = Color.FromArgb(15, 23, 42);
                    }
                    else
                    {
                        topColor = _pressed
                            ? Color.FromArgb(72, 255, 255, 255)
                            : (_hovered ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(32, 255, 255, 255));
                        bottomColor = _hovered ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(14, 255, 255, 255);
                        textColor = Color.FromArgb(248, 250, 252);
                    }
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
                    int glossA = light ? 185 : 105;
                    using (Pen glossPen = new Pen(Color.FromArgb(glossA, 255, 255, 255), 1f))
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

                bool light = IsLightTheme;

                // Crisp title
                using (Font titleFont = new Font("Segoe UI", 10f, FontStyle.Bold))
                using (Brush titleBrush = new SolidBrush(light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252)))
                {
                    g.DrawString("DragImage", titleFont, titleBrush, 41f, 13.5f);
                }

                // Count pill badge
                RectangleF pillRect = new RectangleF(121f, 13.5f, 28f, 19f);
                using (GraphicsPath pillPath = CreateRoundedRect(pillRect, 9.5f))
                {
                    using (Brush pillBg = new SolidBrush(light ? Color.FromArgb(24, 15, 23, 42) : Color.FromArgb(34, 255, 255, 255)))
                    {
                        g.FillPath(pillBg, pillPath);
                    }
                    using (Pen pillBorder = new Pen(light ? Color.FromArgb(45, 15, 23, 42) : Color.FromArgb(65, 255, 255, 255), 1f))
                    {
                        g.DrawPath(pillBorder, pillPath);
                    }
                }

                using (Font countFont = new Font("Segoe UI", 8f, FontStyle.Bold))
                using (Brush countBrush = new SolidBrush(light ? Color.FromArgb(51, 65, 85) : Color.FromArgb(226, 232, 240)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(CountText, countFont, countBrush, pillRect, sf);
                }
            }
        }

        private sealed class GlassModeBar : Panel
        {
            private static readonly string[] BgLabels = new string[] { "Original", "Blanco", "Sin fondo" };
            private static readonly string[] BgModes = new string[] { "original", "white", "transparent" };
            private static readonly string[] EnhLabels = new string[] { "Off", "1x", "2x", "4x" };
            private static readonly string[] EnhModes = new string[] { "off", "1x", "2x", "4x" };
            private static readonly string[] WmLabels = new string[] { "Marca Off", "Marca Auto" };
            private static readonly string[] WmModes = new string[] { "off", "auto" };
            private static readonly string[] FmtLabels = new string[] { "PNG", "SVG" };
            private static readonly string[] FmtModes = new string[] { "png", "svg" };

            private int _hoverRow = -1;
            private int _hoverIndex = -1;
            public string SelectedMode = "original";
            public string SelectedEnhance = "off";
            public string SelectedWatermark = "off";
            public string SelectedFormat = "png";
            public event Action<string> ModeSelected;
            public event Action<string> EnhanceSelected;
            public event Action<string> WatermarkSelected;
            public event Action<string> FormatSelected;

            public GlassModeBar()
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
                this.Height = 98;
                this.Cursor = Cursors.Hand;
                this.TabStop = false;
            }

            private RectangleF GetBgCapsuleRect()
            {
                return new RectangleF(12f, 4f, Math.Max(60f, this.Width - 24f), 27f);
            }

            private RectangleF GetBgSegmentRect(int index)
            {
                RectangleF cap = GetBgCapsuleRect();
                float innerW = cap.Width - 6f;
                float segW = innerW / 3f;
                return new RectangleF(cap.X + 3f + (index * segW), cap.Y + 3f, segW, cap.Height - 6f);
            }

            private RectangleF GetEnhLabelRect()
            {
                return new RectangleF(12f, 36f, 26f, 25f);
            }

            private RectangleF GetEnhCapsuleRect()
            {
                return new RectangleF(42f, 36f, Math.Max(80f, this.Width - 54f), 25f);
            }

            private RectangleF GetEnhSegmentRect(int index)
            {
                RectangleF cap = GetEnhCapsuleRect();
                float innerW = cap.Width - 6f;
                float segW = innerW / 4f;
                return new RectangleF(cap.X + 3f + (index * segW), cap.Y + 3f, segW, cap.Height - 6f);
            }

            // side 0 = watermark capsule (row 2), side 1 = format capsule (row 3)
            private RectangleF GetHalfCapsuleRect(int side)
            {
                float half = Math.Max(60f, (this.Width - 32f) / 2f);
                return new RectangleF(12f + (side * (half + 8f)), 66f, half, 25f);
            }

            private RectangleF GetHalfSegmentRect(int side, int index)
            {
                RectangleF cap = GetHalfCapsuleRect(side);
                float segW = (cap.Width - 6f) / 2f;
                return new RectangleF(cap.X + 3f + (index * segW), cap.Y + 3f, segW, cap.Height - 6f);
            }

            private void HitTest(Point pt, out int row, out int index)
            {
                for (int side = 0; side < 2; side++)
                {
                    for (int i = 0; i < 2; i++)
                    {
                        if (GetHalfSegmentRect(side, i).Contains(pt))
                        {
                            row = 2 + side;
                            index = i;
                            return;
                        }
                    }
                }
                for (int i = 0; i < 3; i++)
                {
                    if (GetBgSegmentRect(i).Contains(pt))
                    {
                        row = 0;
                        index = i;
                        return;
                    }
                }
                for (int i = 0; i < 4; i++)
                {
                    if (GetEnhSegmentRect(i).Contains(pt))
                    {
                        row = 1;
                        index = i;
                        return;
                    }
                }
                row = -1;
                index = -1;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                int row;
                int hit;
                HitTest(e.Location, out row, out hit);
                if (row != _hoverRow || hit != _hoverIndex)
                {
                    _hoverRow = row;
                    _hoverIndex = hit;
                    this.Invalidate();
                }
                base.OnMouseMove(e);
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                if (_hoverRow != -1 || _hoverIndex != -1)
                {
                    _hoverRow = -1;
                    _hoverIndex = -1;
                    this.Invalidate();
                }
                base.OnMouseLeave(e);
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    int row;
                    int hit;
                    HitTest(e.Location, out row, out hit);
                    if (row == 0 && hit >= 0 && hit < BgModes.Length)
                    {
                        string mode = BgModes[hit];
                        SelectedMode = mode;
                        this.Invalidate();
                        if (ModeSelected != null)
                        {
                            ModeSelected(mode);
                        }
                    }
                    else if (row == 1 && hit >= 0 && hit < EnhModes.Length)
                    {
                        string enh = EnhModes[hit];
                        SelectedEnhance = enh;
                        this.Invalidate();
                        if (EnhanceSelected != null)
                        {
                            EnhanceSelected(enh);
                        }
                    }
                    else if (row == 2 && hit >= 0 && hit < WmModes.Length)
                    {
                        SelectedWatermark = WmModes[hit];
                        this.Invalidate();
                        if (WatermarkSelected != null)
                        {
                            WatermarkSelected(SelectedWatermark);
                        }
                    }
                    else if (row == 3 && hit >= 0 && hit < FmtModes.Length)
                    {
                        SelectedFormat = FmtModes[hit];
                        this.Invalidate();
                        if (FormatSelected != null)
                        {
                            FormatSelected(SelectedFormat);
                        }
                    }
                }
                base.OnMouseDown(e);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                bool light = IsLightTheme;
                Color capBgColor = light ? Color.FromArgb(225, 229, 234, 243) : Color.FromArgb(145, 10, 12, 18);

                RectangleF bgCap = GetBgCapsuleRect();
                using (GraphicsPath capPath = CreateRoundedRect(bgCap, 13.5f))
                {
                    using (Brush capBg = new SolidBrush(capBgColor))
                    {
                        g.FillPath(capBg, capPath);
                    }
                    DrawDiagonalGlassBorder(g, capPath, bgCap, 110, 22, 58);
                }

                RectangleF enhLabel = GetEnhLabelRect();
                using (GraphicsPath lblPath = CreateRoundedRect(enhLabel, 8f))
                {
                    using (Brush lblDark = new SolidBrush(light ? Color.FromArgb(220, 229, 234, 243) : Color.FromArgb(125, 10, 12, 18)))
                    {
                        g.FillPath(lblDark, lblPath);
                    }
                    DrawDiagonalGlassBorder(g, lblPath, enhLabel, 95, 20, 50);
                }

                RectangleF enhCap = GetEnhCapsuleRect();
                using (GraphicsPath enhPath = CreateRoundedRect(enhCap, 12.5f))
                {
                    using (Brush capBg = new SolidBrush(capBgColor))
                    {
                        g.FillPath(capBg, enhPath);
                    }
                    DrawDiagonalGlassBorder(g, enhPath, enhCap, 110, 22, 58);
                }

                using (Font segFont = new Font("Segoe UI", 8f, FontStyle.Bold))
                using (Font enhFont = new Font("Segoe UI", 7.75f, FontStyle.Bold))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;

                    Color iaColor = string.Equals(SelectedEnhance, "off", StringComparison.OrdinalIgnoreCase)
                        ? (light ? Color.FromArgb(71, 85, 105) : Color.FromArgb(175, 190, 210))
                        : (light ? Color.FromArgb(5, 150, 105) : Color.FromArgb(110, 231, 183));
                    using (Brush iaBrush = new SolidBrush(iaColor))
                    {
                        g.DrawString("IA", enhFont, iaBrush, enhLabel, sf);
                    }

                    for (int i = 0; i < 3; i++)
                    {
                        RectangleF seg = GetBgSegmentRect(i);
                        bool active = string.Equals(SelectedMode, BgModes[i], StringComparison.OrdinalIgnoreCase);
                        bool hovered = (_hoverRow == 0 && _hoverIndex == i);

                        if (active)
                        {
                            using (GraphicsPath segPath = CreateRoundedRect(seg, 10.5f))
                            {
                                using (LinearGradientBrush activeBg = new LinearGradientBrush(
                                    seg,
                                    Color.FromArgb(230, 32, 148, 255),
                                    Color.FromArgb(205, 10, 132, 255),
                                    90f))
                                {
                                    g.FillPath(activeBg, segPath);
                                }
                                DrawDiagonalGlassBorder(g, segPath, seg, 195, 65, 125);
                            }
                        }
                        else if (hovered)
                        {
                            using (GraphicsPath segPath = CreateRoundedRect(seg, 10.5f))
                            using (Brush hoverBg = new SolidBrush(light ? Color.FromArgb(22, 15, 23, 42) : Color.FromArgb(30, 255, 255, 255)))
                            {
                                g.FillPath(hoverBg, segPath);
                            }
                        }

                        Color textCol = active
                            ? Color.White
                            : (hovered ? (light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252))
                                       : (light ? Color.FromArgb(71, 85, 105) : Color.FromArgb(190, 200, 216)));
                        using (Brush tb = new SolidBrush(textCol))
                        {
                            g.DrawString(BgLabels[i], segFont, tb, seg, sf);
                        }
                    }

                    for (int i = 0; i < 4; i++)
                    {
                        RectangleF seg = GetEnhSegmentRect(i);
                        bool active = string.Equals(SelectedEnhance, EnhModes[i], StringComparison.OrdinalIgnoreCase);
                        bool hovered = (_hoverRow == 1 && _hoverIndex == i);

                        if (active)
                        {
                            using (GraphicsPath segPath = CreateRoundedRect(seg, 9.5f))
                            {
                                if (i == 0)
                                {
                                    using (LinearGradientBrush offBg = new LinearGradientBrush(
                                        seg,
                                        light ? Color.FromArgb(245, 255, 255, 255) : Color.FromArgb(72, 255, 255, 255),
                                        light ? Color.FromArgb(235, 248, 250, 252) : Color.FromArgb(36, 255, 255, 255),
                                        90f))
                                    {
                                        g.FillPath(offBg, segPath);
                                    }
                                    DrawDiagonalGlassBorder(g, segPath, seg, 150, 42, 90);
                                }
                                else
                                {
                                    using (LinearGradientBrush enhBg = new LinearGradientBrush(
                                        seg,
                                        Color.FromArgb(225, 52, 217, 96),
                                        Color.FromArgb(205, 16, 185, 129),
                                        90f))
                                    {
                                        g.FillPath(enhBg, segPath);
                                    }
                                    DrawDiagonalGlassBorder(g, segPath, seg, 195, 65, 125);
                                }
                            }
                        }
                        else if (hovered)
                        {
                            using (GraphicsPath segPath = CreateRoundedRect(seg, 9.5f))
                            using (Brush hoverBg = new SolidBrush(light ? Color.FromArgb(22, 15, 23, 42) : Color.FromArgb(30, 255, 255, 255)))
                            {
                                g.FillPath(hoverBg, segPath);
                            }
                        }

                        Color textCol = active
                            ? (i == 0 && light ? Color.FromArgb(15, 23, 42) : Color.White)
                            : (hovered ? (light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252))
                                       : (light ? Color.FromArgb(71, 85, 105) : Color.FromArgb(190, 200, 216)));
                        using (Brush tb = new SolidBrush(textCol))
                        {
                            g.DrawString(EnhLabels[i], enhFont, tb, seg, sf);
                        }
                    }

                    for (int side = 0; side < 2; side++)
                    {
                        RectangleF halfCap = GetHalfCapsuleRect(side);
                        using (GraphicsPath halfPath = CreateRoundedRect(halfCap, 12.5f))
                        {
                            using (Brush capBg = new SolidBrush(capBgColor))
                            {
                                g.FillPath(capBg, halfPath);
                            }
                            DrawDiagonalGlassBorder(g, halfPath, halfCap, 110, 22, 58);
                        }
                        string[] labels = side == 0 ? WmLabels : FmtLabels;
                        string[] modes = side == 0 ? WmModes : FmtModes;
                        string selected = side == 0 ? SelectedWatermark : SelectedFormat;
                        for (int i = 0; i < 2; i++)
                        {
                            RectangleF seg = GetHalfSegmentRect(side, i);
                            bool active = string.Equals(selected, modes[i], StringComparison.OrdinalIgnoreCase);
                            bool hovered = (_hoverRow == 2 + side && _hoverIndex == i);
                            if (active)
                            {
                                using (GraphicsPath segPath = CreateRoundedRect(seg, 9.5f))
                                {
                                    using (LinearGradientBrush activeBg = new LinearGradientBrush(
                                        seg,
                                        Color.FromArgb(230, 32, 148, 255),
                                        Color.FromArgb(205, 10, 132, 255),
                                        90f))
                                    {
                                        g.FillPath(activeBg, segPath);
                                    }
                                    DrawDiagonalGlassBorder(g, segPath, seg, 195, 65, 125);
                                }
                            }
                            else if (hovered)
                            {
                                using (GraphicsPath segPath = CreateRoundedRect(seg, 9.5f))
                                using (Brush hoverBg = new SolidBrush(light ? Color.FromArgb(22, 15, 23, 42) : Color.FromArgb(30, 255, 255, 255)))
                                {
                                    g.FillPath(hoverBg, segPath);
                                }
                            }
                            Color textCol = active
                                ? Color.White
                                : (hovered ? (light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252))
                                           : (light ? Color.FromArgb(71, 85, 105) : Color.FromArgb(190, 200, 216)));
                            using (Brush tb = new SolidBrush(textCol))
                            {
                                g.DrawString(labels[i], enhFont, tb, seg, sf);
                            }
                        }
                    }
                }

                using (Pen div = new Pen(light ? Color.FromArgb(26, 15, 23, 42) : Color.FromArgb(32, 255, 255, 255), 1f))
                {
                    g.DrawLine(div, 14, this.Height - 1, this.Width - 14, this.Height - 1);
                }
            }
        }

        private sealed class GlassFooterPanel : Panel
        {
            public string StatusText = "Arrastra cualquier miniatura a tu editor favorito";
            public float Progress;
            public bool IsBusy;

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
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                bool light = IsLightTheme;

                using (Pen div = new Pen(light ? Color.FromArgb(26, 15, 23, 42) : Color.FromArgb(32, 255, 255, 255), 1f))
                {
                    g.DrawLine(div, 14, 0, this.Width - 14, 0);
                }

                if (IsBusy && Progress > 0.01f)
                {
                    float totalW = Math.Max(10f, this.Width - 28f);
                    float fillW = Math.Max(6f, totalW * Math.Min(1f, Progress));
                    RectangleF barRect = new RectangleF(14f, 0f, fillW, 2.2f);
                    using (LinearGradientBrush progBrush = new LinearGradientBrush(
                        barRect,
                        Color.FromArgb(235, 10, 132, 255),
                        Color.FromArgb(245, 90, 200, 250),
                        0f))
                    {
                        g.FillRectangle(progBrush, barRect);
                    }
                }

                using (Font f = new Font("Segoe UI", 8f, FontStyle.Regular))
                using (Brush b = new SolidBrush(light ? Color.FromArgb(71, 85, 105) : Color.FromArgb(215, 212, 224, 238)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    sf.FormatFlags = StringFormatFlags.NoWrap;
                    g.DrawString(StatusText, f, b, new RectangleF(10f, 2f, this.Width - 20f, this.Height - 3f), sf);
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
                bool light = IsLightTheme;

                RectangleF rect = new RectangleF(4f, 4f, this.Width - 9f, this.Height - 9f);
                using (GraphicsPath path = CreateRoundedRect(rect, 16f))
                {
                    Color fillTop = DragHover
                        ? Color.FromArgb(light ? 36 : 60, 10, 132, 255)
                        : (light ? Color.FromArgb(245, 255, 255, 255) : Color.FromArgb(22, 255, 255, 255));
                    Color fillBot = DragHover
                        ? Color.FromArgb(light ? 18 : 28, 10, 132, 255)
                        : (light ? Color.FromArgb(220, 241, 245, 249) : Color.FromArgb(10, 255, 255, 255));
                    using (LinearGradientBrush fill = new LinearGradientBrush(rect, fillTop, fillBot, 90f))
                    {
                        g.FillPath(fill, path);
                    }

                    using (Pen dashPen = new Pen(
                        DragHover ? Color.FromArgb(200, 10, 132, 255)
                                  : (light ? Color.FromArgb(75, 15, 23, 42) : Color.FromArgb(85, 255, 255, 255)),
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
                        light ? Color.FromArgb(22, 15, 23, 42) : Color.FromArgb(56, 255, 255, 255),
                        light ? Color.FromArgb(10, 15, 23, 42) : Color.FromArgb(20, 255, 255, 255),
                        135f))
                    {
                        g.FillPath(bFill, badgePath);
                    }
                    DrawDiagonalGlassBorder(g, badgePath, badge, 175, 45, 95);
                }

                using (Pen iconPen = new Pen(light ? Color.FromArgb(30, 41, 59) : Color.FromArgb(245, 248, 252), 1.75f))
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
                using (Brush titleBrush = new SolidBrush(light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252)))
                using (Brush subBrush = new SolidBrush(light ? Color.FromArgb(71, 85, 105) : Color.FromArgb(215, 200, 212, 228)))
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
            public Image Thumbnail;
            public bool IsProcessing;
            public bool IsQueued;
            public float Progress;
            public float ShimmerPhase;
            public string StageLabel = string.Empty;
            public string ModeBadge = string.Empty;
            public bool ShowCheckerboard;
            public float DoneFlash;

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
                bool light = IsLightTheme;

                RectangleF rect = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
                using (GraphicsPath cardPath = CreateRoundedRect(rect, 14f))
                {
                    Color topFill = light
                        ? (_hovered ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(245, 250, 252, 255))
                        : (_hovered ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(30, 255, 255, 255));
                    Color botFill = light
                        ? (_hovered ? Color.FromArgb(245, 241, 245, 249) : Color.FromArgb(230, 238, 242, 247))
                        : (_hovered ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(14, 255, 255, 255));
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

                    if (DoneFlash > 0.01f)
                    {
                        int flashAlpha = Math.Max(0, Math.Min(220, (int)(DoneFlash * 220f)));
                        using (Pen flashPen = new Pen(Color.FromArgb(flashAlpha, 48, 209, 88), 1.6f))
                        {
                            g.DrawPath(flashPen, cardPath);
                        }
                    }
                }

                // Inner thumbnail well
                RectangleF wellRect = new RectangleF(6f, 6f, this.Width - 13f, 76f);
                using (GraphicsPath wellPath = CreateRoundedRect(wellRect, 10f))
                {
                    Region prevClip = g.Clip;
                    g.SetClip(wellPath);

                    if (ShowCheckerboard && !IsProcessing && !IsQueued)
                    {
                        using (Brush darkTile = new SolidBrush(light ? Color.FromArgb(235, 218, 224, 234) : Color.FromArgb(225, 24, 28, 38)))
                        using (Brush lightTile = new SolidBrush(light ? Color.FromArgb(245, 242, 245, 250) : Color.FromArgb(225, 38, 45, 60)))
                        {
                            int cell = 8;
                            int cols = (int)Math.Ceiling(wellRect.Width / cell);
                            int rows = (int)Math.Ceiling(wellRect.Height / cell);
                            for (int r = 0; r < rows; r++)
                            {
                                for (int c = 0; c < cols; c++)
                                {
                                    Brush tileBrush = ((r + c) % 2 == 0) ? darkTile : lightTile;
                                    g.FillRectangle(
                                        tileBrush,
                                        wellRect.X + (c * cell),
                                        wellRect.Y + (r * cell),
                                        cell,
                                        cell
                                    );
                                }
                            }
                        }
                    }
                    else
                    {
                        using (Brush wellBrush = new SolidBrush(light ? Color.FromArgb(245, 229, 234, 242) : Color.FromArgb(200, 10, 12, 18)))
                        {
                            g.FillPath(wellBrush, wellPath);
                        }
                    }

                    if (Thumbnail != null)
                    {
                        RectangleF thumbBounds = new RectangleF(9f, 9f, this.Width - 19f, 70f);
                        float imgW = Math.Max(1f, Thumbnail.Width);
                        float imgH = Math.Max(1f, Thumbnail.Height);
                        float scale = Math.Min(thumbBounds.Width / imgW, thumbBounds.Height / imgH);
                        float drawW = imgW * scale;
                        float drawH = imgH * scale;
                        float drawX = thumbBounds.X + (thumbBounds.Width - drawW) / 2f;
                        float drawY = thumbBounds.Y + (thumbBounds.Height - drawH) / 2f;

                        InterpolationMode prevInterp = g.InterpolationMode;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(Thumbnail, new RectangleF(drawX, drawY, drawW, drawH));
                        g.InterpolationMode = prevInterp;
                    }

                    if (IsProcessing || IsQueued)
                    {
                        using (Brush veil = new SolidBrush(Color.FromArgb(165, 9, 10, 15)))
                        {
                            g.FillRectangle(veil, wellRect);
                        }

                        string label = string.IsNullOrEmpty(StageLabel) ? "Procesando..." : StageLabel;
                        using (Font statusFont = new Font("Segoe UI", 7.75f, FontStyle.Bold))
                        using (Brush statusBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
                        using (StringFormat sf = new StringFormat())
                        {
                            sf.Alignment = StringAlignment.Center;
                            sf.LineAlignment = StringAlignment.Center;
                            sf.Trimming = StringTrimming.EllipsisCharacter;
                            sf.FormatFlags = StringFormatFlags.NoWrap;
                            g.DrawString(label, statusFont, statusBrush, new RectangleF(wellRect.X + 4f, wellRect.Y + 14f, wellRect.Width - 8f, 28f), sf);
                        }

                        RectangleF trackRect = new RectangleF(13f, wellRect.Bottom - 15f, wellRect.Width - 14f, 6f);
                        using (GraphicsPath trackPath = CreateRoundedRect(trackRect, 3f))
                        {
                            using (Brush trackBg = new SolidBrush(Color.FromArgb(44, 255, 255, 255)))
                            {
                                g.FillPath(trackBg, trackPath);
                            }

                            float frac = IsQueued ? 0.16f : Math.Max(0.08f, Math.Min(1f, Progress));
                            float fillW = Math.Max(6f, trackRect.Width * frac);
                            RectangleF fillRect = new RectangleF(trackRect.X, trackRect.Y, fillW, trackRect.Height);
                            using (GraphicsPath fillPath = CreateRoundedRect(fillRect, 3f))
                            using (LinearGradientBrush fillBrush = new LinearGradientBrush(
                                fillRect,
                                Color.FromArgb(245, 10, 132, 255),
                                Color.FromArgb(245, 90, 200, 250),
                                0f))
                            {
                                g.FillPath(fillBrush, fillPath);

                                Region trackClip = g.Clip;
                                g.SetClip(IsQueued ? trackPath : fillPath);
                                float bandW = 20f;
                                float bandX = trackRect.X - bandW + ((trackRect.Width + bandW * 2f) * ShimmerPhase);
                                RectangleF bandRect = new RectangleF(bandX, trackRect.Y, bandW, trackRect.Height);
                                using (LinearGradientBrush shimmer = new LinearGradientBrush(
                                    bandRect,
                                    Color.FromArgb(0, 255, 255, 255),
                                    Color.FromArgb(145, 255, 255, 255),
                                    0f))
                                {
                                    ColorBlend cb = new ColorBlend(3);
                                    cb.Positions = new float[] { 0f, 0.5f, 1f };
                                    cb.Colors = new Color[]
                                    {
                                        Color.FromArgb(0, 255, 255, 255),
                                        Color.FromArgb(150, 255, 255, 255),
                                        Color.FromArgb(0, 255, 255, 255)
                                    };
                                    shimmer.InterpolationColors = cb;
                                    g.FillRectangle(shimmer, bandRect);
                                }
                                g.Clip = trackClip;
                            }

                            using (Pen trackBorder = new Pen(Color.FromArgb(62, 255, 255, 255), 0.75f))
                            {
                                g.DrawPath(trackBorder, trackPath);
                            }
                        }
                    }
                    else if (!string.IsNullOrEmpty(ModeBadge))
                    {
                        using (Font badgeFont = new Font("Segoe UI", 6.5f, FontStyle.Bold))
                        using (Brush badgeText = new SolidBrush(Color.FromArgb(248, 250, 252)))
                        using (StringFormat bsf = new StringFormat())
                        {
                            bsf.Alignment = StringAlignment.Center;
                            bsf.LineAlignment = StringAlignment.Center;
                            bsf.FormatFlags = StringFormatFlags.NoWrap;
                            float measuredW = g.MeasureString(ModeBadge, badgeFont).Width + 9f;
                            float maxW = wellRect.Width - 28f;
                            float badgeW = Math.Max(26f, Math.Min(maxW, measuredW));
                            RectangleF badgeRect = new RectangleF(9f, 9f, badgeW, 14f);
                            using (GraphicsPath badgePath = CreateRoundedRect(badgeRect, 7f))
                            {
                                using (Brush badgeBg = new SolidBrush(Color.FromArgb(205, 15, 23, 42)))
                                {
                                    g.FillPath(badgeBg, badgePath);
                                }
                                using (Pen badgeBorder = new Pen(Color.FromArgb(110, 255, 255, 255), 0.8f))
                                {
                                    g.DrawPath(badgeBorder, badgePath);
                                }
                            }
                            g.DrawString(ModeBadge, badgeFont, badgeText, badgeRect, bsf);
                        }
                    }

                    g.Clip = prevClip;

                    using (Pen wellBorder = new Pen(light ? Color.FromArgb(30, 15, 23, 42) : Color.FromArgb(38, 255, 255, 255), 1f))
                    {
                        g.DrawPath(wellBorder, wellPath);
                    }
                }

                // GDI+ rendered filename
                using (Font nameFont = new Font("Segoe UI", 7.75f, FontStyle.Regular))
                using (Brush nameBrush = new SolidBrush(light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(240, 244, 250)))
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

        private sealed class ThemeMenuColorTable : ProfessionalColorTable
        {
            private Color BaseBg
            {
                get { return IsLightTheme ? Color.FromArgb(248, 250, 252) : Color.FromArgb(22, 25, 34); }
            }

            public override Color ToolStripDropDownBackground { get { return BaseBg; } }
            public override Color ImageMarginGradientBegin { get { return BaseBg; } }
            public override Color ImageMarginGradientMiddle { get { return BaseBg; } }
            public override Color ImageMarginGradientEnd { get { return BaseBg; } }
            public override Color MenuBorder { get { return IsLightTheme ? Color.FromArgb(45, 15, 23, 42) : Color.FromArgb(65, 255, 255, 255); } }
            public override Color MenuItemBorder { get { return Color.FromArgb(90, 10, 132, 255); } }
            public override Color MenuItemSelected { get { return IsLightTheme ? Color.FromArgb(36, 10, 132, 255) : Color.FromArgb(55, 10, 132, 255); } }
            public override Color SeparatorDark { get { return IsLightTheme ? Color.FromArgb(28, 15, 23, 42) : Color.FromArgb(45, 255, 255, 255); } }
            public override Color SeparatorLight { get { return BaseBg; } }
        }

        private sealed class DoubleBufferedFlowPanel : FlowLayoutPanel
        {
            public DoubleBufferedFlowPanel()
            {
                this.DoubleBuffered = true;
                this.ResizeRedraw = true;
            }
        }

        // --- Watermark region editor ---

        // r and viewImageRect in view pixels (Y down). Returns [x,y,w,h] in original oriented pixels,
        // clipped to the image; [0,0,0,0] if nothing is left.
        private static int[] ViewRectToImageRect(Rectangle r, Rectangle viewImageRect, Size originalSize)
        {
            Rectangle c = Rectangle.Intersect(r, viewImageRect);
            if (c.Width <= 0 || c.Height <= 0 || viewImageRect.Width <= 0 || viewImageRect.Height <= 0)
            {
                return new int[] { 0, 0, 0, 0 };
            }
            double sx = (double)originalSize.Width / viewImageRect.Width;
            double sy = (double)originalSize.Height / viewImageRect.Height;
            int x0 = (int)Math.Round((c.Left - viewImageRect.Left) * sx, MidpointRounding.AwayFromZero);
            int y0 = (int)Math.Round((c.Top - viewImageRect.Top) * sy, MidpointRounding.AwayFromZero);
            int x1 = (int)Math.Round((c.Right - viewImageRect.Left) * sx, MidpointRounding.AwayFromZero);
            int y1 = (int)Math.Round((c.Bottom - viewImageRect.Top) * sy, MidpointRounding.AwayFromZero);
            return new int[] { x0, y0, x1 - x0, y1 - y0 };
        }

        private static int ExifOrientation(Image img)
        {
            try
            {
                if (Array.IndexOf(img.PropertyIdList, 0x0112) < 0) return 1;
                System.Drawing.Imaging.PropertyItem p = img.GetPropertyItem(0x0112);
                if (p.Value == null || p.Value.Length < 2) return 1;
                return BitConverter.ToUInt16(p.Value, 0);
            }
            catch (Exception)
            {
                return 1;
            }
        }

        // Pixel size after EXIF orientation (what the worker sees after exif_transpose); Size.Empty on failure
        private static Size OrientedPixelSize(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using (MemoryStream ms = new MemoryStream(bytes))
                using (Image img = Image.FromStream(ms, false, false))
                {
                    int o = ExifOrientation(img);
                    return (o >= 5 && o <= 8) ? new Size(img.Height, img.Width) : img.Size;
                }
            }
            catch (Exception)
            {
                return Size.Empty;
            }
        }

        // In-memory copy (no file lock), rotated per EXIF so it matches OrientedPixelSize; null on failure
        private static Bitmap LoadOrientedBitmap(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using (MemoryStream ms = new MemoryStream(bytes))
                using (Image img = Image.FromStream(ms))
                {
                    Bitmap bmp = new Bitmap(img);
                    switch (ExifOrientation(img))
                    {
                        case 2: bmp.RotateFlip(RotateFlipType.RotateNoneFlipX); break;
                        case 3: bmp.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
                        case 4: bmp.RotateFlip(RotateFlipType.Rotate180FlipX); break;
                        case 5: bmp.RotateFlip(RotateFlipType.Rotate90FlipX); break;
                        case 6: bmp.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
                        case 7: bmp.RotateFlip(RotateFlipType.Rotate270FlipX); break;
                        case 8: bmp.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
                    }
                    return bmp;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class WatermarkEditorForm : Form
        {
            private readonly PictureBox _view;
            private readonly Size _originalSize;
            private readonly List<int[]> _existing;
            private readonly List<Rectangle> _newRects = new List<Rectangle>();
            private Point _dragStart;
            private bool _dragging;
            private Rectangle _dragRect = Rectangle.Empty;

            // Takes ownership of image (disposed with the form)
            public WatermarkEditorForm(Image image, Size originalSize, List<int[]> existing)
            {
                _originalSize = originalSize;
                _existing = existing;

                this.Text = "Marcar marca de agua";
                this.FormBorderStyle = FormBorderStyle.FixedDialog;
                this.MaximizeBox = false;
                this.MinimizeBox = false;
                this.ShowInTaskbar = false;
                this.TopMost = true;
                this.StartPosition = FormStartPosition.CenterScreen;
                this.ClientSize = new Size(600, 500);
                bool light = IsLightTheme;
                this.BackColor = GetThemeSurfaceColor();
                this.Font = new Font("Segoe UI", 9f, FontStyle.Regular);

                _view = new PictureBox();
                _view.Image = image;
                _view.SizeMode = PictureBoxSizeMode.Zoom;
                _view.BackColor = light ? Color.FromArgb(226, 232, 240) : Color.FromArgb(14, 17, 26);
                _view.Location = new Point(12, 12);
                _view.Size = new Size(576, 432);
                _view.Cursor = Cursors.Cross;
                _view.MouseDown += OnViewMouseDown;
                _view.MouseMove += OnViewMouseMove;
                _view.MouseUp += OnViewMouseUp;
                _view.Paint += OnViewPaint;

                Label hint = new Label();
                hint.Text = "Arrastra para marcar · clic en una marca nueva para quitarla";
                hint.ForeColor = light ? Color.FromArgb(71, 85, 105) : Color.FromArgb(148, 163, 184);
                hint.AutoEllipsis = true;
                hint.Location = new Point(12, 462);
                hint.Size = new Size(340, 20);

                Button cancelBtn = new Button();
                cancelBtn.Text = "Cancelar";
                cancelBtn.DialogResult = DialogResult.Cancel;
                cancelBtn.Location = new Point(364, 456);
                cancelBtn.Size = new Size(96, 30);
                // Opaque approximations of GlassPillButton's neutral pill over the surface
                StylePillButton(cancelBtn,
                    light ? Color.White : Color.FromArgb(47, 49, 56),
                    light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252),
                    light ? Color.FromArgb(203, 213, 225) : Color.FromArgb(75, 78, 86));

                // "Borrar marcas" = erase the watermarks: it confirms and runs the job
                Button okBtn = new Button();
                okBtn.Text = "Borrar marcas";
                okBtn.DialogResult = DialogResult.OK;
                okBtn.Location = new Point(468, 456);
                okBtn.Size = new Size(120, 30);
                // GlassPillButton accent (system blue)
                StylePillButton(okBtn, Color.FromArgb(10, 132, 255), Color.White, Color.FromArgb(64, 160, 255));

                this.Controls.Add(_view);
                this.Controls.Add(hint);
                this.Controls.Add(cancelBtn);
                this.Controls.Add(okBtn);
                this.AcceptButton = okBtn;
                this.CancelButton = cancelBtn;
            }

            private static void StylePillButton(Button b, Color back, Color fore, Color border)
            {
                b.FlatStyle = FlatStyle.Flat;
                b.BackColor = back;
                b.ForeColor = fore;
                b.FlatAppearance.BorderColor = border;
                b.FlatAppearance.BorderSize = 1;
                b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(back, 0.15f);
                b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(back, 0.05f);
                b.Cursor = Cursors.Hand;
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                ApplyThemeWindowAttributes(this.Handle);
            }

            // Same math as PictureBoxSizeMode.Zoom
            private Rectangle ImageRect
            {
                get
                {
                    Image img = _view.Image;
                    Size cs = _view.ClientSize;
                    if (img == null || img.Width <= 0 || img.Height <= 0) return Rectangle.Empty;
                    float ratio = Math.Min((float)cs.Width / img.Width, (float)cs.Height / img.Height);
                    int w = (int)(img.Width * ratio);
                    int h = (int)(img.Height * ratio);
                    return new Rectangle((cs.Width - w) / 2, (cs.Height - h) / 2, w, h);
                }
            }

            public List<int[]> NewRegions()
            {
                Rectangle ir = ImageRect;
                List<int[]> result = new List<int[]>();
                for (int i = 0; i < _newRects.Count; i++)
                {
                    int[] r = ViewRectToImageRect(_newRects[i], ir, _originalSize);
                    if (r[2] > 0 && r[3] > 0) result.Add(r);
                }
                return result;
            }

            private void OnViewMouseDown(object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                _dragStart = e.Location;
                _dragging = true;
                _dragRect = Rectangle.Empty;
            }

            private void OnViewMouseMove(object sender, MouseEventArgs e)
            {
                if (!_dragging) return;
                Rectangle r = Rectangle.FromLTRB(
                    Math.Min(_dragStart.X, e.X), Math.Min(_dragStart.Y, e.Y),
                    Math.Max(_dragStart.X, e.X), Math.Max(_dragStart.Y, e.Y));
                _dragRect = Rectangle.Intersect(r, ImageRect);
                _view.Invalidate();
            }

            private void OnViewMouseUp(object sender, MouseEventArgs e)
            {
                if (!_dragging) return;
                if (_dragRect.Width >= 4 && _dragRect.Height >= 4)
                {
                    _newRects.Add(_dragRect);
                }
                else
                {
                    // Plain click removes a new rectangle; existing regions stay (regions only accumulate)
                    for (int i = _newRects.Count - 1; i >= 0; i--)
                    {
                        if (_newRects[i].Contains(_dragStart))
                        {
                            _newRects.RemoveAt(i);
                            break;
                        }
                    }
                }
                _dragging = false;
                _dragRect = Rectangle.Empty;
                _view.Invalidate();
            }

            private void OnViewPaint(object sender, PaintEventArgs e)
            {
                Rectangle ir = ImageRect;
                if (ir.Width <= 0 || ir.Height <= 0 || _originalSize.Width <= 0 || _originalSize.Height <= 0) return;
                double kx = (double)ir.Width / _originalSize.Width;
                double ky = (double)ir.Height / _originalSize.Height;
                // Existing regions are read-only: fainter fill, no outline
                using (SolidBrush oldFill = new SolidBrush(Color.FromArgb(55, 255, 59, 48)))
                {
                    for (int i = 0; i < _existing.Count; i++)
                    {
                        int[] r = _existing[i];
                        if (r == null || r.Length != 4) continue;
                        e.Graphics.FillRectangle(oldFill,
                            (float)(ir.X + r[0] * kx), (float)(ir.Y + r[1] * ky),
                            (float)(r[2] * kx), (float)(r[3] * ky));
                    }
                }
                using (SolidBrush fill = new SolidBrush(Color.FromArgb(90, 255, 59, 48)))
                using (Pen pen = new Pen(Color.FromArgb(230, 255, 59, 48), 1f))
                {
                    List<Rectangle> rects = new List<Rectangle>(_newRects);
                    if (_dragging && _dragRect.Width > 0 && _dragRect.Height > 0) rects.Add(_dragRect);
                    for (int i = 0; i < rects.Count; i++)
                    {
                        e.Graphics.FillRectangle(fill, rects[i]);
                        e.Graphics.DrawRectangle(pen, rects[i].X, rects[i].Y, rects[i].Width - 1, rects[i].Height - 1);
                    }
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && _view != null && _view.Image != null)
                {
                    Image img = _view.Image;
                    _view.Image = null;
                    img.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        // --- Always-On-Top Live-Acrylic Liquid Glass Floating Shelf ---

        private sealed class ShelfItem
        {
            public string OriginalFilePath;
            public string FilePath;
            public readonly Dictionary<string, string> CachedOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string ActiveMode = "original";
            public string ActiveEnhance = "off";
            public string ActiveWatermark = "off";
            public string ActiveFormat = "png";
            // Manual watermark boxes [x,y,w,h] in EXIF-oriented original pixel coords
            public readonly List<int[]> Regions = new List<int[]>();
            // PNG thumbnail source when FilePath is an SVG
            public string PreviewPath;
            public readonly Dictionary<string, string> CachedPreviews = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public GlassCard CardPanel;
            public BgJob ActiveJob;
            public bool Disposed;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        // Dark/light title bar + rounded corners, shared by the shelf and the watermark editor
        private static void ApplyThemeWindowAttributes(IntPtr hwnd)
        {
            try
            {
                int dark = IsLightTheme ? 0 : 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            }
            catch (Exception)
            {
                // Ignore on older Windows versions
            }
        }

        private sealed class ShelfForm : Form
        {
            private readonly List<ShelfItem> _items = new List<ShelfItem>();
            private readonly GlassHeaderPanel _header;
            private readonly GlassModeBar _modeBar;
            private readonly GlassPillButton _dragAllBtn;
            private readonly GlassPillButton _clearBtn;
            private readonly GlassPillButton _closeBtn;
            private readonly FlowLayoutPanel _flow;
            private readonly EmptyDropZone _emptyZone;
            private readonly GlassFooterPanel _footer;
            private readonly System.Windows.Forms.Timer _animTimer;

            private bool _dragAllDown;
            private Point _dragAllStart;
            private bool _hotKeyRegistered;
            private int _lastToggleTick;

            public bool HotKeyRegistered
            {
                get { return _hotKeyRegistered; }
            }

            public ShelfForm()
            {
                this.Text = "DragImage Estante";
                this.FormBorderStyle = FormBorderStyle.None;
                this.ShowInTaskbar = false;
                this.TopMost = true;
                this.StartPosition = FormStartPosition.Manual;
                this.Size = new Size(356, 388);
                this.DoubleBuffered = true;
                this.BackColor = GetThemeSurfaceColor();
                this.Padding = new Padding(1);
                this.AllowDrop = true;

                _header = new GlassHeaderPanel();
                _modeBar = new GlassModeBar();
                _modeBar.SelectedMode = CurrentBgMode;
                _modeBar.SelectedEnhance = CurrentEnhanceMode;
                _modeBar.SelectedWatermark = CurrentWatermarkMode;
                _modeBar.SelectedFormat = CurrentOutputFormat;
                _modeBar.ModeSelected += delegate(string mode)
                {
                    CurrentBgMode = NormalizeBgMode(mode);
                    _modeBar.SelectedMode = CurrentBgMode;
                    _modeBar.Invalidate();
                    NotifyChromeBgModeChanged(CurrentBgMode);
                    UpdateModeHint();
                };
                _modeBar.EnhanceSelected += delegate(string enh)
                {
                    CurrentEnhanceMode = NormalizeEnhanceMode(enh);
                    _modeBar.SelectedEnhance = CurrentEnhanceMode;
                    _modeBar.Invalidate();
                    NotifyChromeEnhanceModeChanged(CurrentEnhanceMode);
                    UpdateModeHint();
                };
                _modeBar.WatermarkSelected += delegate(string wm)
                {
                    CurrentWatermarkMode = NormalizeWatermarkMode(wm);
                    _modeBar.SelectedWatermark = CurrentWatermarkMode;
                    _modeBar.Invalidate();
                    NotifyChromeWatermarkModeChanged(CurrentWatermarkMode);
                    UpdateModeHint();
                };
                _modeBar.FormatSelected += delegate(string fmt)
                {
                    CurrentOutputFormat = NormalizeOutputFormat(fmt);
                    _modeBar.SelectedFormat = CurrentOutputFormat;
                    _modeBar.Invalidate();
                    NotifyChromeOutputFormatChanged(CurrentOutputFormat);
                    UpdateModeHint();
                };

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

                _flow = new DoubleBufferedFlowPanel();
                _flow.Dock = DockStyle.Fill;
                _flow.BackColor = GetThemeSurfaceColor();
                _flow.AutoScroll = true;
                _flow.Padding = new Padding(10, 4, 10, 6);
                _flow.AllowDrop = true;

                _emptyZone = new EmptyDropZone();
                _emptyZone.Size = new Size(328, 192);
                _flow.Controls.Add(_emptyZone);

                this.Controls.Add(_flow);
                this.Controls.Add(_footer);
                this.Controls.Add(_modeBar);
                this.Controls.Add(_header);

                _animTimer = new System.Windows.Forms.Timer();
                _animTimer.Interval = 50;
                _animTimer.Tick += OnAnimationTick;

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

            public void SetBgModeFromHost(string mode)
            {
                string norm = NormalizeBgMode(mode);
                _modeBar.SelectedMode = norm;
                _modeBar.Invalidate();
                UpdateModeHint();
            }

            public void SetEnhanceModeFromHost(string mode)
            {
                string norm = NormalizeEnhanceMode(mode);
                _modeBar.SelectedEnhance = norm;
                _modeBar.Invalidate();
                UpdateModeHint();
            }

            public void SetWatermarkModeFromHost(string mode)
            {
                _modeBar.SelectedWatermark = NormalizeWatermarkMode(mode);
                _modeBar.Invalidate();
                UpdateModeHint();
            }

            public void SetOutputFormatFromHost(string format)
            {
                _modeBar.SelectedFormat = NormalizeOutputFormat(format);
                _modeBar.Invalidate();
                UpdateModeHint();
            }

            private void UpdateModeHint()
            {
                if (HasActiveJobs())
                {
                    return;
                }
                bool needAi = (CurrentBgMode != "original") || (CurrentEnhanceMode != "off") ||
                    (CurrentWatermarkMode != "off") || (CurrentOutputFormat != "png");
                if (needAi && !IsBgAvailable())
                {
                    SetStatusText("Python/ONNX no detectado; usando Original");
                    return;
                }

                string extra = string.Empty;
                if (CurrentWatermarkMode != "off") extra += " + Marca";
                if (CurrentOutputFormat == "svg") extra += " + SVG";

                string enhText = CurrentEnhanceMode != "off" ? CurrentEnhanceMode.ToUpperInvariant() : string.Empty;
                if (CurrentBgMode == "white")
                {
                    SetStatusText((string.IsNullOrEmpty(enhText)
                        ? "Modo: Fondo blanco automatico (rembg)"
                        : string.Format("Modo: Blanco + Mejorar {0} (IA)", enhText)) + extra);
                }
                else if (CurrentBgMode == "transparent")
                {
                    SetStatusText((string.IsNullOrEmpty(enhText)
                        ? "Modo: Sin fondo PNG transparente (rembg)"
                        : string.Format("Modo: Sin fondo + Mejorar {0} (IA)", enhText)) + extra);
                }
                else if (!string.IsNullOrEmpty(enhText))
                {
                    SetStatusText(string.Format("Modo: Mejorar calidad {0} (IA)", enhText) + extra);
                }
                else if (!string.IsNullOrEmpty(extra))
                {
                    SetStatusText("Modo: Original" + extra);
                }
                else
                {
                    SetStatusText("Arrastra cualquier miniatura a tu editor favorito");
                }
            }

            private bool HasActiveJobs()
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].CardPanel.IsProcessing || _items[i].CardPanel.IsQueued)
                    {
                        return true;
                    }
                }
                return false;
            }

            private void EnsureAnimTimerRunning()
            {
                if (!_animTimer.Enabled)
                {
                    _animTimer.Start();
                }
            }

            private void OnAnimationTick(object sender, EventArgs e)
            {
                bool anyBusy = false;
                bool anyFlashing = false;
                int pendingCount = 0;
                float activeProg = 0f;
                string activeLabel = string.Empty;

                for (int i = 0; i < _items.Count; i++)
                {
                    ShelfItem item = _items[i];
                    GlassCard card = item.CardPanel;
                    if (card.IsQueued || card.IsProcessing)
                    {
                        anyBusy = true;
                        pendingCount++;
                    }

                    if (card.IsQueued)
                    {
                        card.ShimmerPhase = (card.ShimmerPhase + 0.045f) % 1f;
                        card.Invalidate();
                    }
                    else if (card.IsProcessing)
                    {
                        card.ShimmerPhase = (card.ShimmerPhase + 0.055f) % 1f;
                        double enhExtra = item.ActiveJob != null && item.ActiveJob.EnhanceMode != "off" ? 3.0 : 0.0;
                        double est = Math.Max(2.0, BgWorker.EstimatedSeconds + enhExtra + (BgWorker.IsModelReady ? 0.0 : 2.0));
                        double elapsed = item.ActiveJob != null
                            ? (DateTime.UtcNow - item.ActiveJob.StartedUtc).TotalSeconds
                            : 0.0;
                        float target = (float)Math.Min(0.94, Math.Max(0.10, elapsed / est));
                        float nextProg = card.Progress + ((target - card.Progress) * 0.12f);
                        card.Progress = Math.Min(0.94f, Math.Max(card.Progress, nextProg));
                        if (card.Progress >= 0.22f &&
                            card.StageLabel != "Cargando IA..." &&
                            !card.StageLabel.StartsWith("Descargando") &&
                            !card.StageLabel.StartsWith("Marca") &&
                            !card.StageLabel.StartsWith("HD"))
                        {
                            card.StageLabel = string.Format("{0}%", (int)Math.Round(card.Progress * 100f));
                        }
                        activeProg = card.Progress;
                        activeLabel = card.StageLabel;
                        card.Invalidate();
                    }
                    else if (card.DoneFlash > 0f)
                    {
                        anyFlashing = true;
                        card.DoneFlash = Math.Max(0f, card.DoneFlash - 0.07f);
                        card.Invalidate();
                    }
                }

                if (anyBusy)
                {
                    _footer.IsBusy = true;
                    _footer.Progress = activeProg > 0f ? activeProg : 0.08f;
                    if (activeLabel == "Descargando...")
                    {
                        _footer.StatusText = "Descargando modelo IA (solo una vez)...";
                    }
                    else if (activeLabel == "Cargando IA...")
                    {
                        _footer.StatusText = "Cargando modelo IA (solo la primera vez)...";
                    }
                    else if (pendingCount > 1)
                    {
                        _footer.StatusText = string.Format("Procesando con IA... ({0} en cola)", pendingCount);
                    }
                    else if (activeLabel.StartsWith("HD"))
                    {
                        _footer.StatusText = string.Format("Mejorando calidad... {0}%", (int)Math.Round(_footer.Progress * 100f));
                    }
                    else
                    {
                        _footer.StatusText = string.Format("Procesando con IA... {0}%", (int)Math.Round(_footer.Progress * 100f));
                    }
                    _footer.Invalidate();
                }
                else
                {
                    if (_footer.IsBusy)
                    {
                        _footer.IsBusy = false;
                        _footer.Progress = 0f;
                        _footer.Invalidate();
                    }
                    if (!anyFlashing)
                    {
                        _animTimer.Stop();
                    }
                }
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
                ApplyThemeWindowAttributes();
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
                _hotKeyRegistered = RegisterHotKey(
                    this.Handle,
                    HOTKEY_TOGGLE_SHELF,
                    CurrentHotKeyMods | MOD_NOREPEAT,
                    CurrentHotKeyVk);
            }

            protected override void OnHandleDestroyed(EventArgs e)
            {
                SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                if (_hotKeyRegistered)
                {
                    UnregisterHotKey(this.Handle, HOTKEY_TOGGLE_SHELF);
                    _hotKeyRegistered = false;
                }
                base.OnHandleDestroyed(e);
            }

            private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
            {
                if (CurrentThemeMode == "auto" && !this.IsDisposed && this.IsHandleCreated)
                {
                    try
                    {
                        this.BeginInvoke(new MethodInvoker(ApplyTheme));
                    }
                    catch (Exception)
                    {
                        // Ignore during shutdown
                    }
                }
            }

            public bool SetHotKey(uint mods, uint vk, string label)
            {
                if (_hotKeyRegistered && this.IsHandleCreated)
                {
                    UnregisterHotKey(this.Handle, HOTKEY_TOGGLE_SHELF);
                    _hotKeyRegistered = false;
                }
                CurrentHotKeyMods = mods;
                CurrentHotKeyVk = vk;
                if (!string.IsNullOrEmpty(label))
                {
                    CurrentShortcut = label;
                }
                if (this.IsHandleCreated)
                {
                    _hotKeyRegistered = RegisterHotKey(
                        this.Handle,
                        HOTKEY_TOGGLE_SHELF,
                        CurrentHotKeyMods | MOD_NOREPEAT,
                        CurrentHotKeyVk);
                }
                return _hotKeyRegistered;
            }

            private void ApplyThemeWindowAttributes()
            {
                Program.ApplyThemeWindowAttributes(this.Handle);
            }

            public void ApplyTheme()
            {
                Color surface = GetThemeSurfaceColor();
                this.BackColor = surface;
                if (_flow != null)
                {
                    _flow.BackColor = surface;
                }
                ApplyThemeWindowAttributes();
                bool light = IsLightTheme;
                Color menuBg = light ? Color.FromArgb(248, 250, 252) : Color.FromArgb(22, 25, 34);
                Color menuFg = light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252);
                for (int i = 0; i < _items.Count; i++)
                {
                    GlassCard card = _items[i].CardPanel;
                    if (card != null && card.ContextMenuStrip != null)
                    {
                        card.ContextMenuStrip.BackColor = menuBg;
                        card.ContextMenuStrip.ForeColor = menuFg;
                    }
                }
                this.Invalidate(true);
                this.Update();
            }

            protected override void OnVisibleChanged(EventArgs e)
            {
                base.OnVisibleChanged(e);
                if (this.Visible)
                {
                    ApplyTheme();
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_TOGGLE_SHELF)
                {
                    ToggleShelf(null, null);
                    return;
                }
                base.WndProc(ref m);
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                Color surface = GetThemeSurfaceColor();
                e.Graphics.Clear(surface);

                bool light = IsLightTheme;
                Rectangle sheenRect = new Rectangle(0, 0, this.Width, 42);
                using (LinearGradientBrush sheen = new LinearGradientBrush(
                    sheenRect,
                    light ? Color.FromArgb(155, 255, 255, 255) : Color.FromArgb(26, 255, 255, 255),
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
                bool light = IsLightTheme;

                RectangleF outer = new RectangleF(0.5f, 0.5f, this.Width - 1.5f, this.Height - 1.5f);
                using (GraphicsPath borderPath = CreateRoundedRect(outer, 10f))
                {
                    DrawDiagonalGlassBorder(g, borderPath, outer, 160, 32, 90);
                }

                using (Pen topSpecular = new Pen(light ? Color.FromArgb(200, 255, 255, 255) : Color.FromArgb(115, 255, 255, 255), 1f))
                {
                    g.DrawLine(topSpecular, 10, 1, this.Width - 11, 1);
                }
                using (Pen headerDivider = new Pen(light ? Color.FromArgb(26, 15, 23, 42) : Color.FromArgb(32, 255, 255, 255), 1f))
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

            public bool ToggleShelf(int? x, int? y)
            {
                int now = Environment.TickCount;
                if (_lastToggleTick != 0 && unchecked(now - _lastToggleTick) < 250)
                {
                    return this.Visible;
                }
                _lastToggleTick = now;

                if (this.Visible)
                {
                    this.Hide();
                    return false;
                }

                ShowShelfAt(x, y);
                return this.Visible;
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
                SetWindowPos(this.Handle, HWND_TOPMOST, targetX, targetY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                this.BringToFront();
            }

            public void AddFile(string filePath)
            {
                AddFile(filePath, CurrentBgMode, CurrentEnhanceMode, CurrentWatermarkMode, CurrentOutputFormat);
            }

            public void AddFile(string filePath, string requestedBg, string requestedEnhance, string requestedWm, string requestedFmt)
            {
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                {
                    return;
                }

                for (int i = 0; i < _items.Count; i++)
                {
                    if (string.Equals(_items[i].OriginalFilePath, filePath, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(_items[i].FilePath, filePath, StringComparison.OrdinalIgnoreCase))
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
                card.Thumbnail = LoadThumbnail(filePath);

                GlassPillButton removeBtn = new GlassPillButton();
                removeBtn.Text = "×";
                removeBtn.IsDanger = true;
                removeBtn.IsCircular = true;
                removeBtn.Size = new Size(20, 20);
                removeBtn.Location = new Point(76, 4);
                removeBtn.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);

                ShelfItem item = new ShelfItem();
                item.OriginalFilePath = filePath;
                item.FilePath = filePath;
                item.ActiveMode = "original";
                item.ActiveEnhance = "off";
                item.CardPanel = card;

                removeBtn.Click += delegate
                {
                    RemoveItem(item);
                };

                card.ContextMenuStrip = BuildCardContextMenu(item);
                WireCardHoverAndDrag(card, item);

                card.Controls.Add(removeBtn);
                removeBtn.BringToFront();

                _items.Add(item);
                _flow.Controls.Add(card);
                _flow.ScrollControlIntoView(card);
                UpdateChrome();

                string effectiveBg = NormalizeBgMode(requestedBg);
                string effectiveEnhance = NormalizeEnhanceMode(requestedEnhance);
                string effectiveWm = NormalizeWatermarkMode(requestedWm);
                string effectiveFmt = NormalizeOutputFormat(requestedFmt);
                if (effectiveBg != "original" || effectiveEnhance != "off" || effectiveWm != "off" || effectiveFmt != "png")
                {
                    if (IsBgAvailable())
                    {
                        StartProcessing(item, effectiveBg, effectiveEnhance, effectiveWm, effectiveFmt);
                    }
                    else
                    {
                        SetStatusText("Python/ONNX no disponible; usando Original");
                    }
                }
            }

            private static string BuildModeBadge(string bg, string enh, string fmt)
            {
                bool svg = fmt == "svg";
                string b = string.Empty;
                if (bg == "transparent") b = svg ? "SVG" : "PNG";
                else if (bg == "white") b = svg ? "BLANCO SVG" : "BLANCO";
                else if (svg) b = "SVG";

                if (!string.IsNullOrEmpty(enh) && enh != "off")
                {
                    string e = enh.ToUpperInvariant();
                    return string.IsNullOrEmpty(b) ? ("HD " + e) : (b + " " + e);
                }
                return b;
            }

            // Deterministic "x,y,w,h;x,y,w,h" so equal regions hit the same cache entry
            private static string RegionsKey(List<int[]> regions)
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < regions.Count; i++)
                {
                    if (i > 0) sb.Append(';');
                    int[] r = regions[i];
                    for (int j = 0; j < r.Length; j++)
                    {
                        if (j > 0) sb.Append(',');
                        sb.Append(r[j]);
                    }
                }
                return sb.ToString();
            }

            private static string BuildCacheKey(string bg, string enh, string wm, string fmt, List<int[]> regions)
            {
                return bg + "|" + enh + "|" + wm + "|" + fmt + "|" + RegionsKey(regions);
            }

            private static string BuildOutputFileName(string originalPath, string bg, string enh, string wm, string fmt, bool hasRegions)
            {
                string baseName = Path.GetFileNameWithoutExtension(originalPath);
                if (string.IsNullOrEmpty(baseName))
                {
                    baseName = "imagen";
                }
                StringBuilder sb = new StringBuilder(baseName);
                if (wm != "off" || hasRegions)
                {
                    sb.Append("_limpia");
                }
                if (bg == "white")
                {
                    sb.Append("_blanco");
                }
                else if (bg == "transparent")
                {
                    sb.Append("_transparente");
                }
                if (!string.IsNullOrEmpty(enh) && enh != "off")
                {
                    sb.Append("_");
                    sb.Append(enh);
                }
                sb.Append(fmt == "svg" ? "_vector.svg" : ".png");
                return sb.ToString();
            }

            private ContextMenuStrip BuildCardContextMenu(ShelfItem item)
            {
                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Renderer = new ToolStripProfessionalRenderer(new ThemeMenuColorTable());
                bool light = IsLightTheme;
                menu.BackColor = light ? Color.FromArgb(248, 250, 252) : Color.FromArgb(22, 25, 34);
                menu.ForeColor = light ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252);
                menu.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);

                ToolStripMenuItem origItem = new ToolStripMenuItem("Original");
                ToolStripMenuItem whiteItem = new ToolStripMenuItem("Fondo blanco");
                ToolStripMenuItem transItem = new ToolStripMenuItem("Sin fondo (Transparente)");

                ToolStripMenuItem enhOffItem = new ToolStripMenuItem("Mejorar: Off");
                ToolStripMenuItem enh1xItem = new ToolStripMenuItem("Mejorar: 1x (Nitidez)");
                ToolStripMenuItem enh2xItem = new ToolStripMenuItem("Mejorar: 2x (HD)");
                ToolStripMenuItem enh4xItem = new ToolStripMenuItem("Mejorar: 4x (Ultra HD)");

                ToolStripMenuItem wmOffItem = new ToolStripMenuItem("Marca de agua: Off");
                ToolStripMenuItem wmAutoItem = new ToolStripMenuItem("Marca de agua: Auto");
                ToolStripMenuItem markItem = new ToolStripMenuItem("Marcar marca de agua\u2026");

                ToolStripMenuItem fmtPngItem = new ToolStripMenuItem("Formato: PNG");
                ToolStripMenuItem fmtSvgItem = new ToolStripMenuItem("Formato: SVG");

                ToolStripMenuItem removeItem = new ToolStripMenuItem("Quitar del estante");

                origItem.Click += delegate { StartProcessing(item, "original", item.ActiveEnhance, item.ActiveWatermark, item.ActiveFormat); };
                whiteItem.Click += delegate { StartProcessing(item, "white", item.ActiveEnhance, item.ActiveWatermark, item.ActiveFormat); };
                transItem.Click += delegate { StartProcessing(item, "transparent", item.ActiveEnhance, item.ActiveWatermark, item.ActiveFormat); };

                enhOffItem.Click += delegate { StartProcessing(item, item.ActiveMode, "off", item.ActiveWatermark, item.ActiveFormat); };
                enh1xItem.Click += delegate { StartProcessing(item, item.ActiveMode, "1x", item.ActiveWatermark, item.ActiveFormat); };
                enh2xItem.Click += delegate { StartProcessing(item, item.ActiveMode, "2x", item.ActiveWatermark, item.ActiveFormat); };
                enh4xItem.Click += delegate { StartProcessing(item, item.ActiveMode, "4x", item.ActiveWatermark, item.ActiveFormat); };

                wmOffItem.Click += delegate { StartProcessing(item, item.ActiveMode, item.ActiveEnhance, "off", item.ActiveFormat); };
                wmAutoItem.Click += delegate { StartProcessing(item, item.ActiveMode, item.ActiveEnhance, "auto", item.ActiveFormat); };
                fmtPngItem.Click += delegate { StartProcessing(item, item.ActiveMode, item.ActiveEnhance, item.ActiveWatermark, "png"); };
                fmtSvgItem.Click += delegate { StartProcessing(item, item.ActiveMode, item.ActiveEnhance, item.ActiveWatermark, "svg"); };

                markItem.Click += delegate { OpenWatermarkEditor(item); };
                removeItem.Click += delegate { RemoveItem(item); };

                menu.Opening += delegate
                {
                    bool avail = IsBgAvailable();
                    origItem.Checked = (item.ActiveMode == "original");
                    whiteItem.Checked = (item.ActiveMode == "white");
                    transItem.Checked = (item.ActiveMode == "transparent");
                    whiteItem.Enabled = avail || IsCached(item, "white", item.ActiveEnhance, item.ActiveWatermark, item.ActiveFormat);
                    transItem.Enabled = avail || IsCached(item, "transparent", item.ActiveEnhance, item.ActiveWatermark, item.ActiveFormat);

                    enhOffItem.Checked = (item.ActiveEnhance == "off");
                    enh1xItem.Checked = (item.ActiveEnhance == "1x");
                    enh2xItem.Checked = (item.ActiveEnhance == "2x");
                    enh4xItem.Checked = (item.ActiveEnhance == "4x");
                    enh1xItem.Enabled = avail || IsCached(item, item.ActiveMode, "1x", item.ActiveWatermark, item.ActiveFormat);
                    enh2xItem.Enabled = avail || IsCached(item, item.ActiveMode, "2x", item.ActiveWatermark, item.ActiveFormat);
                    enh4xItem.Enabled = avail || IsCached(item, item.ActiveMode, "4x", item.ActiveWatermark, item.ActiveFormat);

                    wmOffItem.Checked = (item.ActiveWatermark == "off");
                    wmAutoItem.Checked = (item.ActiveWatermark == "auto");
                    wmAutoItem.Enabled = avail || IsCached(item, item.ActiveMode, item.ActiveEnhance, "auto", item.ActiveFormat);
                    fmtPngItem.Checked = (item.ActiveFormat == "png");
                    fmtSvgItem.Checked = (item.ActiveFormat == "svg");
                    fmtSvgItem.Enabled = avail || IsCached(item, item.ActiveMode, item.ActiveEnhance, item.ActiveWatermark, "svg");
                };

                menu.Items.Add(origItem);
                menu.Items.Add(whiteItem);
                menu.Items.Add(transItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(enhOffItem);
                menu.Items.Add(enh1xItem);
                menu.Items.Add(enh2xItem);
                menu.Items.Add(enh4xItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(wmOffItem);
                menu.Items.Add(wmAutoItem);
                menu.Items.Add(markItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(fmtPngItem);
                menu.Items.Add(fmtSvgItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(removeItem);
                return menu;
            }

            private static bool IsCached(ShelfItem item, string bg, string enh, string wm, string fmt)
            {
                return item.CachedOutputs.ContainsKey(BuildCacheKey(bg, enh, wm, fmt, item.Regions));
            }

            private void SwitchItemToFile(
                ShelfItem item,
                string filePath,
                string mode,
                string enhance,
                string watermark,
                string format,
                string previewPath,
                string badge,
                bool checkerboard,
                bool flashDone)
            {
                if (item.Disposed || string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                {
                    return;
                }
                GlassCard card = item.CardPanel;
                item.FilePath = filePath;
                item.ActiveMode = mode;
                item.ActiveEnhance = enhance;
                item.ActiveWatermark = watermark;
                item.ActiveFormat = format;
                item.PreviewPath = previewPath;
                card.IsQueued = false;
                card.IsProcessing = false;
                card.Progress = 0f;
                card.StageLabel = string.Empty;
                card.FileName = Path.GetFileName(filePath);
                card.ModeBadge = badge;
                card.ShowCheckerboard = checkerboard;
                card.DoneFlash = flashDone ? 1.0f : 0f;

                Image oldThumb = card.Thumbnail;
                bool hasPreview = !string.IsNullOrEmpty(previewPath) && File.Exists(previewPath);
                card.Thumbnail = LoadThumbnail(hasPreview ? previewPath : filePath);
                if (oldThumb != null)
                {
                    oldThumb.Dispose();
                }

                card.Invalidate();
                if (flashDone)
                {
                    EnsureAnimTimerRunning();
                }
            }

            private static void AdoptRegions(ShelfItem item, List<int[]> regions)
            {
                item.Regions.Clear();
                item.Regions.AddRange(regions);
            }

            private void OpenWatermarkEditor(ShelfItem item)
            {
                if (item == null || item.Disposed) return;
                Size orig = OrientedPixelSize(item.OriginalFilePath);
                // PreviewPath is the PNG render when FilePath is an SVG; GDI+ can't load the SVG itself
                string shown = (!string.IsNullOrEmpty(item.PreviewPath) && File.Exists(item.PreviewPath)) ? item.PreviewPath : item.FilePath;
                bool isSvg = string.Equals(Path.GetExtension(shown), ".svg", StringComparison.OrdinalIgnoreCase);
                Bitmap bmp = (orig.Width > 0 && orig.Height > 0 && !isSvg) ? LoadOrientedBitmap(shown) : null;
                if (bmp == null)
                {
                    SetStatusText("No se pudo abrir la imagen para marcar");
                    return;
                }
                List<int[]> added;
                using (WatermarkEditorForm editor = new WatermarkEditorForm(bmp, orig, new List<int[]>(item.Regions)))
                {
                    if (editor.ShowDialog(this) != DialogResult.OK) return;
                    added = editor.NewRegions();
                }
                // Item may have been removed (e.g. host cleared the shelf) while the dialog was open
                if (item.Disposed || added.Count == 0) return;
                // item.Regions adopts these only once the job succeeds (see StartProcessing)
                List<int[]> regions = new List<int[]>(item.Regions);
                regions.AddRange(added);
                StartProcessing(item, item.ActiveMode, item.ActiveEnhance, item.ActiveWatermark, item.ActiveFormat, regions);
            }

            private void StartProcessing(ShelfItem item, string targetBg, string targetEnhance, string targetWm, string targetFmt, List<int[]> newRegions = null)
            {
                if (item == null || item.Disposed)
                {
                    return;
                }

                string bg = NormalizeBgMode(targetBg);
                string enh = NormalizeEnhanceMode(targetEnhance);
                string wm = NormalizeWatermarkMode(targetWm);
                string fmt = NormalizeOutputFormat(targetFmt);
                // Keep regions from an editor job still running, so changing another option doesn't drop them
                List<int[]> regions = new List<int[]>(newRegions ?? (item.ActiveJob != null && item.ActiveJob.Regions != null ? item.ActiveJob.Regions : item.Regions));
                if (item.ActiveJob != null)
                {
                    item.ActiveJob.Cancelled = true;
                    item.ActiveJob = null;
                }

                if (bg == "original" && enh == "off" && wm == "off" && fmt == "png" && regions.Count == 0)
                {
                    SwitchItemToFile(item, item.OriginalFilePath, "original", "off", "off", "png", null, string.Empty, false, false);
                    UpdateModeHint();
                    return;
                }

                string cacheKey = BuildCacheKey(bg, enh, wm, fmt, regions);
                string cachedPath;
                if (item.CachedOutputs.TryGetValue(cacheKey, out cachedPath) &&
                    !string.IsNullOrEmpty(cachedPath) &&
                    File.Exists(cachedPath))
                {
                    string cachedPreview;
                    item.CachedPreviews.TryGetValue(cacheKey, out cachedPreview);
                    AdoptRegions(item, regions);
                    SwitchItemToFile(item, cachedPath, bg, enh, wm, fmt, cachedPreview, BuildModeBadge(bg, enh, fmt), bg == "transparent", true);
                    UpdateModeHint();
                    return;
                }

                if (!IsBgAvailable())
                {
                    SetStatusText("Python/ONNX no disponible; usando Original");
                    return;
                }

                string rootDir = Path.Combine(Path.GetTempPath(), "DragImage");
                string outDir = Path.Combine(rootDir, "bg_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(outDir);
                string outPath = Path.Combine(outDir, BuildOutputFileName(item.OriginalFilePath, bg, enh, wm, fmt, regions.Count > 0));

                GlassCard card = item.CardPanel;
                card.IsQueued = true;
                card.IsProcessing = false;
                card.Progress = 0.04f;
                card.StageLabel = "En cola...";
                card.Invalidate();

                BgJob job = new BgJob();
                job.Id = Guid.NewGuid().ToString("N");
                job.InputPath = item.OriginalFilePath;
                job.OutputPath = outPath;
                job.Mode = bg;
                job.EnhanceMode = enh;
                job.WatermarkMode = wm;
                job.Regions = regions;
                job.OutputFormat = fmt;
                job.StartedUtc = DateTime.UtcNow;

                job.OnStart = delegate
                {
                    if (this.IsDisposed || !this.IsHandleCreated) return;
                    try
                    {
                        this.BeginInvoke(new MethodInvoker(delegate
                        {
                            if (this.IsDisposed || item.Disposed || job.Cancelled) return;
                            job.StartedUtc = DateTime.UtcNow;
                            card.IsQueued = false;
                            card.IsProcessing = true;
                            card.Progress = Math.Max(card.Progress, 0.08f);
                            card.StageLabel = enh != "off" ? ("HD " + enh.ToUpperInvariant()) : (BgWorker.IsModelReady ? "Procesando..." : "Cargando IA...");
                            card.Invalidate();
                            EnsureAnimTimerRunning();
                        }));
                    }
                    catch (Exception) { }
                };

                job.OnProgress = delegate(string stage, int pct)
                {
                    if (this.IsDisposed || !this.IsHandleCreated) return;
                    try
                    {
                        this.BeginInvoke(new MethodInvoker(delegate
                        {
                            if (this.IsDisposed || item.Disposed || job.Cancelled) return;
                            float milestone = Math.Max(0f, Math.Min(0.92f, pct / 100f));
                            card.Progress = Math.Max(card.Progress, milestone);
                            if (stage == "downloading_model")
                            {
                                card.StageLabel = "Descargando...";
                            }
                            else if (stage == "loading_model" || stage == "loading_enhancer")
                            {
                                card.StageLabel = "Cargando IA...";
                            }
                            else if (stage == "enhance")
                            {
                                card.StageLabel = string.Format("HD {0}%", pct);
                            }
                            else if (stage == "watermark")
                            {
                                card.StageLabel = string.Format("Marca {0}%", pct);
                            }
                            else if (stage == "wm_download")
                            {
                                card.StageLabel = string.Format("Descargando modelo {0}%", pct);
                            }
                            else if (stage == "mask")
                            {
                                card.StageLabel = "Detectando...";
                            }
                            else if (stage == "compose")
                            {
                                card.StageLabel = "Refinando...";
                            }
                            card.Invalidate();
                        }));
                    }
                    catch (Exception) { }
                };

                job.OnComplete = delegate(bool ok, string outputPath, string errorMsg)
                {
                    if (this.IsDisposed || !this.IsHandleCreated) return;
                    try
                    {
                        this.BeginInvoke(new MethodInvoker(delegate
                        {
                            if (this.IsDisposed || item.Disposed || job.Cancelled) return;
                            if (item.ActiveJob == job)
                            {
                                item.ActiveJob = null;
                            }

                            if (ok && !string.IsNullOrEmpty(outputPath) && File.Exists(outputPath))
                            {
                                item.CachedOutputs[cacheKey] = outputPath;
                                item.CachedPreviews[cacheKey] = job.PreviewPath;
                                AdoptRegions(item, regions);
                                SwitchItemToFile(item, outputPath, bg, enh, wm, fmt, job.PreviewPath, BuildModeBadge(bg, enh, fmt), bg == "transparent", true);
                                if ((job.Engine ?? string.Empty).Contains("wm:none"))
                                {
                                    SetStatusText("No se detectó texto; usa «Marcar marca de agua…»");
                                }
                                else if (!HasActiveJobs())
                                {
                                    SetStatusText("¡Listo! Arrastra la miniatura a tu editor");
                                }
                            }
                            else
                            {
                                card.IsQueued = false;
                                card.IsProcessing = false;
                                card.Progress = 0f;
                                card.StageLabel = string.Empty;
                                card.Invalidate();
                                SetStatusText(string.IsNullOrEmpty(errorMsg)
                                    ? "Error al procesar; usando Original"
                                    : "Error IA: " + errorMsg);
                            }
                            UpdateChrome();
                        }));
                    }
                    catch (Exception) { }
                };

                item.ActiveJob = job;
                BgWorker.Enqueue(job);
                EnsureAnimTimerRunning();
            }

            private void WireCardHoverAndDrag(GlassCard card, ShelfItem item)
            {
                bool down = false;
                Point downPt = Point.Empty;

                card.MouseEnter += delegate { card.SetHovered(true); };
                card.MouseLeave += delegate { card.SetHovered(false); };

                card.MouseDown += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left)
                    {
                        down = true;
                        downPt = e.Location;
                    }
                };
                card.MouseMove += delegate(object s, MouseEventArgs e)
                {
                    if (down && e.Button == MouseButtons.Left)
                    {
                        if (Math.Abs(e.X - downPt.X) > 4 || Math.Abs(e.Y - downPt.Y) > 4)
                        {
                            down = false;
                            if (card.IsProcessing || card.IsQueued)
                            {
                                SetStatusText("Espera un momento, procesando fondo...");
                                return;
                            }
                            if (File.Exists(item.FilePath))
                            {
                                DataObject data = new DataObject(
                                    DataFormats.FileDrop,
                                    new string[] { item.FilePath }
                                );
                                card.DoDragDrop(data, DragDropEffects.Copy);
                            }
                        }
                    }
                };
                card.MouseUp += delegate
                {
                    down = false;
                };
            }

            private void StartDragAll()
            {
                List<string> paths = new List<string>();
                for (int i = 0; i < _items.Count; i++)
                {
                    ShelfItem it = _items[i];
                    if (!it.CardPanel.IsProcessing && !it.CardPanel.IsQueued && File.Exists(it.FilePath))
                    {
                        paths.Add(it.FilePath);
                    }
                }
                if (paths.Count == 0)
                {
                    if (HasActiveJobs())
                    {
                        SetStatusText("Espera a que termine el procesamiento");
                    }
                    return;
                }
                DataObject data = new DataObject(DataFormats.FileDrop, paths.ToArray());
                _dragAllBtn.DoDragDrop(data, DragDropEffects.Copy);
            }

            private void RemoveItem(ShelfItem item)
            {
                item.Disposed = true;
                if (item.ActiveJob != null)
                {
                    item.ActiveJob.Cancelled = true;
                    item.ActiveJob = null;
                }
                _items.Remove(item);
                _flow.Controls.Remove(item.CardPanel);
                DisposeCardImages(item.CardPanel);
                item.CardPanel.Dispose();
                if (_items.Count == 0 && _emptyZone.Parent != _flow)
                {
                    _flow.Controls.Add(_emptyZone);
                }
                UpdateChrome();
                UpdateModeHint();
            }

            public void ClearItems()
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    _items[i].Disposed = true;
                    if (_items[i].ActiveJob != null)
                    {
                        _items[i].ActiveJob.Cancelled = true;
                        _items[i].ActiveJob = null;
                    }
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
                UpdateModeHint();
            }

            private static void DisposeCardImages(GlassCard card)
            {
                if (card != null && card.Thumbnail != null)
                {
                    card.Thumbnail.Dispose();
                    card.Thumbnail = null;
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
