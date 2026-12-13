using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SharpestInjector;

namespace NoFocusLossGUI
{
    public partial class MainWindow : Window
    {
        private class FadeState
        {
            public float OriginalVolume = 1.0f;
            public float CurrentVolume = 1.0f;
            public bool IsFadedOut = false;
        }

        public List<ProcessInfo> ProcessBindTest = new List<ProcessInfo>();
        private PeFile Dll32;
        private PeFile Dll64;

        private readonly DispatcherTimer _fadeTimer;
        private readonly Dictionary<int, FadeState> _fadeStates = new Dictionary<int, FadeState>();
        private const int TimerIntervalMs = 30;
        private int _cleanupTickCounter = 0;
        private bool _isInitialized = false;

        private static readonly string SettingsPath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.txt");

        public MainWindow()
        {
            InitializeComponent();
            LoadSettings();
            _isInitialized = true;

            Dll32 = PeFile.Parse("NoFocusLoss.dll");
            Dll64 = PeFile.Parse("NoFocusLoss64.dll");

            _fadeTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(TimerIntervalMs)
            };
            _fadeTimer.Tick += FadeTimer_Tick;
            _fadeTimer.Start();

            this.Loaded += (s, e) => RefreshProcesses();
            this.Closing += MainWindow_Closing;
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                    return;

                foreach (var line in File.ReadAllLines(SettingsPath))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0)
                        continue;

                    string key = line.Substring(0, idx).Trim();
                    string val = line.Substring(idx + 1).Trim();

                    if (key == "AutoFade" && bool.TryParse(val, out bool autoFade))
                    {
                        AutoFadeCheckBox.IsChecked = autoFade;
                    }
                    else if (key == "InactiveVolume" &&
                             double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double vol))
                    {
                        InactiveVolumeSlider.Value = Math.Max(0, Math.Min(100, vol));
                    }
                    else if (key == "FadeSpeed" &&
                             double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double speed))
                    {
                        FadeSpeedSlider.Value = Math.Max(0, Math.Min(2.0, speed));
                    }
                }
            }
            catch
            {
            }
        }

        private void SaveSettings()
        {
            if (!_isInitialized)
                return;

            try
            {
                var lines = new[]
                {
                    "AutoFade=" + (AutoFadeCheckBox.IsChecked == true ? "true" : "false"),
                    "InactiveVolume=" + InactiveVolumeSlider.Value.ToString("F0", CultureInfo.InvariantCulture),
                    "FadeSpeed=" + FadeSpeedSlider.Value.ToString("F1", CultureInfo.InvariantCulture)
                };
                File.WriteAllLines(SettingsPath, lines);
            }
            catch
            {
            }
        }

        private void Refresh(object sender, RoutedEventArgs e)
        {
            RefreshProcesses();
        }

        private void RefreshProcesses()
        {
            ProcessBindTest.Clear();

            var injectedPids = new HashSet<int>();
            foreach (var item in InjectedProcesses.Items)
            {
                if (item is ProcessInfo injectedProc)
                    injectedPids.Add(GetProcessIdSafe(injectedProc));
            }

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var proc = Injector.GetProcessInfo(process);

                    if (proc.Modules.Count == 0 || proc.WindowHandle == IntPtr.Zero)
                        continue;

                    if (injectedPids.Contains(process.Id))
                        continue;

                    string fileName = Path.GetFileName(proc.Modules.First().Value.Path);
                    proc.FileName = fileName;

                    ProcessBindTest.Add(proc);
                }
                catch
                {
                }
            }

            ProcessBindTest = ProcessBindTest
                .OrderBy(x => x.ToString(), StringComparer.OrdinalIgnoreCase)
                .ToList();

            ApplySearchFilter();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplySearchFilter();
        }

        private void ApplySearchFilter()
        {
            if (Processes == null)
                return;

            string query = SearchBox != null ? SearchBox.Text.Trim() : "";
            Processes.Items.Clear();

            foreach (var proc in ProcessBindTest)
            {
                if (string.IsNullOrEmpty(query) ||
                    proc.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Processes.Items.Add(proc);
                }
            }
        }

        private void Inject(object sender, RoutedEventArgs e)
        {
            var selected = Processes.SelectedItem as ProcessInfo;
            if (selected == null)
                return;

            PeFile dll = selected.Is64Bit ? Dll64 : Dll32;
            Injector.Inject(selected, dll);

            ProcessBindTest.Remove(selected);
            Processes.Items.Remove(selected);
            InjectedProcesses.Items.Add(selected);
        }

        private void Unload(object sender, RoutedEventArgs e)
        {
            var selected = InjectedProcesses.SelectedItem as ProcessInfo;
            if (selected == null)
                return;

            int pid = GetProcessIdSafe(selected);
            bool alive = pid > 0 && IsProcessRunning(pid);

            if (alive)
            {
                try
                {
                    PeFile dll = selected.Is64Bit ? Dll64 : Dll32;
                    Injector.Unload(selected, dll);
                }
                catch
                {
                }
            }

            if (pid > 0 && _fadeStates.TryGetValue(pid, out FadeState state))
            {
                if (alive)
                    AudioMuter.SetProcessVolume(pid, state.OriginalVolume);

                _fadeStates.Remove(pid);
            }

            InjectedProcesses.Items.Remove(selected);

            if (alive)
            {
                ProcessBindTest.Add(selected);
                ApplySearchFilter();
            }
        }

        private void InactiveVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (InactiveVolumeText != null)
                InactiveVolumeText.Text = string.Format("{0:0}%", e.NewValue);

            SaveSettings();
        }

        private void FadeSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (FadeSpeedText != null)
                FadeSpeedText.Text = e.NewValue <= 0.01 ? "즉시" : string.Format("{0:0.0}초", e.NewValue);

            SaveSettings();
        }

        private void AutoFadeCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (AutoFadeCheckBox != null && AutoFadeCheckBox.IsChecked == false)
            {
                foreach (var kv in _fadeStates)
                {
                    if (kv.Value.IsFadedOut)
                    {
                        AudioMuter.SetProcessVolume(kv.Key, kv.Value.OriginalVolume);
                        kv.Value.CurrentVolume = kv.Value.OriginalVolume;
                        kv.Value.IsFadedOut = false;
                    }
                }
            }

            SaveSettings();
        }

        private void FadeTimer_Tick(object sender, EventArgs e)
        {
            if (InjectedProcesses.Items.Count == 0)
                return;

            // 약 1초마다 종료된 프로세스 자동 정리
            _cleanupTickCounter++;
            if (_cleanupTickCounter >= 33)
            {
                _cleanupTickCounter = 0;
                var deadItems = new List<object>();

                foreach (var item in InjectedProcesses.Items)
                {
                    if (item is ProcessInfo p)
                    {
                        int checkPid = GetProcessIdSafe(p);
                        if (checkPid > 0 && !IsProcessRunning(checkPid))
                        {
                            deadItems.Add(item);
                            _fadeStates.Remove(checkPid);
                        }
                    }
                }

                foreach (var dead in deadItems)
                {
                    InjectedProcesses.Items.Remove(dead);
                }

                if (InjectedProcesses.Items.Count == 0)
                    return;
            }

            bool autoFadeEnabled = AutoFadeCheckBox.IsChecked == true;
            float inactiveVolRatio = (float)(InactiveVolumeSlider.Value / 100.0);
            float fadeDurationSec = (float)FadeSpeedSlider.Value;
            uint activePid = AudioMuter.GetForegroundProcessId();

            foreach (var item in InjectedProcesses.Items)
            {
                var proc = item as ProcessInfo;
                if (proc == null)
                    continue;

                int pid = GetProcessIdSafe(proc);
                if (pid <= 0)
                    continue;

                bool isFocused = (uint)pid == activePid;

                if (!_fadeStates.TryGetValue(pid, out FadeState state))
                {
                    float vol = AudioMuter.GetProcessVolume(pid);
                    if (vol < 0f)
                        continue;

                    state = new FadeState
                    {
                        OriginalVolume = vol,
                        CurrentVolume = vol,
                        IsFadedOut = false
                    };
                    _fadeStates[pid] = state;
                }

                if (!isFocused && autoFadeEnabled)
                {
                    if (!state.IsFadedOut)
                    {
                        float latestVol = AudioMuter.GetProcessVolume(pid);
                        if (latestVol >= 0f)
                        {
                            state.OriginalVolume = latestVol;
                            state.CurrentVolume = latestVol;
                        }
                        state.IsFadedOut = true;
                    }

                    float targetVol = Math.Min(state.OriginalVolume, inactiveVolRatio);
                    StepFade(pid, state, targetVol, fadeDurationSec);
                }
                else
                {
                    if (state.IsFadedOut)
                    {
                        bool finished = StepFade(pid, state, state.OriginalVolume, fadeDurationSec);
                        if (finished)
                            state.IsFadedOut = false;
                    }
                }
            }
        }

        private static bool IsProcessRunning(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    try { return !p.HasExited; }
                    catch { return true; }
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool StepFade(int pid, FadeState state, float targetVol, float durationSec)
        {
            float diff = targetVol - state.CurrentVolume;
            if (Math.Abs(diff) < 0.005f || durationSec <= 0.01f)
            {
                if (Math.Abs(diff) >= 0.001f)
                {
                    state.CurrentVolume = targetVol;
                    AudioMuter.SetProcessVolume(pid, targetVol);
                }
                return true;
            }

            float step = (TimerIntervalMs / 1000.0f) / durationSec;
            if (Math.Abs(diff) <= step)
            {
                state.CurrentVolume = targetVol;
                AudioMuter.SetProcessVolume(pid, targetVol);
                return true;
            }

            state.CurrentVolume = Clamp(state.CurrentVolume + Math.Sign(diff) * step, 0f, 1f);
            AudioMuter.SetProcessVolume(pid, state.CurrentVolume);
            return false;
        }

        private static float Clamp(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            SaveSettings();
            _fadeTimer.Stop();
            foreach (var kv in _fadeStates)
            {
                AudioMuter.SetProcessVolume(kv.Key, kv.Value.OriginalVolume);
            }
            _fadeStates.Clear();
        }

        private static int GetProcessIdSafe(ProcessInfo proc)
        {
            try
            {
                var prop = proc.GetType().GetProperty("Id") ?? proc.GetType().GetProperty("ProcessId");
                if (prop != null)
                    return Convert.ToInt32(prop.GetValue(proc));

                var field = proc.GetType().GetField("Id") ?? proc.GetType().GetField("ProcessId");
                if (field != null)
                    return Convert.ToInt32(field.GetValue(proc));

                if (proc.WindowHandle != IntPtr.Zero)
                {
                    AudioMuter.GetWindowThreadProcessId(proc.WindowHandle, out uint pid);
                    return (int)pid;
                }
            }
            catch
            {
            }
            return 0;
        }
    }

    internal static class AudioMuter
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        public static uint GetForegroundProcessId()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return 0;

            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid;
        }

        public static float GetProcessVolume(int pid)
        {
            float result = -1f;
            ForEachSession(pid, volume =>
            {
                volume.GetMasterVolume(out float level);
                result = level;
            });
            return result;
        }

        public static void SetProcessVolume(int pid, float level)
        {
            if (level < 0f) level = 0f;
            if (level > 1f) level = 1f;

            ForEachSession(pid, volume =>
            {
                Guid ctx = Guid.Empty;
                volume.SetMasterVolume(level, ref ctx);
            });
        }

        private static void ForEachSession(int pid, Action<ISimpleAudioVolume> action)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioSessionManager2 mgr = null;
            IAudioSessionEnumerator sessionEnumerator = null;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                enumerator.GetDefaultAudioEndpoint(0, 1, out device);

                Guid iidSessionMgr = typeof(IAudioSessionManager2).GUID;
                device.Activate(ref iidSessionMgr, 0, IntPtr.Zero, out object objMgr);
                mgr = (IAudioSessionManager2)objMgr;

                mgr.GetSessionEnumerator(out sessionEnumerator);
                sessionEnumerator.GetCount(out int count);

                for (int i = 0; i < count; i++)
                {
                    sessionEnumerator.GetSession(i, out IAudioSessionControl ctl);
                    if (ctl != null)
                    {
                        try
                        {
                            if (ctl is IAudioSessionControl2 ctl2)
                            {
                                ctl2.GetProcessId(out uint sessionPid);
                                if (sessionPid == (uint)pid && ctl is ISimpleAudioVolume volume)
                                {
                                    action(volume);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(ctl);
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (sessionEnumerator != null) Marshal.ReleaseComObject(sessionEnumerator);
                if (mgr != null) Marshal.ReleaseComObject(mgr);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int NotImpl1();
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            int NotImpl1();
            int NotImpl2();
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int SessionCount);
            [PreserveSig] int GetSession(int SessionCount, out IAudioSessionControl Session);
        }

        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl { }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            int NotImpl1(); int NotImpl2(); int NotImpl3(); int NotImpl4(); int NotImpl5();
            int NotImpl6(); int NotImpl7(); int NotImpl8(); int NotImpl9();
            int NotImpl10(); int NotImpl11();
            [PreserveSig] int GetProcessId(out uint pRetVal);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float fLevel, ref Guid EventContext);
            [PreserveSig] int GetMasterVolume(out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid EventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }
    }
}
